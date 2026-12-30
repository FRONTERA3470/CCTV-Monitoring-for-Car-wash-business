using CarWashMonitor.Models;
using OpenCvSharp;

namespace CarWashMonitor.Services;

/// <summary>
/// Tracks detected vehicles inside a camera's view/ROI zone, records standing duration (dwell time),
/// saves one deduplicated full+crop snapshot per vehicle visit, and upgrades the photo if a clearer
/// larger view appears early in the visit.
/// </summary>
public sealed class VehicleTracker
{
    private readonly string _cameraId;
    private string _cameraName;
    private readonly DatabaseService _db;
    private readonly LicensePlateService _plateService;
    private readonly object _trackerLock = new();
    private readonly List<TrackState> _tracks = [];
    private int _nextTrackId = 1;

    private sealed class TrackState
    {
        public int TrackId { get; init; }
        public long? VisitId { get; set; }
        public DetectedBox Box { get; set; } = new();
        public string Label { get; set; } = "Car";
        public double BestConfidence { get; set; }
        public double BestArea { get; set; }
        public DateTime FirstSeen { get; init; }
        public DateTime LastSeen { get; set; }
        public DateTime LastDbSync { get; set; }
        public DateTime LastPhotoUpgrade { get; set; }
        public bool Confirmed { get; set; }
        public int MissedFrames { get; set; }
        public string FullPhotoUrl { get; set; } = "";
        public string CropPhotoUrl { get; set; } = "";
        public string PlatePhotoUrl { get; set; } = "";
        public string LicensePlate { get; set; } = "";
        public double PlateConfidence { get; set; }
        public int DwellSeconds => Math.Max(0, (int)Math.Round((LastSeen - FirstSeen).TotalSeconds));
    }

    public VehicleTracker(string cameraId, string cameraName, DatabaseService db, LicensePlateService plateService)
    {
        _cameraId = cameraId;
        _cameraName = cameraName;
        _db = db;
        _plateService = plateService;
    }

    public void UpdateCameraName(string name) => _cameraName = name;

    public bool HasActiveTracks
    {
        get { lock (_trackerLock) return _tracks.Count > 0; }
    }

    public (List<ActiveTrackDto> Active, int TotalInRoi) Update(
        Mat frame,
        List<DetectedBox> detections,
        RoiZone roi,
        DetectionConfig detCfg,
        DateTime now,
        bool isCapturing)
    {
        lock (_trackerLock)
        {
            if (!isCapturing)
            {
                CloseAllTracksLocked("Schedule ended");
                return ([], 0);
            }

        var filtered = detections.Where(d => IsInsideRoi(d, frame.Width, frame.Height, roi)).ToList();
        var matchedTracks = new HashSet<int>();
        var matchedDets = new HashSet<int>();

        // Greedy best-score matching (IoU primary, normalized center distance secondary)
        var pairs = new List<(int tIdx, int dIdx, double score)>();
        for (int ti = 0; ti < _tracks.Count; ti++)
        {
            for (int di = 0; di < filtered.Count; di++)
            {
                var iou = VehicleDetector.ComputeIoU(_tracks[ti].Box, filtered[di]);
                var dist = NormalizedCenterDistance(_tracks[ti].Box, filtered[di], frame.Width, frame.Height);
                if (iou >= 0.20 || dist <= 0.16)
                {
                    var score = iou * 2.0 + Math.Max(0, 0.20 - dist) * 3.0;
                    pairs.Add((ti, di, score));
                }
            }
        }

        foreach (var (ti, di, _) in pairs.OrderByDescending(p => p.score))
        {
            if (matchedTracks.Contains(ti) || matchedDets.Contains(di)) continue;
            matchedTracks.Add(ti);
            matchedDets.Add(di);

            var t = _tracks[ti];
            var d = filtered[di];
            t.Box = d;
            t.LastSeen = now;
            t.MissedFrames = 0;
            if (d.Confidence >= t.BestConfidence || d.Area > t.BestArea * 1.15)
            {
                t.BestConfidence = Math.Max(t.BestConfidence, d.Confidence);
                t.Label = d.Label;
            }

            if (!t.Confirmed && (now - t.FirstSeen).TotalSeconds >= detCfg.MinDwellSeconds)
            {
                ConfirmTrack(t, frame, now, detCfg.EnablePlateOcr);
            }
            else if (t.Confirmed && t.VisitId.HasValue)
            {
                // Upgrade photo if vehicle moved more clearly into bay within first 30s
                string? newFull = null;
                string? newCrop = null;
                string? newPlatePhoto = null;
                string? newPlateText = null;
                double? newPlateConf = null;
                if ((now - t.FirstSeen).TotalSeconds <= 30 &&
                    (now - t.LastPhotoUpgrade).TotalSeconds >= 4 &&
                    d.Area > t.BestArea * 1.18)
                {
                    var oldFull = t.FullPhotoUrl;
                    var oldCrop = t.CropPhotoUrl;
                    var oldPlate = t.PlatePhotoUrl;
                    (newFull, newCrop, var pUrl, var pText, var pConf) = SaveSnapshots(frame, t, now, detCfg.EnablePlateOcr);
                    t.FullPhotoUrl = newFull;
                    t.CropPhotoUrl = newCrop;
                    t.BestArea = d.Area;
                    t.LastPhotoUpgrade = now;
                    DeleteRelativeCapture(oldFull);
                    DeleteRelativeCapture(oldCrop);
                    if (!string.IsNullOrEmpty(pText) || (string.IsNullOrEmpty(t.PlatePhotoUrl) && !string.IsNullOrEmpty(pUrl)))
                    {
                        if (!string.IsNullOrEmpty(oldPlate) && oldPlate != pUrl) DeleteRelativeCapture(oldPlate);
                        t.PlatePhotoUrl = pUrl;
                        t.LicensePlate = string.IsNullOrEmpty(pText) ? t.LicensePlate : pText;
                        t.PlateConfidence = pConf;
                        newPlatePhoto = pUrl;
                        newPlateText = t.LicensePlate;
                        newPlateConf = pConf;
                    }
                    else if (!string.IsNullOrEmpty(pUrl))
                    {
                        DeleteRelativeCapture(pUrl);
                    }
                }

                if (newFull != null || (now - t.LastDbSync).TotalSeconds >= 4)
                {
                    _db.UpdateVisitProgress(
                        t.VisitId.Value, t.DwellSeconds, newFull, newCrop, t.Label, t.BestConfidence,
                        newPlatePhoto, newPlateText, newPlateConf);
                    t.LastDbSync = now;
                }
            }
        }

        // Create new tracks for unmatched detections
        for (int di = 0; di < filtered.Count; di++)
        {
            if (matchedDets.Contains(di)) continue;
            var d = filtered[di];
            _tracks.Add(new TrackState
            {
                TrackId = _nextTrackId++,
                Box = d,
                Label = d.Label,
                BestConfidence = d.Confidence,
                BestArea = d.Area,
                FirstSeen = now,
                LastSeen = now,
                LastDbSync = now,
                LastPhotoUpgrade = now
            });
        }

        // Retire tracks unseen longer than ExitTimeoutSeconds
        for (int i = _tracks.Count - 1; i >= 0; i--)
        {
            var t = _tracks[i];
            if (matchedTracks.Contains(i)) continue;
            t.MissedFrames++;
            var unseenSeconds = (now - t.LastSeen).TotalSeconds;
            if (unseenSeconds >= detCfg.ExitTimeoutSeconds)
            {
                if (t.Confirmed && t.VisitId.HasValue)
                {
                    _db.CompleteVisit(t.VisitId.Value, t.LastSeen, t.DwellSeconds);
                }
                _tracks.RemoveAt(i);
            }
        }

        // Draw overlays directly onto a caller-owned preview frame via separate helper
        var dtos = _tracks.Select(t => new ActiveTrackDto
        {
            TrackId = t.TrackId,
            VisitId = t.VisitId,
            Label = t.Label,
            DwellSeconds = t.DwellSeconds,
            Confirmed = t.Confirmed
        }).ToList();

        return (dtos, filtered.Count);
        }
    }

    public void DrawOverlay(Mat frame, RoiZone roi, bool isCapturing, string scheduleBanner)
    {
        lock (_trackerLock)
        {
            DrawOverlayLocked(frame, roi, isCapturing, scheduleBanner);
        }
    }

    private void DrawOverlayLocked(Mat frame, RoiZone roi, bool isCapturing, string scheduleBanner)
    {
        // Use BGR order for yellow Wash Bay zone rectangle
        if (roi.Enabled)
        {
            var rx1 = (int)(roi.X1 * frame.Width);
            var ry1 = (int)(roi.Y1 * frame.Height);
            var rx2 = (int)(roi.X2 * frame.Width);
            var ry2 = (int)(roi.Y2 * frame.Height);
            var zoneColor = isCapturing ? new Scalar(21, 204, 250) : new Scalar(184, 163, 148);
            Cv2.Rectangle(frame, new Rect(rx1, ry1, rx2 - rx1, ry2 - ry1), zoneColor, 2);
            Cv2.PutText(frame, "WASH BAY ZONE", new Point(rx1 + 8, Math.Max(20, ry1 - 8)),
                HersheyFonts.HersheySimplex, 0.48, zoneColor, 1, LineTypes.AntiAlias);
        }

        foreach (var t in _tracks)
        {
            if (t.MissedFrames > 2) continue;
            var color = t.Confirmed ? new Scalar(34, 197, 94) : new Scalar(59, 130, 246);
            var rx = Math.Clamp(t.Box.X, 0, Math.Max(0, frame.Width - 1));
            var ry = Math.Clamp(t.Box.Y, 0, Math.Max(0, frame.Height - 1));
            var rw = Math.Clamp(t.Box.Width, 1, Math.Max(1, frame.Width - rx));
            var rh = Math.Clamp(t.Box.Height, 1, Math.Max(1, frame.Height - ry));
            var rect = new Rect(rx, ry, rw, rh);
            Cv2.Rectangle(frame, rect, color, 2);

            var status = t.Confirmed ? "CAPTURED" : "WAITING";
            var text = $"{t.Label} #{t.TrackId}  {DatabaseService.FormatDuration(t.DwellSeconds)}  [{status}]";
            var textSize = Cv2.GetTextSize(text, HersheyFonts.HersheySimplex, 0.5, 1, out _);
            var labelY = Math.Max(textSize.Height + 10, ry);
            var bgRect = new Rect(rx, labelY - textSize.Height - 10,
                Math.Min(frame.Width - rx, textSize.Width + 12), textSize.Height + 10);
            Cv2.Rectangle(frame, bgRect, color, -1);
            Cv2.PutText(frame, text, new Point(bgRect.X + 6, bgRect.Y + bgRect.Height - 5),
                HersheyFonts.HersheySimplex, 0.5, new Scalar(15, 23, 42), 1, LineTypes.AntiAlias);
        }

        // Top HUD bar (high opacity so it cleanly covers DVR's top-left OSD text)
        using var overlay = frame.Clone();
        Cv2.Rectangle(overlay, new Rect(0, 0, frame.Width, 34), new Scalar(15, 23, 42), -1);
        Cv2.AddWeighted(overlay, 0.92, frame, 0.08, 0, frame);

        var dotColor = isCapturing ? new Scalar(34, 197, 94) : new Scalar(245, 158, 11);
        Cv2.Circle(frame, new Point(14, 17), 5, dotColor, -1);
        var stamp = $"{_cameraName}  |  {DateTime.Now:yyyy-MM-dd HH:mm:ss}  |  {scheduleBanner}";
        Cv2.PutText(frame, stamp, new Point(26, 22),
            HersheyFonts.HersheySimplex, 0.48, Scalar.White, 1, LineTypes.AntiAlias);
    }

    public void CloseAllTracks(string note)
    {
        lock (_trackerLock)
        {
            CloseAllTracksLocked(note);
        }
    }

    private void CloseAllTracksLocked(string note)
    {
        foreach (var t in _tracks)
        {
            if (t.Confirmed && t.VisitId.HasValue)
            {
                _db.CompleteVisit(t.VisitId.Value, t.LastSeen, t.DwellSeconds, note);
            }
        }
        _tracks.Clear();
    }

    private void ConfirmTrack(TrackState t, Mat frame, DateTime now, bool enablePlateOcr)
    {
        var (fullUrl, cropUrl, plateUrl, plateText, plateConf) = SaveSnapshots(frame, t, now, enablePlateOcr);
        t.FullPhotoUrl = fullUrl;
        t.CropPhotoUrl = cropUrl;
        t.PlatePhotoUrl = plateUrl;
        t.LicensePlate = plateText;
        t.PlateConfidence = plateConf;
        t.BestArea = t.Box.Area;
        t.LastPhotoUpgrade = now;
        t.LastDbSync = now;
        t.Confirmed = true;

        var visit = new VehicleVisit
        {
            CameraId = _cameraId,
            CameraName = _cameraName,
            VehicleType = t.Label,
            Confidence = Math.Round(t.BestConfidence, 3),
            EntryTime = t.FirstSeen.ToString("yyyy-MM-dd HH:mm:ss"),
            DwellSeconds = t.DwellSeconds,
            Status = "standing",
            FullPhotoPath = fullUrl,
            CropPhotoPath = cropUrl,
            PlatePhotoPath = plateUrl,
            LicensePlate = plateText,
            PlateConfidence = plateConf
        };
        t.VisitId = _db.InsertVisit(visit);
    }

    private (string fullUrl, string cropUrl, string plateUrl, string plateText, double plateConf) SaveSnapshots(
        Mat frame, TrackState t, DateTime now, bool enablePlateOcr)
    {
        var dateFolder = now.ToString("yyyy-MM-dd");
        var dir = Path.Combine(_db.CapturesRoot, dateFolder);
        Directory.CreateDirectory(dir);

        var fileBase = $"{_cameraId}_{now:yyyyMMdd_HHmmss}_t{t.TrackId}";
        var fullName = $"{fileBase}_full.jpg";
        var cropName = $"{fileBase}_crop.jpg";
        var plateName = $"{fileBase}_plate.jpg";

        // Save annotated full frame (clamp box cleanly if resolution changed mid-visit)
        var bx = Math.Clamp(t.Box.X, 0, Math.Max(0, frame.Width - 1));
        var by = Math.Clamp(t.Box.Y, 0, Math.Max(0, frame.Height - 1));
        var bw = Math.Clamp(t.Box.Width, 1, Math.Max(1, frame.Width - bx));
        var bh = Math.Clamp(t.Box.Height, 1, Math.Max(1, frame.Height - by));
        using (var annotated = frame.Clone())
        {
            var r = new Rect(bx, by, bw, bh);
            Cv2.Rectangle(annotated, r, new Scalar(34, 197, 94), 3);
            var tag = $"{_cameraName} | {t.Label} | {now:HH:mm:ss}";
            Cv2.Rectangle(annotated, new Rect(0, Math.Max(0, annotated.Height - 32), annotated.Width, Math.Min(32, annotated.Height)), new Scalar(15, 23, 42), -1);
            Cv2.PutText(annotated, tag, new Point(12, Math.Max(16, annotated.Height - 10)),
                HersheyFonts.HersheySimplex, 0.6, Scalar.White, 1, LineTypes.AntiAlias);
            Cv2.ImWrite(Path.Combine(dir, fullName), annotated, new ImageEncodingParam(ImwriteFlags.JpegQuality, 88));
        }

        // Save padded vehicle crop & optionally detect/read its number plate
        var padX = (int)(bw * 0.12);
        var padY = (int)(bh * 0.12);
        var cx = Math.Clamp(bx - padX, 0, Math.Max(0, frame.Width - 1));
        var cy = Math.Clamp(by - padY, 0, Math.Max(0, frame.Height - 1));
        var cw = Math.Clamp(bw + padX * 2, 0, frame.Width - cx);
        var ch = Math.Clamp(bh + padY * 2, 0, frame.Height - cy);
        string plateUrl = "";
        string plateText = "";
        double plateConf = 0;

        if (cw > 10 && ch > 10)
        {
            using var crop = new Mat(frame, new Rect(cx, cy, cw, ch));
            Cv2.ImWrite(Path.Combine(dir, cropName), crop, new ImageEncodingParam(ImwriteFlags.JpegQuality, 92));

            if (enablePlateOcr)
            {
                var pr = _plateService.CaptureAndRead(
                    crop,
                    Path.Combine(dir, plateName),
                    $"/captures/{dateFolder}/{plateName}");
                plateUrl = pr.PlatePhotoUrl;
                plateText = pr.PlateText;
                plateConf = pr.Confidence;
            }
        }

        return ($"/captures/{dateFolder}/{fullName}", $"/captures/{dateFolder}/{cropName}", plateUrl, plateText, plateConf);
    }

    private void DeleteRelativeCapture(string? relativeUrl)
    {
        if (string.IsNullOrWhiteSpace(relativeUrl)) return;
        try
        {
            var rel = relativeUrl.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
            if (rel.StartsWith("captures" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                rel = rel[("captures" + Path.DirectorySeparatorChar).Length..];
            var fullPath = Path.GetFullPath(Path.Combine(_db.CapturesRoot, rel));
            var rootPath = Path.GetFullPath(_db.CapturesRoot) + Path.DirectorySeparatorChar;
            if (fullPath.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase) && File.Exists(fullPath))
                File.Delete(fullPath);
        }
        catch { }
    }

    private static bool IsInsideRoi(DetectedBox d, int frameW, int frameH, RoiZone roi)
    {
        if (!roi.Enabled) return true;
        var nx = d.BottomCenterX / frameW;
        var ny = d.BottomCenterY / frameH;
        var cx = d.CenterX / frameW;
        var cy = d.CenterY / frameH;
        bool bottomIn = nx >= roi.X1 && nx <= roi.X2 && ny >= roi.Y1 && ny <= roi.Y2;
        bool centerIn = cx >= roi.X1 && cx <= roi.X2 && cy >= roi.Y1 && cy <= roi.Y2;
        return bottomIn || centerIn;
    }

    private static double NormalizedCenterDistance(DetectedBox a, DetectedBox b, int frameW, int frameH)
    {
        var dx = (a.CenterX - b.CenterX) / frameW;
        var dy = (a.CenterY - b.CenterY) / frameH;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
