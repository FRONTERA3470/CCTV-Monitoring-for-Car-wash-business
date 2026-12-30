using System.Text.Json.Serialization;

namespace CarWashMonitor.Models;

public sealed class AppConfig
{
    public ScheduleConfig Schedule { get; set; } = new();
    public DetectionConfig Detection { get; set; } = new();
    public List<CameraConfig> Cameras { get; set; } =
    [
        new CameraConfig
        {
            Id = "cam1",
            Name = "Bay 1",
            Enabled = true,
            SourceType = "demo",
            SourceUrl = "",
            BrandPreset = "generic",
            FitMode = "contain",
            Roi = new RoiZone { Enabled = true, X1 = 0.14, Y1 = 0.24, X2 = 0.86, Y2 = 0.88 }
        },
        new CameraConfig
        {
            Id = "cam2",
            Name = "Bay 2",
            Enabled = true,
            SourceType = "demo",
            SourceUrl = "",
            BrandPreset = "generic",
            FitMode = "contain",
            Roi = new RoiZone { Enabled = true, X1 = 0.14, Y1 = 0.24, X2 = 0.86, Y2 = 0.88 }
        }
    ];
}

public sealed class ScheduleConfig
{
    public bool Enabled { get; set; } = true;
    /// <summary>Local 24h time string HH:mm (default 08:00).</summary>
    public string StartTime { get; set; } = "08:00";
    /// <summary>Local 24h time string HH:mm (default 22:00).</summary>
    public string EndTime { get; set; } = "22:00";
    /// <summary>DayOfWeek names active (defaults to all 7 days).</summary>
    public List<string> ActiveDays { get; set; } =
    [
        "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"
    ];
    /// <summary>Temporarily capture even outside scheduled hours (for testing/late wash).</summary>
    public bool ManualOverride { get; set; } = false;
}

public sealed class DetectionConfig
{
    /// <summary>Frames per second analyzed per camera (keep 1-4 for low CPU usage).</summary>
    public double DetectionFps { get; set; } = 2.0;
    /// <summary>Seconds a vehicle must stay in view before being logged and photographed.</summary>
    public int MinDwellSeconds { get; set; } = 5;
    /// <summary>Seconds a vehicle can be missing/occluded before closing the visit.</summary>
    public int ExitTimeoutSeconds { get; set; } = 8;
    /// <summary>YOLO confidence threshold (0.20 - 0.85).</summary>
    public double ConfidenceThreshold { get; set; } = 0.42;
    /// <summary>Minimum bounding box area as fraction of frame area (ignores distant background cars).</summary>
    public double MinBoxAreaRatio { get; set; } = 0.04;
    /// <summary>Automatically use YOLOv8 ONNX if available, otherwise fall back to Motion/Contour detector.</summary>
    public string DetectorMode { get; set; } = "auto"; // auto | yolo | motion
    /// <summary>Detect, crop, and OCR vehicle license plates when capturing a vehicle snapshot.</summary>
    public bool EnablePlateOcr { get; set; } = true;
}

public sealed class CameraConfig
{
    public string Id { get; set; } = "cam1";
    public string Name { get; set; } = "Camera";
    public bool Enabled { get; set; } = true;
    /// <summary>demo | rtsp | file | webcam</summary>
    public string SourceType { get; set; } = "demo";
    /// <summary>RTSP URL, HTTP MJPEG URL, local video file path, or webcam index ("0").</summary>
    public string SourceUrl { get; set; } = "";
    public string BrandPreset { get; set; } = "generic";
    public bool UseTcpForRtsp { get; set; } = true;
    /// <summary>contain | fill (use fill to fix squished anamorphic DVR streams)</summary>
    public string FitMode { get; set; } = "contain";
    public RoiZone Roi { get; set; } = new();
}

public sealed class RoiZone
{
    public bool Enabled { get; set; } = false;
    public double X1 { get; set; } = 0.1;
    public double Y1 { get; set; } = 0.2;
    public double X2 { get; set; } = 0.9;
    public double Y2 { get; set; } = 0.9;
}

public sealed class DetectedBox
{
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string Label { get; init; } = "Vehicle";
    public float Confidence { get; init; }

    public double Area => (double)Width * Height;
    public double CenterX => X + Width / 2.0;
    public double CenterY => Y + Height / 2.0;
    public double BottomCenterX => X + Width / 2.0;
    public double BottomCenterY => Y + Height * 0.85;
}

public sealed class VehicleVisit
{
    public long Id { get; set; }
    public string CameraId { get; set; } = "";
    public string CameraName { get; set; } = "";
    public string VehicleType { get; set; } = "Car";
    public double Confidence { get; set; }
    public string EntryTime { get; set; } = "";
    public string? ExitTime { get; set; }
    public int DwellSeconds { get; set; }
    public string Status { get; set; } = "standing"; // standing | completed
    public string FullPhotoPath { get; set; } = "";
    public string CropPhotoPath { get; set; } = "";
    public string PlatePhotoPath { get; set; } = "";
    public string LicensePlate { get; set; } = "";
    public double PlateConfidence { get; set; }
    public string Notes { get; set; } = "";
}

public sealed class CameraStatusDto
{
    public string CameraId { get; set; } = "";
    public string CameraName { get; set; } = "";
    public bool Enabled { get; set; }
    public string SourceType { get; set; } = "";
    public string State { get; set; } = "idle"; // live | demo | standby | connecting | error | disabled
    public string Message { get; set; } = "";
    public double Fps { get; set; }
    public int ActiveVehicles { get; set; }
    public int TotalDetectedBoxes { get; set; }
    public string DetectorEngine { get; set; } = "";
    public string? LastFrameAt { get; set; }
    public bool RoiEnabled { get; set; }
    public string FitMode { get; set; } = "contain";
    public RoiZone Roi { get; set; } = new();
    public List<ActiveTrackDto> ActiveTracks { get; set; } = [];
}

public sealed class ActiveTrackDto
{
    public int TrackId { get; set; }
    public long? VisitId { get; set; }
    public string Label { get; set; } = "Vehicle";
    public int DwellSeconds { get; set; }
    public bool Confirmed { get; set; }
}

public sealed class ScheduleStatusDto
{
    public bool IsCapturing { get; set; }
    public bool WithinSchedule { get; set; }
    public bool ManualOverride { get; set; }
    public bool ScheduleEnabled { get; set; }
    public string StartTime { get; set; } = "08:00";
    public string EndTime { get; set; } = "22:00";
    public string CurrentLocalTime { get; set; } = "";
    public string Reason { get; set; } = "";
    public string NextTransitionText { get; set; } = "";
    public List<string> ActiveDays { get; set; } = [];
}

public sealed class DashboardSummaryDto
{
    public string Date { get; set; } = "";
    public int TotalVehicles { get; set; }
    public int CurrentlyStanding { get; set; }
    public int CompletedVehicles { get; set; }
    public int AverageDwellSeconds { get; set; }
    public int LongestDwellSeconds { get; set; }
    public Dictionary<string, int> ByCamera { get; set; } = [];
    public Dictionary<string, int> ByType { get; set; } = [];
}

public sealed class DiscoveredDeviceDto
{
    public string Ip { get; set; } = "";
    public List<int> OpenPorts { get; set; } = [];
    public string Hint { get; set; } = "Network Device";
    public bool HasRtsp { get; set; }
    public string SuggestedRtspUrl { get; set; } = "";
}

public sealed class DetectorStatusDto
{
    public string Mode { get; set; } = "auto";
    public string ActiveEngine { get; set; } = "";
    public bool YoloModelExists { get; set; }
    public string YoloModelPath { get; set; } = "";
    public long YoloModelBytes { get; set; }
    public string? YoloError { get; set; }
}

public sealed class PlateDetectorStatusDto
{
    public bool Enabled { get; set; } = true;
    public string OcrEngine { get; set; } = "";
    public bool PlateModelExists { get; set; }
    public string PlateModelPath { get; set; } = "";
    public long PlateModelBytes { get; set; }
    public string? Error { get; set; }
}
