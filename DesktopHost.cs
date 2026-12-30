using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CarWashMonitor.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace CarWashMonitor;

public static class DesktopHost
{
    private const string MutexName = @"Local\CarWashMonitor_SingleInstance_v1";
    private const string ShowEventName = @"Local\CarWashMonitor_ShowWindow_v1";

    public static void Run(Func<WebApplication> buildServer, bool startMinimized)
    {
        using var mutex = new Mutex(true, MutexName, out var isFirstInstance);
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);

        if (!isFirstInstance)
        {
            // Ask the already-running instance to bring its window to the front
            try { showEvent.Set(); } catch { }
            return;
        }

        AppPaths.EnsureSeeded();

        // Start embedded ASP.NET Core backend on background thread
        var serverReady = new ManualResetEventSlim(false);
        Exception? serverError = null;
        WebApplication? serverApp = null;

        var serverThread = new Thread(() =>
        {
            try
            {
                serverApp = buildServer();
                serverApp.Lifetime.ApplicationStarted.Register(() => serverReady.Set());
                serverApp.Run();
            }
            catch (Exception ex)
            {
                serverError = ex;
                serverReady.Set();
            }
        })
        {
            IsBackground = true,
            Name = "CarWashMonitor-WebServer"
        };
        serverThread.Start();

        serverReady.Wait(TimeSpan.FromSeconds(15));
        if (serverError != null)
        {
            System.Windows.MessageBox.Show(
                $"CarWash Monitor could not start its local service on port 5050:\n\n{serverError.Message}",
                "CarWash Monitor",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        // Launch native WPF + WebView2 window on the STA UI thread
        var wpfApp = new System.Windows.Application
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown
        };

        var mainWindow = CreateMainWindow(serverApp, wpfApp, startMinimized);

        // Listen for second-instance activation requests
        var stopSignalWatcher = new CancellationTokenSource();
        Task.Run(() =>
        {
            while (!stopSignalWatcher.IsCancellationRequested)
            {
                if (showEvent.WaitOne(500))
                {
                    mainWindow.Dispatcher.Invoke(() => RestoreWindow(mainWindow));
                }
            }
        });

        wpfApp.Run();

        stopSignalWatcher.Cancel();
        try { serverApp?.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); } catch { }
    }

    private static Window CreateMainWindow(WebApplication? serverApp, System.Windows.Application wpfApp, bool startMinimized)
    {
        var window = new Window
        {
            Title = "CarWash Monitor",
            Width = 1280,
            Height = 820,
            MinWidth = 900,
            MinHeight = 600,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            WindowState = WindowState.Maximized,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(241, 245, 249))
        };

        var iconPath = Path.Combine(AppPaths.AppDir, "app.ico");
        if (File.Exists(iconPath))
        {
            try { window.Icon = BitmapFrame.Create(new Uri(iconPath, UriKind.Absolute)); } catch { }
        }

        var grid = new System.Windows.Controls.Grid();
        var loadingText = new System.Windows.Controls.TextBlock
        {
            Text = "Loading CarWash Monitor…",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(51, 65, 85)),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var webView = new WebView2
        {
            DefaultBackgroundColor = Drawing.Color.FromArgb(255, 241, 245, 249)
        };

        grid.Children.Add(loadingText);
        grid.Children.Add(webView);
        window.Content = grid;

        // System tray icon so closing the window keeps 08:00-22:00 recording active
        var isExiting = false;
        var trayTipShown = false;
        var trayIcon = CreateTrayIcon(iconPath, window, () =>
        {
            isExiting = true;
            wpfApp.Shutdown();
        });

        window.Closing += (_, e) =>
        {
            if (!isExiting)
            {
                e.Cancel = true;
                window.Hide();
                if (!trayTipShown)
                {
                    trayTipShown = true;
                    trayIcon.ShowBalloonTip(
                        3000,
                        "CarWash Monitor is still running",
                        "Monitoring continues in the background. Right-click this tray icon to Open or Exit.",
                        Forms.ToolTipIcon.Info);
                }
            }
        };

        window.Closed += (_, _) =>
        {
            trayIcon.Visible = false;
            trayIcon.Dispose();
            try { webView.Dispose(); } catch { }
        };

        window.Loaded += async (_, _) =>
        {
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(userDataFolder: AppPaths.WebViewDataDir);
                await webView.EnsureCoreWebView2Async(env);

                var settings = webView.CoreWebView2.Settings;
                settings.AreDefaultContextMenusEnabled = true;
                settings.IsStatusBarEnabled = false;
                settings.AreDevToolsEnabled = false;

                webView.CoreWebView2.NavigationCompleted += (_, _) =>
                {
                    loadingText.Visibility = Visibility.Collapsed;
                };

                // Open external links in default browser
                webView.CoreWebView2.NewWindowRequested += (_, e) =>
                {
                    e.Handled = true;
                    OpenUrl(e.Uri);
                };

                webView.Source = new Uri("http://127.0.0.1:5050/");
            }
            catch (Exception ex)
            {
                loadingText.Text =
                    $"WebView2 Runtime is required to display the desktop window.\n{ex.Message}\n\n" +
                    "Opening in your browser instead: http://localhost:5050";
                OpenUrl("http://localhost:5050");
            }
        };

        if (startMinimized)
        {
            window.ShowInTaskbar = false;
            window.Opacity = 0;
            window.Show();
            window.Hide();
            window.Opacity = 1;
            window.ShowInTaskbar = true;
        }
        else
        {
            window.Show();
        }

        return window;
    }

    private static Forms.NotifyIcon CreateTrayIcon(string iconPath, Window window, Action onExit)
    {
        Drawing.Icon icon = File.Exists(iconPath)
            ? new Drawing.Icon(iconPath)
            : Drawing.SystemIcons.Application;

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open CarWash Monitor", null, (_, _) => window.Dispatcher.Invoke(() => RestoreWindow(window)));
        menu.Items.Add("Open Photos Folder", null, (_, _) => OpenPhotosFolder());
        menu.Items.Add("Open in Web Browser", null, (_, _) => OpenUrl("http://localhost:5050"));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit (Stop Monitoring)", null, (_, _) => window.Dispatcher.Invoke(onExit));

        var notify = new Forms.NotifyIcon
        {
            Icon = icon,
            Text = "CarWash Monitor — Running",
            Visible = true,
            ContextMenuStrip = menu
        };
        notify.DoubleClick += (_, _) => window.Dispatcher.Invoke(() => RestoreWindow(window));
        return notify;
    }

    private static void RestoreWindow(Window window)
    {
        if (!window.IsVisible) window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
        window.Focus();
    }

    private static void OpenPhotosFolder()
    {
        try
        {
            var today = Path.Combine(AppPaths.CapturesDir, DateTime.Now.ToString("yyyy-MM-dd"));
            var target = Directory.Exists(today) ? today : AppPaths.CapturesDir;
            Directory.CreateDirectory(target);
            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
        }
        catch { }
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true }); } catch { }
    }
}
