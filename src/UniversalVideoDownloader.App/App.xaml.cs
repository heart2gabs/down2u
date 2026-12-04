using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.App.ViewModels;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Downloads;
using UniversalVideoDownloader.Infrastructure.Extractors;
using UniversalVideoDownloader.Infrastructure.Logging;
using UniversalVideoDownloader.Infrastructure.Media;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;
using UniversalVideoDownloader.Infrastructure.Storage;

namespace UniversalVideoDownloader.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\down2u_SingleInstance_Mutex_v1";
    private const string BringToFrontEventName = @"Local\down2u_BringToFront_Event_v1";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _bringToFrontEvent;
    private CancellationTokenSource? _ipcCts;
    private ServiceProvider? _serviceProvider;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            // Signal the running instance to pop to foreground and exit cleanly
            try
            {
                using var existingEvent = EventWaitHandle.OpenExisting(BringToFrontEventName);
                existingEvent.Set();
            }
            catch
            {
                // Ignore race
            }
            Shutdown(0);
            return;
        }

        _bringToFrontEvent = new EventWaitHandle(false, EventResetMode.AutoReset, BringToFrontEventName);
        _ipcCts = new CancellationTokenSource();

        var services = new ServiceCollection();
        ConfigureServices(services);
        _serviceProvider = services.BuildServiceProvider();

        var logger = _serviceProvider.GetRequiredService<IDiagnosticsLogger>();
        DispatcherUnhandledException += (_, exArgs) =>
        {
            logger.Error("UnhandledUI", "Unhandled WPF dispatcher exception", exArgs.Exception);
            exArgs.Handled = true;
        };

        var settingsService = _serviceProvider.GetRequiredService<ISettingsService>();
        var settings = settingsService.LoadAsync().GetAwaiter().GetResult();

        LocalizationService.Instance.SetLanguage(settings.Language);
        var themeManager = _serviceProvider.GetRequiredService<ThemeManager>();
        themeManager.ApplyTheme(settings.Theme, settings.AccentColorHex);

        var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
        MainWindow = mainWindow;

        StartBringToFrontListener(mainWindow);

        var startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (startMinimized && settings.MinimizeToTray)
        {
            mainWindow.WindowState = WindowState.Minimized;
            mainWindow.Show();
            mainWindow.Hide();
        }
        else
        {
            mainWindow.Show();
        }

        // If user launched with a URL argument, analyze immediately
        var urlArg = e.Args.FirstOrDefault(a => a.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                                a.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(urlArg))
        {
            var vm = _serviceProvider.GetRequiredService<MainViewModel>();
            _ = vm.Home.AnalyzeUrlExternalAsync(urlArg);
        }

#if DEBUG
        var qaIndex = Array.FindIndex(e.Args, a => a.Equals("--render-qa", StringComparison.OrdinalIgnoreCase));
        if (qaIndex >= 0 && qaIndex + 1 < e.Args.Length)
        {
            var outDir = e.Args[qaIndex + 1];
            _ = RunVisualQaCaptureAsync(mainWindow, _serviceProvider.GetRequiredService<MainViewModel>(), themeManager, outDir);
        }
#endif
    }

#if DEBUG
    private async Task RunVisualQaCaptureAsync(MainWindow window, MainViewModel vm, ThemeManager themeManager, string outDir)
    {
        try
        {
            System.IO.Directory.CreateDirectory(outDir);
            // Wait up to 15s for initial analysis if a URL arg was supplied
            for (var i = 0; i < 60 && (vm.Home.IsAnalyzing || (!string.IsNullOrWhiteSpace(vm.Home.UrlInput) && !vm.Home.HasAnalysisResult && string.IsNullOrEmpty(vm.Home.ErrorMessage))); i++)
            {
                await Task.Delay(250);
            }
            await Task.Delay(400);

            async Task SnapAsync(string name)
            {
                window.UpdateLayout();
                await Task.Delay(250);
                var w = (int)Math.Max(1, window.ActualWidth);
                var h = (int)Math.Max(1, window.ActualHeight);
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                var dv = new System.Windows.Media.DrawingVisual();
                using (var dc = dv.RenderOpen())
                {
                    var bg = (System.Windows.Media.Brush)Resources["WindowFallbackBackgroundBrush"];
                    dc.DrawRectangle(bg, null, new Rect(0, 0, w, h));
                    dc.DrawRectangle(new System.Windows.Media.VisualBrush(window.Content as System.Windows.Media.Visual) { Stretch = System.Windows.Media.Stretch.None, AlignmentX = System.Windows.Media.AlignmentX.Left, AlignmentY = System.Windows.Media.AlignmentY.Top }, null, new Rect(0, 0, w, h));
                }
                rtb.Render(dv);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                await using var fs = System.IO.File.Create(System.IO.Path.Combine(outDir, name));
                encoder.Save(fs);
            }

            vm.SelectedTabIndex = 0;
            await SnapAsync("qa_1_home_dark.png");

            vm.SelectedTabIndex = 2;
            await Task.Delay(500);
            await SnapAsync("qa_3_history_dark.png");

            vm.SelectedTabIndex = 3;
            await Task.Delay(500);
            await SnapAsync("qa_4_settings_dark.png");

            vm.Settings.SelectedCategory = "advanced";
            await Task.Delay(400);
            await SnapAsync("qa_4b_settings_advanced_dark.png");

            themeManager.ApplyTheme(Core.Enums.AppThemeMode.Light, "#A7CCF7", window);
            vm.SelectedTabIndex = 0;
            await SnapAsync("qa_5_home_light.png");

            vm.SelectedTabIndex = 2;
            await Task.Delay(400);
            await SnapAsync("qa_6_history_light.png");
        }
        finally
        {
            window.AllowTrueClose = true;
            window.Close();
        }
    }
#endif

    private void StartBringToFrontListener(MainWindow window)
    {
        var token = _ipcCts!.Token;
        _ = Task.Run(() =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (_bringToFrontEvent?.WaitOne(500) == true && !token.IsCancellationRequested)
                    {
                        Dispatcher.BeginInvoke(window.BringToForeground);
                    }
                }
                catch
                {
                    break;
                }
            }
        }, token);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _ipcCts?.Cancel();
            if (_serviceProvider is not null)
            {
                var dm = _serviceProvider.GetService<IDownloadManager>();
                dm?.ShutdownAsync().GetAwaiter().GetResult();

                var thumbs = _serviceProvider.GetService<IThumbnailCache>();
                thumbs?.PruneOldEntries();

                _serviceProvider.GetService<ClipboardMonitorService>()?.Dispose();
                _serviceProvider.GetService<NotificationService>()?.Dispose();
                _serviceProvider.GetService<TrayIconService>()?.Dispose();
                _serviceProvider.GetService<ProcessRunner>()?.Dispose();
                _serviceProvider.Dispose();
            }
        }
        catch
        {
            // Ensure clean exit
        }
        finally
        {
            _bringToFrontEvent?.Dispose();
            _instanceMutex?.Dispose();
            base.OnExit(e);
        }
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton(_ => new AppPaths());
        services.AddSingleton<IDiagnosticsLogger, DiagnosticsLogger>();
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<SqliteConnectionFactory>();
        services.AddSingleton<IHistoryRepository, SqliteHistoryRepository>();
        services.AddSingleton<IDownloadQueueRepository, SqliteDownloadQueueRepository>();
        services.AddSingleton<ProcessRunner>();

        services.AddSingleton(_ =>
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5,
                UseProxy = false,
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.All,
                ConnectCallback = async (context, cancellationToken) =>
                {
                    var host = context.DnsEndPoint.Host;
                    if (!PublicNetworkAddress.IsAllowedHost(host))
                        throw new HttpRequestException("Non-public host blocked.");

                    var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
                    if (addresses.Length == 0 || !addresses.All(PublicNetworkAddress.IsAllowed))
                        throw new HttpRequestException("Non-public DNS destination blocked.");

                    Exception? lastError = null;
                    foreach (var ip in addresses)
                    {
                        var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                        {
                            NoDelay = true
                        };
                        try
                        {
                            await socket.ConnectAsync(ip, context.DnsEndPoint.Port, cancellationToken).ConfigureAwait(false);
                            return new NetworkStream(socket, ownsSocket: true);
                        }
                        catch (Exception ex)
                        {
                            socket.Dispose();
                            lastError = ex;
                        }
                    }

                    throw new HttpRequestException("Public endpoint connection failed.", lastError);
                }
            };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(45) };
        });

        services.AddSingleton<DependencyManager>();
        services.AddSingleton<IDependencyManager>(sp => sp.GetRequiredService<DependencyManager>());
        services.AddSingleton<IHardwareAccelerationDetector, HardwareAccelerationDetector>();
        services.AddSingleton<IThumbnailCache, ThumbnailCache>();

        // Modular Extractor Chain (priority-ordered)
        services.AddSingleton<IMediaExtractor, ThreadsExtractor>();
        services.AddSingleton<IMediaExtractor, KwaiExtractor>();
        services.AddSingleton<IMediaExtractor, YtDlpExtractor>();
        services.AddSingleton<IMediaExtractor, PublicMediaFallbackExtractor>();
        services.AddSingleton<IMediaAnalysisService, MediaAnalysisService>();

        services.AddSingleton<IDownloadManager, DownloadManager>();

        // Native Windows Services
        services.AddSingleton<ThemeManager>();
        services.AddSingleton<WindowsStartupService>();
        services.AddSingleton<ClipboardMonitorService>();
        services.AddSingleton<ShellService>();
        services.AddSingleton<TrayIconService>();
        services.AddSingleton<NotificationService>();

        // MVVM ViewModels & Shell
        services.AddSingleton<HomeViewModel>();
        services.AddSingleton<DownloadsViewModel>();
        services.AddSingleton<HistoryViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();
    }
}
