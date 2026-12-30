using CarWashMonitor.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace CarWashMonitor.Services;

/// <summary>
/// Detects vehicles (Car, Motorcycle, Bus, Truck) using YOLOv8 ONNX when available,
/// with an automatic OpenCV MOG2 motion+shape fallback when no ONNX model is loaded.
/// </summary>
public sealed class VehicleDetector : IDisposable
{
    private readonly string _modelsDir;
    private readonly string _defaultModelPath;
    private readonly object _sessionLock = new();
    private readonly object _inferLock = new();
    private InferenceSession? _session;
    private string _inputName = "images";
    private int _inputW = 640;
    private int _inputH = 640;
    private bool _outputTransposed = true; // YOLOv8 outputs [1, 84, 8400]
    private string? _yoloError;
    private bool _disposed;

    // COCO vehicle classes
    private static readonly Dictionary<int, string> CocoVehicles = new()
    {
        [2] = "Car",
        [3] = "Motorcycle",
        [5] = "Bus",
        [7] = "Truck"
    };

    public VehicleDetector(IWebHostEnvironment env)
    {
        AppPaths.EnsureSeeded();
        _modelsDir = AppPaths.ModelsDir;
        _defaultModelPath = Path.Combine(_modelsDir, "yolov8n.onnx");
        TryLoadYolo();
    }

    public bool HasYoloModel => _session != null;
    public string ModelPath => _defaultModelPath;

    public DetectorStatusDto GetStatus(string mode)
    {
        var exists = File.Exists(_defaultModelPath);
        long bytes = exists ? new FileInfo(_defaultModelPath).Length : 0;
        var active = ResolveEngine(mode);
        return new DetectorStatusDto
        {
            Mode = mode,
            ActiveEngine = active,
            YoloModelExists = exists,
            YoloModelPath = _defaultModelPath,
            YoloModelBytes = bytes,
            YoloError = _yoloError
        };
    }

    public string ResolveEngine(string mode)
    {
        if (mode == "motion") return "motion (MOG2)";
        if (_session != null) return $"yolov8-onnx ({_inputW}x{_inputH})";
        return "motion (MOG2 fallback)";
    }

    public bool TryLoadYolo()
    {
        lock (_sessionLock)
        {
            lock (_inferLock)
            {
                try
                {
                    _session?.Dispose();
                    _session = null;
                    _yoloError = null;

                    var candidate = File.Exists(_defaultModelPath)
                        ? _defaultModelPath
                        : Directory.EnumerateFiles(_modelsDir, "*.onnx").FirstOrDefault();

                    if (candidate == null) return false;

                    var opts = new Microsoft.ML.OnnxRuntime.SessionOptions
                    {
                        GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                        IntraOpNumThreads = 2,
                        InterOpNumThreads = 1
                    };
                    var session = new InferenceSession(candidate, opts);

                    var inputMeta = session.InputMetadata.First();
                    _inputName = inputMeta.Key;
                    var dims = inputMeta.Value.Dimensions;
                    if (dims.Length == 4)
                    {
                        _inputH = dims[2] > 0 ? dims[2] : 640;
                        _inputW = dims[3] > 0 ? dims[3] : 640;
                    }

                    var outputMeta = session.OutputMetadata.First();
                    var outDims = outputMeta.Value.Dimensions;
                    // YOLOv8: [1, 84, 8400] -> dim1 < dim2 (transposed)
                    // YOLOv5/v8-exported: [1, 8400, 84] -> dim1 > dim2
                    if (outDims.Length == 3 && outDims[1] > 0 && outDims[2] > 0)
                        _outputTransposed = outDims[1] < outDims[2];

                    _session = session;
                    return true;
                }
                catch (Exception ex)
                {
                    _yoloError = ex.Message;
                    _session = null;
                    return false;
                }
            }
        }
    }

    public List<DetectedBox>? DetectWithYolo(Mat frame, double confThreshold, double minAreaRatio)
    {
        InferenceSession? session;
        int targetW, targetH;
        string inputName;
        bool transposed;

        lock (_sessionLock)
        {
            session = _session;
            if (session == null) return [];
            targetW = _inputW;
            targetH = _inputH;
            inputName = _inputName;
            transposed = _outputTransposed;
        }

        // Skip this tick cleanly if another camera or reload holds the ONNX session
        // (prevents 4-8 cameras from piling up and freezing preview FPS or Stop()).
        if (!Monitor.TryEnter(_inferLock, 0))
            return null;

        try
        {
            // Re-verify under _inferLock so TryLoadYolo/Dispose cannot race with session.Run
            lock (_sessionLock)
            {
                if (_session == null || !ReferenceEquals(_session, session)) return [];
            }

            var origW = frame.Width;
            var origH = frame.Height;
            var scale = Math.Min((float)targetW / origW, (float)targetH / origH);
            var newW = (int)Math.Round(origW * scale);
            var newH = (int)Math.Round(origH * scale);
            var padX = (targetW - newW) / 2;
            var padY = (targetH - newH) / 2;

            using var resized = new Mat();
            Cv2.Resize(frame, resized, new Size(newW, newH), interpolation: InterpolationFlags.Linear);

            using var canvas = new Mat(new Size(targetW, targetH), MatType.CV_8UC3, new Scalar(114, 114, 114));
            using (var roi = new Mat(canvas, new Rect(padX, padY, newW, newH)))
            {
                resized.CopyTo(roi);
            }

            using var rgb = new Mat();
            Cv2.CvtColor(canvas, rgb, ColorConversionCodes.BGR2RGB);

            var input = new DenseTensor<float>([1, 3, targetH, targetW]);
            var planeSize = targetH * targetW;
            var raw = new byte[planeSize * 3];
            System.Runtime.InteropServices.Marshal.Copy(rgb.Data, raw, 0, raw.Length);

            var buffer = input.Buffer.Span;
            const float inv255 = 1f / 255f;
            for (int i = 0; i < planeSize; i++)
            {
                var p = i * 3;
                buffer[i] = raw[p] * inv255;
                buffer[planeSize + i] = raw[p + 1] * inv255;
                buffer[planeSize * 2 + i] = raw[p + 2] * inv255;
            }

            var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(inputName, input) };
            using var results = session.Run(inputs);
            var output = results.First().AsTensor<float>();
            var dims = output.Dimensions;

            var candidates = new List<DetectedBox>();
            var frameArea = (double)origW * origH;

            if (dims.Length == 3 && transposed)
            {
                var channels = dims[1];
                var numBoxes = dims[2];
                var hasObj = channels == 85;
                var clsStart = hasObj ? 5 : 4;

                for (int i = 0; i < numBoxes; i++)
                {
                    float obj = hasObj ? output[0, 4, i] : 1f;
                    if (hasObj && obj < confThreshold) continue;

                    int bestCls = -1;
                    float bestScore = 0f;
                    foreach (var kv in CocoVehicles)
                    {
                        var ch = clsStart + kv.Key;
                        if (ch >= channels) continue;
                        var score = output[0, ch, i] * obj;
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestCls = kv.Key;
                        }
                    }

                    if (bestCls < 0 || bestScore < confThreshold) continue;
                    AddBox(candidates, output[0, 0, i], output[0, 1, i], output[0, 2, i], output[0, 3, i],
                        padX, padY, scale, origW, origH, frameArea, minAreaRatio, CocoVehicles[bestCls], bestScore);
                }
            }
            else if (dims.Length == 3 && !transposed)
            {
                var numBoxes = dims[1];
                var channels = dims[2];
                var hasObj = channels == 85;
                var clsStart = hasObj ? 5 : 4;

                for (int i = 0; i < numBoxes; i++)
                {
                    float obj = hasObj ? output[0, i, 4] : 1f;
                    if (hasObj && obj < confThreshold) continue;

                    int bestCls = -1;
                    float bestScore = 0f;
                    foreach (var kv in CocoVehicles)
                    {
                        var ch = clsStart + kv.Key;
                        if (ch >= channels) continue;
                        var score = output[0, i, ch] * obj;
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestCls = kv.Key;
                        }
                    }

                    if (bestCls < 0 || bestScore < confThreshold) continue;
                    AddBox(candidates, output[0, i, 0], output[0, i, 1], output[0, i, 2], output[0, i, 3],
                        padX, padY, scale, origW, origH, frameArea, minAreaRatio, CocoVehicles[bestCls], bestScore);
                }
            }

            return ApplyNms(candidates, 0.45);
        }
        finally
        {
            Monitor.Exit(_inferLock);
        }
    }

    private static void AddBox(
        List<DetectedBox> list, float cx, float cy, float w, float h,
        int padX, int padY, float scale, int origW, int origH,
        double frameArea, double minAreaRatio, string label, float score)
    {
        var x1 = (int)Math.Clamp((cx - w / 2f - padX) / scale, 0, origW - 1);
        var y1 = (int)Math.Clamp((cy - h / 2f - padY) / scale, 0, origH - 1);
        var x2 = (int)Math.Clamp((cx + w / 2f - padX) / scale, 0, origW - 1);
        var y2 = (int)Math.Clamp((cy + h / 2f - padY) / scale, 0, origH - 1);
        var bw = x2 - x1;
        var bh = y2 - y1;
        if (bw < 24 || bh < 24) return;
        if (bw * (double)bh / frameArea < minAreaRatio) return;

        list.Add(new DetectedBox
        {
            X = x1,
            Y = y1,
            Width = bw,
            Height = bh,
            Label = label,
            Confidence = score
        });
    }

    public static List<DetectedBox> ApplyNms(List<DetectedBox> boxes, double iouThreshold)
    {
        var sorted = boxes.OrderByDescending(b => b.Confidence).ToList();
        var kept = new List<DetectedBox>();
        foreach (var cand in sorted)
        {
            var suppress = false;
            foreach (var k in kept)
            {
                if (ComputeIoU(cand, k) > iouThreshold)
                {
                    suppress = true;
                    break;
                }
            }
            if (!suppress) kept.Add(cand);
        }
        return kept;
    }

    public static double ComputeIoU(DetectedBox a, DetectedBox b)
    {
        var x1 = Math.Max(a.X, b.X);
        var y1 = Math.Max(a.Y, b.Y);
        var x2 = Math.Min(a.X + a.Width, b.X + b.Width);
        var y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
        var inter = Math.Max(0, x2 - x1) * (double)Math.Max(0, y2 - y1);
        if (inter <= 0) return 0;
        var union = a.Area + b.Area - inter;
        return union > 0 ? inter / union : 0;
    }

    public async Task<(bool Ok, string Message)> SaveUploadedModelAsync(Stream stream, CancellationToken ct)
    {
        var tempPath = _defaultModelPath + ".tmp";
        try
        {
            await using (var fs = File.Create(tempPath))
            {
                await stream.CopyToAsync(fs, ct);
            }

            if (new FileInfo(tempPath).Length < 100_000)
            {
                File.Delete(tempPath);
                return (false, "File is too small to be a valid YOLOv8 ONNX model.");
            }

            File.Move(tempPath, _defaultModelPath, overwrite: true);
            if (TryLoadYolo())
                return (true, $"YOLOv8 ONNX model loaded ({_inputW}x{_inputH}).");

            return (false, $"Model saved, but ONNX Runtime could not load it: {_yoloError}");
        }
        catch (Exception ex)
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
            return (false, ex.Message);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_sessionLock)
        {
            lock (_inferLock)
            {
                _session?.Dispose();
                _session = null;
            }
        }
    }
}

/// <summary>
/// Per-camera OpenCV MOG2 vehicle detector fallback.
/// Uses a very slow background learning rate once warmed up so parked vehicles
/// remain detected while standing in the wash bay instead of fading into the background.
/// </summary>
public sealed class MotionVehicleDetector : IDisposable
{
    private readonly BackgroundSubtractorMOG2 _bg;
    private readonly Mat _kernelOpen;
    private readonly Mat _kernelClose;
    private int _frameCount;

    public MotionVehicleDetector()
    {
        _bg = BackgroundSubtractorMOG2.Create(history: 300, varThreshold: 28, detectShadows: true);
        _kernelOpen = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(5, 5));
        _kernelClose = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(19, 19));
    }

    public List<DetectedBox> Detect(Mat frame, double minAreaRatio, bool freezeBackground)
    {
        _frameCount++;
        using var fg = new Mat();
        // Fast warm-up for first 12 frames, then freeze/ultra-slow update so stopped vehicles stay visible
        double lr = _frameCount <= 12 ? 0.25 : (freezeBackground ? 0.0 : 0.0004);
        _bg.Apply(frame, fg, lr);

        if (_frameCount < 6) return [];

        // Remove shadows (MOG2 marks shadows as 127, foreground as 255)
        using var binary = new Mat();
        Cv2.Threshold(fg, binary, 200, 255, ThresholdTypes.Binary);
        Cv2.MorphologyEx(binary, binary, MorphTypes.Open, _kernelOpen);
        Cv2.MorphologyEx(binary, binary, MorphTypes.Close, _kernelClose);

        Cv2.FindContours(binary, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        var frameArea = (double)frame.Width * frame.Height;
        var results = new List<DetectedBox>();
        foreach (var c in contours)
        {
            var area = Cv2.ContourArea(c);
            if (area / frameArea < minAreaRatio * 0.7) continue;

            var rect = Cv2.BoundingRect(c);
            if (rect.Width * (double)rect.Height / frameArea < minAreaRatio) continue;
            // Filter extreme thin strips (shadows/poles)
            var aspect = rect.Width / (double)Math.Max(1, rect.Height);
            if (aspect < 0.35 || aspect > 4.2) continue;

            var label = rect.Width * (double)rect.Height / frameArea > 0.24 ? "Truck" :
                aspect < 0.85 ? "Motorcycle" : "Car";

            results.Add(new DetectedBox
            {
                X = rect.X,
                Y = rect.Y,
                Width = rect.Width,
                Height = rect.Height,
                Label = label,
                Confidence = Math.Clamp((float)(0.55 + Math.Min(0.35, area / (frameArea * 0.5))), 0.5f, 0.92f)
            });
        }

        return VehicleDetector.ApplyNms(results, 0.4);
    }

    public void Dispose()
    {
        _bg.Dispose();
        _kernelOpen.Dispose();
        _kernelClose.Dispose();
    }
}
