namespace CarWashMonitor.Services;

/// <summary>
/// Resolves user-writable data directories (data/, captures/, models/).
/// Uses %LOCALAPPDATA%\CarWashMonitor when installed in Program Files or when writable check fails,
/// and seeds default config.json / yolov8n.onnx from the application directory on first launch.
/// </summary>
public static class AppPaths
{
    public static string AppDir { get; } = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    public static string UserRoot { get; } = ResolveUserRoot();
    public static string DataDir { get; } = Path.Combine(UserRoot, "data");
    public static string CapturesDir { get; } = Path.Combine(UserRoot, "captures");
    public static string ModelsDir { get; } = Path.Combine(UserRoot, "models");
    public static string WebViewDataDir { get; } = Path.Combine(UserRoot, "webview2");

    public static void EnsureSeeded()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(CapturesDir);
        Directory.CreateDirectory(ModelsDir);
        Directory.CreateDirectory(WebViewDataDir);

        // Seed config.json from install folder if not present yet
        var targetCfg = Path.Combine(DataDir, "config.json");
        var seedCfg = Path.Combine(AppDir, "data", "config.json");
        if (!File.Exists(targetCfg) && File.Exists(seedCfg) && !SamePath(targetCfg, seedCfg))
        {
            File.Copy(seedCfg, targetCfg, overwrite: false);
        }

        // Seed yolov8n.onnx from install folder if not present yet
        var targetModel = Path.Combine(ModelsDir, "yolov8n.onnx");
        var seedModel = Path.Combine(AppDir, "models", "yolov8n.onnx");
        if (!File.Exists(targetModel) && File.Exists(seedModel) && !SamePath(targetModel, seedModel))
        {
            File.Copy(seedModel, targetModel, overwrite: false);
        }

        // Seed plate_detector.onnx from install folder if not present yet
        var targetPlateModel = Path.Combine(ModelsDir, "plate_detector.onnx");
        var seedPlateModel = Path.Combine(AppDir, "models", "plate_detector.onnx");
        if (!File.Exists(targetPlateModel) && File.Exists(seedPlateModel) && !SamePath(targetPlateModel, seedPlateModel))
        {
            File.Copy(seedPlateModel, targetPlateModel, overwrite: false);
        }
    }

    private static string ResolveUserRoot()
    {
        // Always use %LOCALAPPDATA%\CarWashMonitor if installed under Program Files or read-only dir
        var progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var isInstalled =
            (!string.IsNullOrEmpty(progFiles) && AppDir.StartsWith(progFiles, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(progFilesX86) && AppDir.StartsWith(progFilesX86, StringComparison.OrdinalIgnoreCase)) ||
            AppDir.Contains(@"\Programs\CarWash Monitor", StringComparison.OrdinalIgnoreCase);

        if (isInstalled)
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CarWashMonitor");

        // Portable mode next to the .exe (if writable)
        try
        {
            var probe = Path.Combine(AppDir, ".write_test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return AppDir;
        }
        catch
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CarWashMonitor");
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
}
