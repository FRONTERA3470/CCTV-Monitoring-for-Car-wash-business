using System.Text.Json;
using CarWashMonitor.Models;

namespace CarWashMonitor.Services;

public sealed class ConfigStore
{
    private readonly string _configPath;
    private readonly object _lock = new();
    private AppConfig _current;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public event Action<AppConfig>? OnConfigChanged;

    public ConfigStore(IWebHostEnvironment env)
    {
        AppPaths.EnsureSeeded();
        _configPath = Path.Combine(AppPaths.DataDir, "config.json");
        _current = LoadOrCreate();
    }

    public AppConfig Get()
    {
        lock (_lock)
        {
            var json = JsonSerializer.Serialize(_current, JsonOpts);
            return JsonSerializer.Deserialize<AppConfig>(json, JsonOpts) ?? new AppConfig();
        }
    }

    public AppConfig Update(AppConfig updated)
    {
        Sanitize(updated);
        lock (_lock)
        {
            _current = updated;
            var json = JsonSerializer.Serialize(_current, JsonOpts);
            File.WriteAllText(_configPath, json);
        }

        var snapshot = Get();
        OnConfigChanged?.Invoke(snapshot);
        return snapshot;
    }

    private AppConfig LoadOrCreate()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                var json = File.ReadAllText(_configPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts);
                if (cfg != null)
                {
                    Sanitize(cfg);
                    return cfg;
                }
            }
        }
        catch
        {
            // Fall through to default config creation if file is corrupted.
        }

        var def = new AppConfig();
        Sanitize(def);
        File.WriteAllText(_configPath, JsonSerializer.Serialize(def, JsonOpts));
        return def;
    }

    private static void Sanitize(AppConfig cfg)
    {
        cfg.Schedule ??= new ScheduleConfig();
        if (!TimeOnly.TryParse(cfg.Schedule.StartTime, out _)) cfg.Schedule.StartTime = "08:00";
        if (!TimeOnly.TryParse(cfg.Schedule.EndTime, out _)) cfg.Schedule.EndTime = "22:00";
        if (cfg.Schedule.ActiveDays == null || cfg.Schedule.ActiveDays.Count == 0)
        {
            cfg.Schedule.ActiveDays =
                ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"];
        }

        cfg.Detection ??= new DetectionConfig();
        cfg.Detection.DetectionFps = Math.Clamp(cfg.Detection.DetectionFps, 0.1, 8.0);
        cfg.Detection.MinDwellSeconds = Math.Clamp(cfg.Detection.MinDwellSeconds, 1, 300);
        cfg.Detection.ExitTimeoutSeconds = Math.Clamp(cfg.Detection.ExitTimeoutSeconds, 2, 120);
        cfg.Detection.ConfidenceThreshold = Math.Clamp(cfg.Detection.ConfidenceThreshold, 0.15, 0.90);
        cfg.Detection.MinBoxAreaRatio = Math.Clamp(cfg.Detection.MinBoxAreaRatio, 0.005, 0.50);
        if (cfg.Detection.DetectorMode is not ("auto" or "yolo" or "motion"))
            cfg.Detection.DetectorMode = "auto";

        cfg.Cameras ??= [];
        if (cfg.Cameras.Count == 0)
        {
            cfg.Cameras.Add(new CameraConfig
            {
                Id = "cam1",
                Name = "Bay 1",
                Enabled = true,
                SourceType = "demo",
                BrandPreset = "generic",
                FitMode = "contain"
            });
        }

        // Ensure unique, safe alphanumeric IDs (prevents filename path traversal) for up to 8 cameras
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < cfg.Cameras.Count; i++)
        {
            var cam = cfg.Cameras[i];
            var cleanedId = new string((cam.Id ?? "")
                .Where(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_' || ch == '-')
                .Take(32)
                .ToArray());

            if (string.IsNullOrWhiteSpace(cleanedId) || !usedIds.Add(cleanedId))
            {
                int n = i + 1;
                while (!usedIds.Add($"cam{n}")) n++;
                cam.Id = $"cam{n}";
            }
            else
            {
                cam.Id = cleanedId;
            }

            if (string.IsNullOrWhiteSpace(cam.Name)) cam.Name = $"Bay {i + 1}";
            cam.Roi ??= new RoiZone();
            cam.Roi.X1 = Math.Clamp(cam.Roi.X1, 0, 0.95);
            cam.Roi.Y1 = Math.Clamp(cam.Roi.Y1, 0, 0.95);
            cam.Roi.X2 = Math.Clamp(cam.Roi.X2, Math.Min(0.99, cam.Roi.X1 + 0.05), 1.0);
            cam.Roi.Y2 = Math.Clamp(cam.Roi.Y2, Math.Min(0.99, cam.Roi.Y1 + 0.05), 1.0);
            if (cam.SourceType is not ("demo" or "rtsp" or "file" or "webcam"))
                cam.SourceType = "rtsp";
            if (cam.FitMode is not ("contain" or "fill"))
                cam.FitMode = "contain";
        }
        if (cfg.Cameras.Count > 8)
            cfg.Cameras = cfg.Cameras.Take(8).ToList();
    }
}
