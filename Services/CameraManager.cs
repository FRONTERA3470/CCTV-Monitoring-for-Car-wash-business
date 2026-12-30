using CarWashMonitor.Models;

namespace CarWashMonitor.Services;

public sealed class CameraManager : IHostedService, IDisposable
{
    private readonly ConfigStore _configStore;
    private readonly ScheduleService _scheduleService;
    private readonly VehicleDetector _detector;
    private readonly DatabaseService _db;
    private readonly Dictionary<string, CameraWorker> _workers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    public CameraManager(
        ConfigStore configStore,
        ScheduleService scheduleService,
        VehicleDetector detector,
        DatabaseService db)
    {
        _configStore = configStore;
        _scheduleService = scheduleService;
        _detector = detector;
        _db = db;
        _configStore.OnConfigChanged += HandleConfigChanged;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        SyncWorkers(_configStore.Get());
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            foreach (var w in _workers.Values)
                w.Stop();
        }
        return Task.CompletedTask;
    }

    private void HandleConfigChanged(AppConfig cfg)
    {
        SyncWorkers(cfg);
    }

    private void SyncWorkers(AppConfig cfg)
    {
        lock (_lock)
        {
            var desiredIds = cfg.Cameras.Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var stale in _workers.Keys.Where(id => !desiredIds.Contains(id)).ToList())
            {
                _workers[stale].Dispose();
                _workers.Remove(stale);
            }

            for (int i = 0; i < cfg.Cameras.Count; i++)
            {
                var cam = cfg.Cameras[i];
                if (_workers.TryGetValue(cam.Id, out var existing))
                {
                    var prev = existing.GetStatus();
                    bool sourceChanged = !string.Equals(prev.SourceType, cam.SourceType, StringComparison.OrdinalIgnoreCase);
                    existing.ApplyConfig(cam, cfg.Detection);
                    // Restart worker cleanly if source changed or URL may have been updated
                    if (sourceChanged || cam.SourceType is "rtsp" or "file" or "webcam")
                        existing.Start();
                }
                else
                {
                    var worker = new CameraWorker(cam, i, _configStore, _scheduleService, _detector, _db);
                    _workers[cam.Id] = worker;
                    worker.Start();
                }
            }
        }
    }

    public List<CameraStatusDto> GetStatuses()
    {
        lock (_lock)
        {
            var order = _configStore.Get().Cameras.Select(c => c.Id).ToList();
            return order
                .Where(_workers.ContainsKey)
                .Select(id => _workers[id].GetStatus())
                .ToList();
        }
    }

    public CameraWorker? GetWorker(string cameraId)
    {
        lock (_lock)
        {
            return _workers.GetValueOrDefault(cameraId);
        }
    }

    public void RestartCamera(string cameraId)
    {
        lock (_lock)
        {
            if (_workers.TryGetValue(cameraId, out var w))
                w.Start();
        }
    }

    public void Dispose()
    {
        _configStore.OnConfigChanged -= HandleConfigChanged;
        lock (_lock)
        {
            foreach (var w in _workers.Values)
                w.Dispose();
            _workers.Clear();
        }
    }
}
