using System.Text;
using CarWashMonitor;
using CarWashMonitor.Models;
using CarWashMonitor.Services;
using Microsoft.Extensions.FileProviders;

// Support headless CLI mode (for testing / servers) and native Desktop App mode (default)
var headless = args.Contains("--headless", StringComparer.OrdinalIgnoreCase);
var startMinimized = args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);

if (headless)
{
    var app = BuildWebApp(args);
    app.Run();
}
else
{
    var staThread = new Thread(() => DesktopHost.Run(() => BuildWebApp(args), startMinimized));
    staThread.SetApartmentState(ApartmentState.STA);
    staThread.Start();
    staThread.Join();
}

static WebApplication BuildWebApp(string[] args)
{
    AppPaths.EnsureSeeded();

    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = args,
        ContentRootPath = AppPaths.AppDir
    });

    builder.Services.AddSingleton<ConfigStore>();
    builder.Services.AddSingleton<ScheduleService>();
    builder.Services.AddSingleton<DatabaseService>();
    builder.Services.AddSingleton<VehicleDetector>();
    builder.Services.AddSingleton<LicensePlateService>();
    builder.Services.AddSingleton<NetworkScanner>();
    builder.Services.AddSingleton<CameraManager>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<CameraManager>());

    builder.Services.ConfigureHttpJsonOptions(options =>
    {
        options.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    });

    var app = builder.Build();

    var capturesDir = AppPaths.CapturesDir;
    Directory.CreateDirectory(capturesDir);

    app.UseDefaultFiles();
    app.UseStaticFiles();
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(capturesDir),
        RequestPath = "/captures"
    });

    // ---- Status & Schedule ----
    app.MapGet("/api/status", (
        ConfigStore configStore,
        ScheduleService scheduleService,
        CameraManager cameraManager,
        VehicleDetector detector,
        LicensePlateService plateService,
        DatabaseService db) =>
    {
        var cfg = configStore.Get();
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        return Results.Ok(new
        {
            schedule = scheduleService.Evaluate(cfg.Schedule),
            cameras = cameraManager.GetStatuses(),
            summary = db.GetSummary(today),
            detector = detector.GetStatus(cfg.Detection.DetectorMode),
            plateDetector = plateService.GetStatus(cfg.Detection.EnablePlateOcr),
            lanUrls = NetworkScanner.GetLocalLanAddresses().Select(ip => $"http://{ip}:5050").ToList(),
            serverTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            dataRoot = AppPaths.UserRoot
        });
    });

    app.MapGet("/api/config", (ConfigStore configStore) => Results.Ok(configStore.Get()));

    app.MapPut("/api/config", (AppConfig updated, ConfigStore configStore) =>
    {
        var saved = configStore.Update(updated);
        return Results.Ok(saved);
    });

    app.MapPost("/api/schedule/override", (OverrideRequest req, ConfigStore configStore, ScheduleService scheduleService) =>
    {
        var cfg = configStore.Get();
        cfg.Schedule.ManualOverride = req.Enabled;
        var saved = configStore.Update(cfg);
        return Results.Ok(scheduleService.Evaluate(saved.Schedule));
    });

    app.MapPut("/api/cameras/{cameraId}/roi", (string cameraId, RoiZone roi, ConfigStore configStore) =>
    {
        var cfg = configStore.Get();
        var cam = cfg.Cameras.FirstOrDefault(c => string.Equals(c.Id, cameraId, StringComparison.OrdinalIgnoreCase));
        if (cam == null) return Results.NotFound(new { error = "Camera not found" });
        cam.Roi = roi;
        configStore.Update(cfg);
        return Results.Ok(cam.Roi);
    });

    app.MapPost("/api/cameras/{cameraId}/restart", (string cameraId, CameraManager cameraManager) =>
    {
        cameraManager.RestartCamera(cameraId);
        return Results.Ok(new { ok = true });
    });

    // ---- Live MJPEG Video Stream & Snapshot ----
    app.MapGet("/api/cameras/{cameraId}/snapshot", (string cameraId, CameraManager cameraManager) =>
    {
        var worker = cameraManager.GetWorker(cameraId);
        if (worker == null) return Results.NotFound();
        var (jpg, _) = worker.GetLatestFrame();
        if (jpg == null || jpg.Length == 0) return Results.StatusCode(204);
        return Results.File(jpg, "image/jpeg");
    });

    app.MapGet("/api/cameras/{cameraId}/stream", async (string cameraId, HttpContext ctx, CameraManager cameraManager) =>
    {
        var worker = cameraManager.GetWorker(cameraId);
        if (worker == null)
        {
            ctx.Response.StatusCode = 404;
            return;
        }

        ctx.Response.ContentType = "multipart/x-mixed-replace; boundary=frame";
        ctx.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        ctx.Response.Headers.Pragma = "no-cache";

        long lastSeq = -1;
        var ct = ctx.RequestAborted;
        while (!ct.IsCancellationRequested)
        {
            var (jpg, seq) = worker.GetLatestFrame();
            if (jpg != null && seq != lastSeq)
            {
                lastSeq = seq;
                var header = Encoding.ASCII.GetBytes(
                    $"--frame\r\nContent-Type: image/jpeg\r\nContent-Length: {jpg.Length}\r\n\r\n");
                try
                {
                    await ctx.Response.Body.WriteAsync(header, ct);
                    await ctx.Response.Body.WriteAsync(jpg, ct);
                    await ctx.Response.Body.WriteAsync("\r\n"u8.ToArray(), ct);
                    await ctx.Response.Body.FlushAsync(ct);
                }
                catch
                {
                    break;
                }
            }
            try { await Task.Delay(70, ct); } catch { break; }
        }
    });

    // ---- Visits / Vehicle Log ----
    app.MapGet("/api/visits", (string? date, string? cameraId, string? search, int? limit, DatabaseService db) =>
    {
        var d = string.IsNullOrWhiteSpace(date) ? DateTime.Now.ToString("yyyy-MM-dd") : date;
        return Results.Ok(db.QueryVisits(d, cameraId, search, limit ?? 250));
    });

    app.MapGet("/api/summary", (string? date, DatabaseService db) =>
    {
        var d = string.IsNullOrWhiteSpace(date) ? DateTime.Now.ToString("yyyy-MM-dd") : date;
        return Results.Ok(db.GetSummary(d));
    });

    app.MapPut("/api/visits/{id:long}/notes", (long id, NotesRequest req, DatabaseService db) =>
    {
        var ok = db.UpdateNotes(id, req.Notes ?? "");
        return ok ? Results.Ok(new { ok = true }) : Results.NotFound();
    });

    app.MapPut("/api/visits/{id:long}/plate", (long id, PlateRequest req, DatabaseService db) =>
    {
        var ok = db.UpdatePlate(id, req.LicensePlate ?? "");
        return ok ? Results.Ok(new { ok = true, licensePlate = (req.LicensePlate ?? "").Trim().ToUpperInvariant() }) : Results.NotFound();
    });

    app.MapPost("/api/visits/{id:long}/reread-plate", (long id, DatabaseService db, LicensePlateService plateService) =>
    {
        var visit = db.GetVisitById(id);
        if (visit == null) return Results.NotFound();
        var cropAbs = db.ResolveCaptureAbsolutePath(visit.CropPhotoPath);
        if (cropAbs == null || !File.Exists(cropAbs))
            return Results.BadRequest(new { error = "Saved vehicle crop photo not found." });

        using var crop = OpenCvSharp.Cv2.ImRead(cropAbs);
        if (crop.Empty())
            return Results.BadRequest(new { error = "Could not load vehicle crop photo." });

        var plateFileAbs = cropAbs.Replace("_crop.jpg", "_plate.jpg", StringComparison.OrdinalIgnoreCase);
        var plateUrl = visit.CropPhotoPath.Replace("_crop.jpg", "_plate.jpg", StringComparison.OrdinalIgnoreCase);
        if (plateFileAbs == cropAbs)
        {
            plateFileAbs = Path.ChangeExtension(cropAbs, null) + "_plate.jpg";
            plateUrl = visit.CropPhotoPath + "_plate.jpg";
        }

        var result = plateService.CaptureAndRead(crop, plateFileAbs, plateUrl);
        db.UpdatePlate(id, result.PlateText, result.Confidence, string.IsNullOrEmpty(result.PlatePhotoUrl) ? null : result.PlatePhotoUrl);
        return Results.Ok(new
        {
            ok = true,
            licensePlate = result.PlateText,
            plateConfidence = result.Confidence,
            platePhotoPath = string.IsNullOrEmpty(result.PlatePhotoUrl) ? visit.PlatePhotoPath : result.PlatePhotoUrl
        });
    });

    app.MapPost("/api/plate-model/upload", async (HttpRequest request, LicensePlateService plateService, ConfigStore configStore, CancellationToken ct) =>
    {
        if (!request.HasFormContentType)
            return Results.BadRequest(new { error = "Expected multipart/form-data file upload" });

        var form = await request.ReadFormAsync(ct);
        var file = form.Files.GetFile("model");
        if (file == null || file.Length == 0)
            return Results.BadRequest(new { error = "No file uploaded" });

        await using var stream = file.OpenReadStream();
        var (ok, message) = await plateService.SaveUploadedModelAsync(stream, ct);
        var status = plateService.GetStatus(configStore.Get().Detection.EnablePlateOcr);
        return ok
            ? Results.Ok(new { ok = true, message, plateDetector = status })
            : Results.BadRequest(new { ok = false, message, plateDetector = status });
    }).DisableAntiforgery();

    app.MapPost("/api/plate-model/reload", (LicensePlateService plateService, ConfigStore configStore) =>
    {
        plateService.TryLoadModel();
        return Results.Ok(plateService.GetStatus(configStore.Get().Detection.EnablePlateOcr));
    });

    app.MapDelete("/api/visits/{id:long}", (long id, DatabaseService db) =>
    {
        var ok = db.DeleteVisit(id);
        return ok ? Results.Ok(new { ok = true }) : Results.NotFound();
    });

    app.MapGet("/api/visits/export", (string? date, string? cameraId, DatabaseService db) =>
    {
        var d = string.IsNullOrWhiteSpace(date) ? DateTime.Now.ToString("yyyy-MM-dd") : date;
        var csv = db.ExportCsv(d, cameraId);
        var fileName = $"carwash-vehicles-{d}.csv";
        return Results.File(Encoding.UTF8.GetBytes(csv), "text/csv; charset=utf-8", fileName);
    });

    // ---- Wi-Fi LAN Camera Scanner ----
    app.MapGet("/api/network/scan", async (NetworkScanner scanner, CancellationToken ct) =>
    {
        var (subnet, devices) = await scanner.ScanLocalSubnetAsync(ct);
        return Results.Ok(new { subnet, devices });
    });

    // ---- AI Model Upload / Reload ----
    app.MapPost("/api/model/upload", async (HttpRequest request, VehicleDetector detector, ConfigStore configStore, CancellationToken ct) =>
    {
        if (!request.HasFormContentType)
            return Results.BadRequest(new { error = "Expected multipart/form-data file upload" });

        var form = await request.ReadFormAsync(ct);
        var file = form.Files.GetFile("model");
        if (file == null || file.Length == 0)
            return Results.BadRequest(new { error = "No file uploaded" });

        await using var stream = file.OpenReadStream();
        var (ok, message) = await detector.SaveUploadedModelAsync(stream, ct);
        var status = detector.GetStatus(configStore.Get().Detection.DetectorMode);
        return ok
            ? Results.Ok(new { ok = true, message, detector = status })
            : Results.BadRequest(new { ok = false, message, detector = status });
    }).DisableAntiforgery();

    app.MapPost("/api/model/reload", (VehicleDetector detector, ConfigStore configStore) =>
    {
        detector.TryLoadYolo();
        return Results.Ok(detector.GetStatus(configStore.Get().Detection.DetectorMode));
    });

    // ---- Open Captures Folder in Windows Explorer ----
    app.MapPost("/api/captures/open-folder", (DatabaseService db) =>
    {
        try
        {
            var todayDir = Path.Combine(db.CapturesRoot, DateTime.Now.ToString("yyyy-MM-dd"));
            var target = Directory.Exists(todayDir) ? todayDir : db.CapturesRoot;
            Directory.CreateDirectory(target);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true
            });
            return Results.Ok(new { ok = true, path = target });
        }
        catch (Exception ex)
        {
            return Results.Ok(new { ok = false, error = ex.Message });
        }
    });

    var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("CarWashMonitor");
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        logger.LogInformation("CarWash Monitor ready at: http://localhost:5050");
        foreach (var ip in NetworkScanner.GetLocalLanAddresses())
            logger.LogInformation("Open from phone/PC on same Wi-Fi: http://{Ip}:5050", ip);
    });

    return app;
}

public sealed record OverrideRequest(bool Enabled);
public sealed record NotesRequest(string? Notes);
public sealed record PlateRequest(string? LicensePlate);
