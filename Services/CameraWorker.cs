using CarWashMonitor.Models;
using OpenCvSharp;

namespace CarWashMonitor.Services;

public sealed class CameraWorker : IDisposable
{
    private CameraConfig _config;
    private DetectionConfig _detConfig;
    private readonly ConfigStore _configStore;
    private readonly ScheduleService _scheduleService;
    private readonly VehicleDetector _detector;
    private readonly DatabaseService _db;
    private readonly VehicleTracker _tracker;
    private readonly MotionVehicleDetector _motionDetector;
    private readonly DemoSceneRenderer _demoRenderer;
    private readonly int _seedOffset;

    private readonly object _lifecycleLock = new();
    private static readonly object FfmpegEnvLock = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    private readonly object _frameLock = new();
    private byte[]? _latestJpeg;
    private long _frameSeq;
    private CameraStatusDto _status;

    public CameraWorker(
        CameraConfig config,
        int seedOffset,
        ConfigStore configStore,
        ScheduleService scheduleService,
        VehicleDetector detector,
        DatabaseService db,
        LicensePlateService plateService)
    {
        _config = config;
        _detConfig = configStore.Get().Detection;
        _seedOffset = seedOffset;
        _configStore = configStore;
        _scheduleService = scheduleService;
        _detector = detector;
        _db = db;
        _tracker = new VehicleTracker(config.Id, config.Name, db, plateService);
        _motionDetector = new MotionVehicleDetector();
        _demoRenderer = new DemoSceneRenderer(config.Name, seedOffset);
        _status = new CameraStatusDto
        {
            CameraId = config.Id,
            CameraName = config.Name,
            Enabled = config.Enabled,
            SourceType = config.SourceType,
            State = config.Enabled ? "connecting" : "disabled",
            RoiEnabled = config.Roi.Enabled,
            FitMode = config.FitMode,
            Roi = config.Roi
        };
    }

    public string CameraId => _config.Id;

    public bool NeedsRestartFor(CameraConfig next)
    {
        var cur = _config;
        return !string.Equals(cur.SourceType, next.SourceType, StringComparison.OrdinalIgnoreCase)
            || !string.Equals((cur.SourceUrl ?? "").Trim(), (next.SourceUrl ?? "").Trim(), StringComparison.Ordinal)
            || cur.UseTcpForRtsp != next.UseTcpForRtsp
            || cur.Enabled != next.Enabled;
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            StopInternal();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _loopTask = Task.Run(() => RunLoopAsync(ct), ct);
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            StopInternal();
        }
    }

    private void StopInternal()
    {
        if (_cts != null)
        {
            _cts.Cancel();
            try { _loopTask?.Wait(6000); } catch { }
            _cts.Dispose();
            _cts = null;
            _loopTask = null;
        }
        _tracker.CloseAllTracks("Camera stopped");
    }

    public void ApplyConfig(CameraConfig cam, DetectionConfig det)
    {
        _config = cam;
        _detConfig = det;
        _tracker.UpdateCameraName(cam.Name);
        lock (_frameLock)
        {
            _status.CameraName = cam.Name;
            _status.Enabled = cam.Enabled;
            _status.SourceType = cam.SourceType;
            _status.RoiEnabled = cam.Roi.Enabled;
            _status.FitMode = cam.FitMode;
            _status.Roi = cam.Roi;
        }
    }

    public CameraStatusDto GetStatus()
    {
        lock (_frameLock)
        {
            return new CameraStatusDto
            {
                CameraId = _status.CameraId,
                CameraName = _status.CameraName,
                Enabled = _status.Enabled,
                SourceType = _status.SourceType,
                State = _status.State,
                Message = _status.Message,
                Fps = _status.Fps,
                ActiveVehicles = _status.ActiveVehicles,
                TotalDetectedBoxes = _status.TotalDetectedBoxes,
                DetectorEngine = _status.DetectorEngine,
                LastFrameAt = _status.LastFrameAt,
                RoiEnabled = _status.RoiEnabled,
                FitMode = _status.FitMode,
                Roi = _status.Roi,
                ActiveTracks = _status.ActiveTracks.ToList()
            };
        }
    }

    public (byte[]? Jpeg, long Seq) GetLatestFrame()
    {
        lock (_frameLock)
        {
            return (_latestJpeg, _frameSeq);
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        VideoCapture? capture = null;
        int backoffSec = 2;
        long lastDetectTick = 0;
        var fpsWindowStart = Environment.TickCount64;
        int fpsFrames = 0;
        double measuredFps = 0;
        List<DetectedBox> lastBoxes = [];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var camCfg = _config;
                var detCfg = _detConfig;
                var appCfg = _configStore.Get();
                var sched = _scheduleService.Evaluate(appCfg.Schedule);

                if (!camCfg.Enabled)
                {
                    _tracker.CloseAllTracks("Camera disabled");
                    UpdateStatus("disabled", "Camera paused in settings", 0, [], 0, "");
                    PublishPlaceholder($"{camCfg.Name} — Disabled", "Enable in Settings to resume monitoring");
                    ReleaseCapture(ref capture);
                    await Task.Delay(1000, ct);
                    continue;
                }

                // Acquire frame from selected source
                Mat? rawFrame = null;
                try
                {
                    if (camCfg.SourceType == "demo")
                    {
                        rawFrame = _demoRenderer.RenderFrame();
                        backoffSec = 2;
                    }
                    else
                    {
                        if (capture == null || !capture.IsOpened())
                        {
                            ReleaseCapture(ref capture);
                            if (string.IsNullOrWhiteSpace(camCfg.SourceUrl))
                            {
                                UpdateStatus("error", "Stream URL is empty. Open Settings to configure RTSP.", 0, [], 0, "");
                                PublishPlaceholder($"{camCfg.Name} — Setup Required", "Enter RTSP URL in Settings or switch to Demo mode");
                                await Task.Delay(1500, ct);
                                continue;
                            }

                            UpdateStatus("connecting", $"Connecting to {MaskUrl(camCfg.SourceUrl)}...", 0, [], 0, "");
                            capture = OpenCapture(camCfg);
                            if (capture == null || !capture.IsOpened())
                            {
                                ReleaseCapture(ref capture);
                                UpdateStatus("error", $"Could not connect. Retrying in {backoffSec}s...", 0, [], 0, "");
                                PublishPlaceholder($"{camCfg.Name} — Reconnecting", $"Cannot open stream. Retrying in {backoffSec}s...");
                                await Task.Delay(backoffSec * 1000, ct);
                                backoffSec = Math.Min(15, backoffSec + 3);
                                continue;
                            }
                            backoffSec = 2;
                        }

                        // Drain stale buffered RTSP frames so the feed stays close to real time
                        if (camCfg.SourceType is "rtsp" or "webcam")
                        {
                            var skipBudget = 0;
                            var drainStart = DateTime.UtcNow;
                            while (skipBudget < 8 && (DateTime.UtcNow - drainStart).TotalMilliseconds < 40)
                            {
                                if (!capture.Grab()) break;
                                skipBudget++;
                            }
                        }

                        var mat = new Mat();
                        var ok = capture.Read(mat);
                        if (!ok || mat.Empty())
                        {
                            mat.Dispose();
                            if (camCfg.SourceType == "file")
                            {
                                capture.Set(VideoCaptureProperties.PosFrames, 0);
                                await Task.Delay(50, ct);
                                continue;
                            }

                            ReleaseCapture(ref capture);
                            UpdateStatus("error", $"Stream interrupted. Reconnecting in {backoffSec}s...", 0, [], 0, "");
                            await Task.Delay(backoffSec * 1000, ct);
                            backoffSec = Math.Min(15, backoffSec + 3);
                            continue;
                        }

                        rawFrame = ResizeForProcessing(mat, 800);
                        if (!ReferenceEquals(rawFrame, mat)) mat.Dispose();
                    }

                    using (rawFrame)
                    {
                        // Run detection at configured low FPS using monotonic ticks (immune to NTP clock jumps)
                        var now = DateTime.Now;
                        var tickNow = Environment.TickCount64;
                        var detectIntervalMs = 1000.0 / Math.Clamp(detCfg.DetectionFps, 0.1, 8.0);
                        var engineName = _detector.ResolveEngine(detCfg.DetectorMode);
                        List<ActiveTrackDto> activeTracks = _tracker.HasActiveTracks
                            ? GetStatus().ActiveTracks
                            : [];
                        int inRoi = 0;

                        if (!sched.IsCapturing)
                        {
                            if (_tracker.HasActiveTracks)
                                _tracker.CloseAllTracks($"Schedule ended ({sched.EndTime})");
                            lastBoxes = [];
                            activeTracks = [];
                        }
                        else if (lastDetectTick == 0 || (tickNow - lastDetectTick) >= detectIntervalMs)
                        {
                            List<DetectedBox>? maybeBoxes = detCfg.DetectorMode switch
                            {
                                "motion" => _motionDetector.Detect(rawFrame, detCfg.MinBoxAreaRatio, _tracker.HasActiveTracks),
                                "yolo" => _detector.HasYoloModel
                                    ? _detector.DetectWithYolo(rawFrame, detCfg.ConfidenceThreshold, detCfg.MinBoxAreaRatio)
                                    : _motionDetector.Detect(rawFrame, detCfg.MinBoxAreaRatio, _tracker.HasActiveTracks),
                                _ => _detector.HasYoloModel
                                    ? _detector.DetectWithYolo(rawFrame, detCfg.ConfidenceThreshold, detCfg.MinBoxAreaRatio)
                                    : _motionDetector.Detect(rawFrame, detCfg.MinBoxAreaRatio, _tracker.HasActiveTracks)
                            };

                            if (maybeBoxes != null)
                            {
                                lastDetectTick = tickNow;
                                lastBoxes = maybeBoxes;
                                // Update tracker using a clean copy so saved snapshots don't get HUD overlays baked in
                                (activeTracks, inRoi) = _tracker.Update(rawFrame, lastBoxes, camCfg.Roi, detCfg, now, true);
                            }
                            else
                            {
                                // Detector busy with another camera: keep UI responsive & retry next loop
                                activeTracks = GetStatus().ActiveTracks;
                            }
                        }
                        else
                        {
                            // Keep active list current for UI
                            activeTracks = GetStatus().ActiveTracks;
                        }

                        // Render preview frame with bay ROI + tracking boxes + schedule banner
                        using var preview = rawFrame.Clone();
                        var banner = sched.IsCapturing
                            ? (sched.ManualOverride && !sched.WithinSchedule ? "OVERRIDE ACTIVE" : $"ACTIVE {sched.StartTime}-{sched.EndTime}")
                            : $"STANDBY (next {sched.StartTime})";
                        _tracker.DrawOverlay(preview, camCfg.Roi, sched.IsCapturing, banner);

                        var jpg = preview.ToBytes(".jpg", new ImageEncodingParam(ImwriteFlags.JpegQuality, 76));
                        fpsFrames++;
                        var secElapsed = (Environment.TickCount64 - fpsWindowStart) / 1000.0;
                        if (secElapsed >= 2.0)
                        {
                            measuredFps = Math.Round(fpsFrames / secElapsed, 1);
                            fpsFrames = 0;
                            fpsWindowStart = Environment.TickCount64;
                        }

                        var state = !sched.IsCapturing
                            ? "standby"
                            : (camCfg.SourceType == "demo" ? "demo" : "live");
                        var msg = !sched.IsCapturing
                            ? sched.NextTransitionText
                            : (camCfg.SourceType == "demo" ? "Simulated car wash feed" : "Connected");

                        lock (_frameLock)
                        {
                            _latestJpeg = jpg;
                            _frameSeq++;
                            _status.State = state;
                            _status.Message = msg;
                            _status.Fps = measuredFps;
                            _status.ActiveVehicles = activeTracks.Count(t => t.Confirmed);
                            _status.TotalDetectedBoxes = inRoi > 0 ? inRoi : lastBoxes.Count;
                            _status.DetectorEngine = engineName;
                            _status.LastFrameAt = now.ToString("HH:mm:ss");
                            _status.ActiveTracks = activeTracks;
                        }
                    }

                    // Keep UI preview snappy (~8 FPS demo / ~12 FPS real) without hammering CPU
                    await Task.Delay(camCfg.SourceType == "demo" ? 125 : 85, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    ReleaseCapture(ref capture);
                    UpdateStatus("error", ex.Message, 0, [], 0, "");
                    await Task.Delay(2000, ct);
                }
            }
        }
        finally
        {
            ReleaseCapture(ref capture);
            _tracker.CloseAllTracks("Shutdown");
        }
    }

    private static VideoCapture? OpenCapture(CameraConfig cfg)
    {
        if (cfg.SourceType == "webcam")
        {
            var idx = int.TryParse(cfg.SourceUrl.Trim(), out var i) ? i : 0;
            var cap = new VideoCapture(idx);
            cap.Set(VideoCaptureProperties.FrameWidth, 1280);
            cap.Set(VideoCaptureProperties.FrameHeight, 720);
            return cap;
        }

        if (cfg.SourceType == "rtsp")
        {
            lock (FfmpegEnvLock)
            {
                // Serialize global FFmpeg env var mutation across concurrent camera reconnects
                var transport = cfg.UseTcpForRtsp ? "tcp" : "udp";
                Environment.SetEnvironmentVariable(
                    "OPENCV_FFMPEG_CAPTURE_OPTIONS",
                    $"rtsp_transport;{transport}|fflags;nobuffer|flags;low_delay|stimeout;5000000");
                var rtspCap = new VideoCapture(cfg.SourceUrl.Trim(), VideoCaptureAPIs.FFMPEG);
                rtspCap.Set(VideoCaptureProperties.BufferSize, 1);
                return rtspCap;
            }
        }

        var vcap = new VideoCapture(cfg.SourceUrl.Trim(), VideoCaptureAPIs.FFMPEG);
        vcap.Set(VideoCaptureProperties.BufferSize, 1);
        return vcap;
    }

    private static Mat ResizeForProcessing(Mat src, int maxWidth)
    {
        if (src.Width <= maxWidth) return src;
        var scale = (double)maxWidth / src.Width;
        var dst = new Mat();
        Cv2.Resize(src, dst, new Size(maxWidth, (int)Math.Round(src.Height * scale)),
            interpolation: InterpolationFlags.Area);
        return dst;
    }

    private void UpdateStatus(
        string state, string message, double fps, List<ActiveTrackDto> tracks, int boxes, string engine)
    {
        lock (_frameLock)
        {
            _status.State = state;
            _status.Message = message;
            _status.Fps = fps;
            _status.ActiveTracks = tracks;
            _status.ActiveVehicles = tracks.Count(t => t.Confirmed);
            _status.TotalDetectedBoxes = boxes;
            if (!string.IsNullOrEmpty(engine)) _status.DetectorEngine = engine;
        }
    }

    private void PublishPlaceholder(string title, string subtitle)
    {
        using var mat = new Mat(450, 800, MatType.CV_8UC3, new Scalar(30, 41, 59));
        Cv2.PutText(mat, title, new Point(48, 208),
            HersheyFonts.HersheySimplex, 0.9, Scalar.White, 2, LineTypes.AntiAlias);
        Cv2.PutText(mat, subtitle, new Point(48, 250),
            HersheyFonts.HersheySimplex, 0.56, new Scalar(148, 163, 184), 1, LineTypes.AntiAlias);
        var jpg = mat.ToBytes(".jpg", new ImageEncodingParam(ImwriteFlags.JpegQuality, 75));
        lock (_frameLock)
        {
            _latestJpeg = jpg;
            _frameSeq++;
        }
    }

    private static void ReleaseCapture(ref VideoCapture? cap)
    {
        if (cap != null)
        {
            try { cap.Release(); } catch { }
            try { cap.Dispose(); } catch { }
            cap = null;
        }
    }

    private static string MaskUrl(string url)
    {
        try
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.UserInfo))
            {
                var user = uri.UserInfo.Split(':')[0];
                return $"{uri.Scheme}://{user}:***@{uri.Host}:{uri.Port}{uri.AbsolutePath}";
            }
        }
        catch { }
        return url;
    }

    public void Dispose()
    {
        Stop();
        _motionDetector.Dispose();
    }
}
