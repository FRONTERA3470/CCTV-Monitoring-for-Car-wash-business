using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using CarWashMonitor.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace CarWashMonitor.Services;

/// <summary>
/// Detects vehicle number plates (YOLOv8 ONNX plate model with OpenCV rectangular contour fallback),
/// saves a cropped plate image (*_plate.jpg), and reads the text offline using Windows built-in OCR.
/// </summary>
public sealed class LicensePlateService : IDisposable
{
    private readonly string _modelPath;
    private readonly object _sessionLock = new();
    private readonly object _inferLock = new();
    private InferenceSession? _session;
    private string _inputName = "images";
    private int _inputW = 640;
    private int _inputH = 640;
    private bool _outputTransposed = true;
    private string? _modelError;
    private readonly OcrEngine? _ocrEngine;
    private readonly string _ocrEngineLabel;
    private bool _disposed;

    public sealed record PlateResult(string PlateText, double Confidence, string PlatePhotoUrl, Rect? PlateRect);

    // Indian standard (e.g., BR01AB1234, DL8CAF5031, MH12A1234) and Bharat Series (22BH1234AA)
    private static readonly Regex IndianStandard = new(@"^[A-Z]{2}\d{1,2}[A-Z]{0,3}\d{4}$", RegexOptions.Compiled);
    private static readonly Regex IndianBh = new(@"^\d{2}BH\d{4}[A-Z]{1,2}$", RegexOptions.Compiled);
    private static readonly Regex GenericPlate = new(@"^[A-Z0-9]{5,12}$", RegexOptions.Compiled);
    private static readonly HashSet<string> NoiseTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "IND", "INDIA", "BHARAT", "CAR", "WASH", "BAY", "CAMERA", "ACTIVE", "STANDBY",
        "AUTO", "TAXI", "STOP", "EXIT", "ENTRY", "LIVE", "DEMO", "FEED", "ZONE"
    };

    public LicensePlateService()
    {
        AppPaths.EnsureSeeded();
        _modelPath = Path.Combine(AppPaths.ModelsDir, "plate_detector.onnx");
        TryLoadModel();

        try
        {
            _ocrEngine = OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US"))
                         ?? OcrEngine.TryCreateFromUserProfileLanguages();
            _ocrEngineLabel = _ocrEngine != null
                ? $"Windows OCR ({_ocrEngine.RecognizerLanguage.LanguageTag})"
                : "Unavailable (install English language pack)";
        }
        catch (Exception ex)
        {
            _ocrEngine = null;
            _ocrEngineLabel = $"Unavailable ({ex.Message})";
        }
    }

    public PlateDetectorStatusDto GetStatus(bool enabled)
    {
        var exists = File.Exists(_modelPath);
        long bytes = exists ? new FileInfo(_modelPath).Length : 0;
        return new PlateDetectorStatusDto
        {
            Enabled = enabled,
            OcrEngine = _ocrEngineLabel,
            PlateModelExists = exists,
            PlateModelPath = _modelPath,
            PlateModelBytes = bytes,
            Error = _modelError
        };
    }

    public bool TryLoadModel()
    {
        lock (_sessionLock)
        {
            lock (_inferLock)
            {
                try
                {
                    _session?.Dispose();
                    _session = null;
                    _modelError = null;

                    if (!File.Exists(_modelPath)) return false;

                    var opts = new Microsoft.ML.OnnxRuntime.SessionOptions
                    {
                        GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                        IntraOpNumThreads = 2,
                        InterOpNumThreads = 1
                    };
                    var session = new InferenceSession(_modelPath, opts);

                    var inMeta = session.InputMetadata.First();
                    _inputName = inMeta.Key;
                    var dims = inMeta.Value.Dimensions;
                    if (dims.Length == 4)
                    {
                        _inputH = dims[2] > 0 ? dims[2] : 640;
                        _inputW = dims[3] > 0 ? dims[3] : 640;
                    }

                    var outDims = session.OutputMetadata.First().Value.Dimensions;
                    if (outDims.Length == 3 && outDims[1] > 0 && outDims[2] > 0)
                        _outputTransposed = outDims[1] < outDims[2];

                    _session = session;
                    return true;
                }
                catch (Exception ex)
                {
                    _modelError = ex.Message;
                    _session = null;
                    return false;
                }
            }
        }
    }

    public async Task<(bool Ok, string Message)> SaveUploadedModelAsync(Stream stream, CancellationToken ct)
    {
        var tmp = _modelPath + ".tmp";
        try
        {
            await using (var fs = File.Create(tmp))
                await stream.CopyToAsync(fs, ct);

            if (new FileInfo(tmp).Length < 100_000)
            {
                File.Delete(tmp);
                return (false, "File is too small to be a valid ONNX plate detector model.");
            }

            File.Move(tmp, _modelPath, overwrite: true);
            return TryLoadModel()
                ? (true, $"License plate detector loaded ({_inputW}x{_inputH}).")
                : (false, $"Saved, but ONNX Runtime could not load it: {_modelError}");
        }
        catch (Exception ex)
        {
            if (File.Exists(tmp)) File.Delete(tmp);
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Detects the license plate inside a vehicle crop image, saves *_plate.jpg when found,
    /// and reads its characters via Windows built-in offline OCR.
    /// </summary>
    public PlateResult CaptureAndRead(Mat vehicleCrop, string outputPlateFilePath, string outputPlateUrl)
    {
        if (vehicleCrop.Empty() || vehicleCrop.Width < 40 || vehicleCrop.Height < 30)
            return new PlateResult("", 0, "", null);

        var candidates = DetectPlateCandidates(vehicleCrop);
        string bestText = "";
        double bestScore = 0;
        Rect? bestRect = null;
        double bestDetConf = 0;

        foreach (var (rect, detConf) in candidates.Take(4))
        {
            var safe = ClampRect(rect, vehicleCrop.Width, vehicleCrop.Height);
            if (safe.Width < 20 || safe.Height < 10) continue;

            using var plateCrop = new Mat(vehicleCrop, safe);
            var (text, score) = ReadPlateTextMultiPass(plateCrop);
            if (score > bestScore)
            {
                bestScore = score;
                bestText = text;
                bestRect = safe;
                bestDetConf = detConf;
            }
        }

        // If we didn't get a plate reading from detected boxes, also run OCR on the lower 60% of the vehicle crop
        if (string.IsNullOrEmpty(bestText))
        {
            var lowerY = (int)(vehicleCrop.Height * 0.40);
            var lowerRect = new Rect(0, lowerY, vehicleCrop.Width, Math.Max(1, vehicleCrop.Height - lowerY));
            using var lowerCrop = new Mat(vehicleCrop, lowerRect);
            var (text, score) = ReadPlateTextMultiPass(lowerCrop);
            if (score >= 0.45 && !string.IsNullOrEmpty(text))
            {
                bestText = text;
                bestScore = score;
                // Keep the top localized box for visual thumbnail if we had one
                if (bestRect == null && candidates.Count > 0)
                {
                    bestRect = ClampRect(candidates[0].Rect, vehicleCrop.Width, vehicleCrop.Height);
                    bestDetConf = candidates[0].Conf;
                }
            }
        }

        // If no text was read but detector strongly found a plate box, still save the plate crop photo!
        if (bestRect == null && candidates.Count > 0 && candidates[0].Conf >= 0.30)
        {
            bestRect = ClampRect(candidates[0].Rect, vehicleCrop.Width, vehicleCrop.Height);
            bestDetConf = candidates[0].Conf;
        }

        string savedUrl = "";
        if (bestRect.HasValue && bestRect.Value.Width >= 20 && bestRect.Value.Height >= 10)
        {
            try
            {
                // Add slight padding for nicer readability in UI
                var padX = (int)(bestRect.Value.Width * 0.12);
                var padY = (int)(bestRect.Value.Height * 0.18);
                var padded = ClampRect(new Rect(
                    bestRect.Value.X - padX,
                    bestRect.Value.Y - padY,
                    bestRect.Value.Width + padX * 2,
                    bestRect.Value.Height + padY * 2),
                    vehicleCrop.Width, vehicleCrop.Height);

                using var saveCrop = new Mat(vehicleCrop, padded);
                // Upscale tiny plate crops so thumbnail looks sharp in dashboard & lightbox
                using var resized = saveCrop.Width < 240
                    ? UpscaleKeepAspect(saveCrop, 260)
                    : saveCrop.Clone();

                Directory.CreateDirectory(Path.GetDirectoryName(outputPlateFilePath)!);
                Cv2.ImWrite(outputPlateFilePath, resized, new ImageEncodingParam(ImwriteFlags.JpegQuality, 93));
                savedUrl = outputPlateUrl;
            }
            catch
            {
                savedUrl = "";
            }
        }

        var finalConf = !string.IsNullOrEmpty(bestText)
            ? Math.Round(Math.Clamp(bestScore, 0, 1), 3)
            : Math.Round(Math.Clamp(bestDetConf, 0, 1), 3);

        return new PlateResult(bestText, finalConf, savedUrl, bestRect);
    }

    private List<(Rect Rect, double Conf)> DetectPlateCandidates(Mat vehicleCrop)
    {
        var results = new List<(Rect Rect, double Conf)>();

        // 1. YOLOv8 license plate ONNX detector (if loaded)
        var yoloBoxes = DetectWithYolo(vehicleCrop, 0.22f);
        results.AddRange(yoloBoxes);

        // 2. OpenCV rectangular contour fallback (also supplements YOLO when plate is angled/dark)
        if (results.Count == 0)
        {
            results.AddRange(DetectWithContours(vehicleCrop));
        }

        return results.OrderByDescending(r => r.Conf).ToList();
    }

    private List<(Rect Rect, double Conf)> DetectWithYolo(Mat frame, float confThreshold)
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

        if (!Monitor.TryEnter(_inferLock, TimeSpan.FromMilliseconds(1500)))
            return [];

        try
        {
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
                resized.CopyTo(roi);

            using var rgb = new Mat();
            Cv2.CvtColor(canvas, rgb, ColorConversionCodes.BGR2RGB);

            var input = new DenseTensor<float>([1, 3, targetH, targetW]);
            var planeSize = targetH * targetW;
            var raw = new byte[planeSize * 3];
            System.Runtime.InteropServices.Marshal.Copy(rgb.Data, raw, 0, raw.Length);
            var buf = input.Buffer.Span;
            const float inv255 = 1f / 255f;
            for (int i = 0; i < planeSize; i++)
            {
                var p = i * 3;
                buf[i] = raw[p] * inv255;
                buf[planeSize + i] = raw[p + 1] * inv255;
                buf[planeSize * 2 + i] = raw[p + 2] * inv255;
            }

            var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(inputName, input) };
            using var outputs = session.Run(inputs);
            var tensor = outputs.First().AsTensor<float>();
            var dims = tensor.Dimensions;
            if (dims.Length != 3) return [];

            var boxes = new List<DetectedBox>();
            if (transposed)
            {
                var channels = dims[1];
                var numBoxes = dims[2];
                for (int i = 0; i < numBoxes; i++)
                {
                    float bestScore = 0;
                    for (int ch = 4; ch < channels; ch++)
                    {
                        var sc = tensor[0, ch, i];
                        if (sc > bestScore) bestScore = sc;
                    }
                    if (bestScore < confThreshold) continue;
                    AddPlateBox(boxes, tensor[0, 0, i], tensor[0, 1, i], tensor[0, 2, i], tensor[0, 3, i],
                        padX, padY, scale, origW, origH, bestScore);
                }
            }
            else
            {
                var numBoxes = dims[1];
                var channels = dims[2];
                for (int i = 0; i < numBoxes; i++)
                {
                    float bestScore = 0;
                    for (int ch = 4; ch < channels; ch++)
                    {
                        var sc = tensor[0, i, ch];
                        if (sc > bestScore) bestScore = sc;
                    }
                    if (bestScore < confThreshold) continue;
                    AddPlateBox(boxes, tensor[0, i, 0], tensor[0, i, 1], tensor[0, i, 2], tensor[0, i, 3],
                        padX, padY, scale, origW, origH, bestScore);
                }
            }

            return VehicleDetector.ApplyNms(boxes, 0.45)
                .Select(b => (new Rect(b.X, b.Y, b.Width, b.Height), (double)b.Confidence))
                .ToList();
        }
        catch
        {
            return [];
        }
        finally
        {
            Monitor.Exit(_inferLock);
        }
    }

    private static void AddPlateBox(
        List<DetectedBox> list, float cx, float cy, float w, float h,
        int padX, int padY, float scale, int origW, int origH, float score)
    {
        var x1 = (int)Math.Clamp((cx - w / 2f - padX) / scale, 0, origW - 1);
        var y1 = (int)Math.Clamp((cy - h / 2f - padY) / scale, 0, origH - 1);
        var x2 = (int)Math.Clamp((cx + w / 2f - padX) / scale, 0, origW - 1);
        var y2 = (int)Math.Clamp((cy + h / 2f - padY) / scale, 0, origH - 1);
        var bw = x2 - x1;
        var bh = y2 - y1;
        if (bw < 16 || bh < 8) return;
        list.Add(new DetectedBox { X = x1, Y = y1, Width = bw, Height = bh, Label = "Plate", Confidence = score });
    }

    private static List<(Rect Rect, double Conf)> DetectWithContours(Mat vehicleCrop)
    {
        var list = new List<(Rect Rect, double Conf)>();
        try
        {
            using var gray = new Mat();
            Cv2.CvtColor(vehicleCrop, gray, ColorConversionCodes.BGR2GRAY);
            using var smooth = new Mat();
            Cv2.BilateralFilter(gray, smooth, 9, 75, 75);
            using var sobelX = new Mat();
            Cv2.Sobel(smooth, sobelX, MatType.CV_16S, 1, 0, ksize: 3);
            using var absSobel = new Mat();
            Cv2.ConvertScaleAbs(sobelX, absSobel);
            using var thresh = new Mat();
            Cv2.Threshold(absSobel, thresh, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(17, 5));
            using var closed = new Mat();
            Cv2.MorphologyEx(thresh, closed, MorphTypes.Close, kernel);

            Cv2.FindContours(closed, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            var cropArea = (double)vehicleCrop.Width * vehicleCrop.Height;
            foreach (var c in contours)
            {
                var r = Cv2.BoundingRect(c);
                var areaRatio = r.Width * (double)r.Height / cropArea;
                var aspect = r.Width / (double)Math.Max(1, r.Height);
                var centerYNorm = (r.Y + r.Height / 2.0) / vehicleCrop.Height;

                // Plates sit mostly in lower 70% of vehicles with aspect ratio ~1.8–6.0
                if (centerYNorm < 0.25) continue;
                if (areaRatio < 0.004 || areaRatio > 0.14) continue;
                if (aspect < 1.8 || aspect > 6.2) continue;
                if (r.Width < 36 || r.Height < 12) continue;

                var score = 0.25 + Math.Min(0.25, centerYNorm * 0.25);
                list.Add((r, score));
            }
        }
        catch { }
        return list.OrderByDescending(x => x.Conf).Take(3).ToList();
    }

    private (string Plate, double Score) ReadPlateTextMultiPass(Mat plateCrop)
    {
        if (_ocrEngine == null || plateCrop.Empty()) return ("", 0);

        using var gray = new Mat();
        Cv2.CvtColor(plateCrop, gray, ColorConversionCodes.BGR2GRAY);

        // Upscale so OCR characters are crisp (~160px tall minimum)
        var targetH = Math.Clamp(gray.Height * 3, 140, 320);
        var scale = (double)targetH / Math.Max(1, gray.Height);
        var targetW = Math.Max(1, (int)Math.Round(gray.Width * scale));
        using var scaled = new Mat();
        Cv2.Resize(gray, scaled, new Size(targetW, targetH), interpolation: InterpolationFlags.Cubic);

        // Pass 1: CLAHE enhanced + unsharp mask
        using var clahe = Cv2.CreateCLAHE(2.5, new Size(8, 8));
        using var enhanced = new Mat();
        clahe.Apply(scaled, enhanced);
        using var blur = new Mat();
        Cv2.GaussianBlur(enhanced, blur, new Size(0, 0), 2.0);
        using var sharp = new Mat();
        Cv2.AddWeighted(enhanced, 1.6, blur, -0.6, 0, sharp);

        // Pass 2: Otsu binary (dark text on white/yellow plate)
        using var otsu = new Mat();
        Cv2.Threshold(sharp, otsu, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);

        // Pass 3: Inverted Otsu (light text on black/dark plate)
        using var inverted = new Mat();
        Cv2.BitwiseNot(otsu, inverted);

        var scores = new Dictionary<string, (double BestScore, int Votes)>(StringComparer.Ordinal);
        foreach (var mat in new[] { sharp, otsu, inverted })
        {
            using var bordered = new Mat();
            Cv2.CopyMakeBorder(mat, bordered, 18, 18, 24, 24, BorderTypes.Constant, Scalar.White);
            var rawText = RunWindowsOcr(bordered);
            var (normalized, score) = ExtractBestPlate(rawText);
            if (!string.IsNullOrEmpty(normalized))
            {
                if (scores.TryGetValue(normalized, out var existing))
                    scores[normalized] = (Math.Max(existing.BestScore, score), existing.Votes + 1);
                else
                    scores[normalized] = (score, 1);
            }
        }

        if (scores.Count == 0) return ("", 0);
        var best = scores
            .OrderByDescending(kv => kv.Value.BestScore + (kv.Value.Votes - 1) * 0.12)
            .First();
        return (best.Key, Math.Min(0.99, best.Value.BestScore + (best.Value.Votes - 1) * 0.08));
    }

    private string RunWindowsOcr(Mat grayMat)
    {
        if (_ocrEngine == null) return "";
        try
        {
            using var bgra = new Mat();
            Cv2.CvtColor(grayMat, bgra, ColorConversionCodes.GRAY2BGRA);
            var byteCount = (int)(bgra.Total() * bgra.ElemSize());
            var bytes = new byte[byteCount];
            System.Runtime.InteropServices.Marshal.Copy(bgra.Data, bytes, 0, byteCount);

            using var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, bgra.Width, bgra.Height, BitmapAlphaMode.Premultiplied);
            bitmap.CopyFromBuffer(bytes.AsBuffer());
            var result = _ocrEngine.RecognizeAsync(bitmap).AsTask().GetAwaiter().GetResult();
            return result?.Text ?? "";
        }
        catch
        {
            return "";
        }
    }

    public static (string Plate, double Score) ExtractBestPlate(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return ("", 0);

        // Build candidate strings from individual lines, merged whole text, and sliding token pairs
        var lines = rawText
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => Regex.Replace(l.ToUpperInvariant(), @"[^A-Z0-9 ]", " ").Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();

        var candidates = new List<string>();
        foreach (var line in lines)
        {
            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(w => !NoiseTokens.Contains(w))
                .ToArray();
            if (words.Length == 0) continue;
            candidates.Add(string.Concat(words));
            for (int i = 0; i < words.Length; i++)
            {
                candidates.Add(words[i]);
                if (i + 1 < words.Length) candidates.Add(words[i] + words[i + 1]);
            }
        }
        if (lines.Count >= 2)
        {
            // Support 2-line plates (e.g., "BR 01\nAB 1234")
            var joined = string.Concat(lines.SelectMany(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Where(w => !NoiseTokens.Contains(w)));
            candidates.Add(joined);
        }

        string best = "";
        double bestScore = 0;
        foreach (var raw in candidates.Distinct())
        {
            var cand = raw.Replace("IND", "").Trim();
            if (cand.Length < 5 || cand.Length > 13) continue;

            // Try direct match first
            var (score, formatted) = ScorePlate(cand);
            if (score > bestScore)
            {
                bestScore = score;
                best = formatted;
            }

            // Try positional OCR correction for 9–10 char Indian plates (e.g., BR0IAB1234 -> BR01AB1234)
            if (cand.Length is 9 or 10)
            {
                var fixedInd = TryFixIndianPlate(cand);
                if (fixedInd != null && fixedInd != cand)
                {
                    var (fScore, fFmt) = ScorePlate(fixedInd);
                    if (fScore > 0 && (fScore - 0.05) > bestScore)
                    {
                        bestScore = fScore - 0.05;
                        best = fFmt;
                    }
                }
            }
        }

        return (best, bestScore);
    }

    private static (double Score, string Formatted) ScorePlate(string s)
    {
        if (IndianBh.IsMatch(s))
            return (0.94, $"{s[..2]} {s[2..4]} {s[4..8]} {s[8..]}");

        if (IndianStandard.IsMatch(s))
        {
            // Format nicely: XX 00 XX 0000
            var m = Regex.Match(s, @"^([A-Z]{2})(\d{1,2})([A-Z]{0,3})(\d{4})$");
            var fmt = string.Join(" ", new[] { m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value }
                .Where(p => p.Length > 0));
            return (0.92, fmt);
        }

        if (GenericPlate.IsMatch(s))
        {
            var digits = s.Count(char.IsDigit);
            var letters = s.Count(char.IsLetter);
            if (digits >= 2 && letters >= 2 && s.Length >= 6 && s.Length <= 11)
                return (0.58, s);
        }

        return (0, "");
    }

    private static string? TryFixIndianPlate(string s)
    {
        var chars = s.ToCharArray();
        // Positions 0,1 = state letters; 2,3 = RTO digits; last 4 = digits; middle = letters
        for (int i = 0; i < 2; i++) chars[i] = ToLetter(chars[i]);
        for (int i = 2; i < 4; i++) chars[i] = ToDigit(chars[i]);
        for (int i = chars.Length - 4; i < chars.Length; i++) chars[i] = ToDigit(chars[i]);
        for (int i = 4; i < chars.Length - 4; i++) chars[i] = ToLetter(chars[i]);
        var candidate = new string(chars);
        return IndianStandard.IsMatch(candidate) ? candidate : null;
    }

    private static char ToDigit(char c) => c switch
    {
        'O' or 'Q' or 'D' => '0',
        'I' or 'L' => '1',
        'Z' => '2',
        'S' => '5',
        'G' => '6',
        'B' => '8',
        _ => c
    };

    private static char ToLetter(char c) => c switch
    {
        '0' => 'O',
        '1' => 'I',
        '2' => 'Z',
        '5' => 'S',
        '8' => 'B',
        _ => c
    };

    private static Mat UpscaleKeepAspect(Mat src, int targetWidth)
    {
        var scale = (double)targetWidth / Math.Max(1, src.Width);
        var dst = new Mat();
        Cv2.Resize(src, dst, new Size(targetWidth, Math.Max(1, (int)Math.Round(src.Height * scale))),
            interpolation: InterpolationFlags.Cubic);
        return dst;
    }

    private static Rect ClampRect(Rect r, int w, int h)
    {
        var x = Math.Clamp(r.X, 0, Math.Max(0, w - 1));
        var y = Math.Clamp(r.Y, 0, Math.Max(0, h - 1));
        var rw = Math.Clamp(r.Width, 0, w - x);
        var rh = Math.Clamp(r.Height, 0, h - y);
        return new Rect(x, y, rw, rh);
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
