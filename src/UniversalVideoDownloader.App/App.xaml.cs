using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using UniversalVideoDownloader.App.Services;
using UniversalVideoDownloader.App.ViewModels;
using UniversalVideoDownloader.Core.Interfaces;
using UniversalVideoDownloader.Core.Services;
using UniversalVideoDownloader.Infrastructure.AI;
using UniversalVideoDownloader.Infrastructure.Automation;
using UniversalVideoDownloader.Infrastructure.Capture;
using UniversalVideoDownloader.Infrastructure.Companion;
using UniversalVideoDownloader.Infrastructure.Dependencies;
using UniversalVideoDownloader.Infrastructure.Downloads;
using UniversalVideoDownloader.Infrastructure.Extractors;
using UniversalVideoDownloader.Infrastructure.Logging;
using UniversalVideoDownloader.Infrastructure.Media;
using UniversalVideoDownloader.Infrastructure.ProcessManagement;
using UniversalVideoDownloader.Infrastructure.Storage;
using UniversalVideoDownloader.Infrastructure.Updates;

namespace UniversalVideoDownloader.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\down2u_SingleInstance_Mutex_v1";
    private const string BringToFrontEventName = @"Local\down2u_BringToFront_Event_v1";
    private const string SingleInstancePipeName = "down2u_SingleInstance_Pipe_v1";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _bringToFrontEvent;
    private CancellationTokenSource? _ipcCts;
    private ServiceProvider? _serviceProvider;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

#if DEBUG
        var isVisualQaMode = e.Args.Any(a => a.Equals("--render-qa", StringComparison.OrdinalIgnoreCase));
#else
        var isVisualQaMode = false;
#endif

        var effectiveMutexName = isVisualQaMode ? SingleInstanceMutexName + "_qa" : SingleInstanceMutexName;
        _instanceMutex = new Mutex(initiallyOwned: true, effectiveMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            // Forward any CLI (--convert, URL, down2u://) launch action to the running instance via user-scoped Named Pipe
            var launchAction = LaunchArgumentsParser.ParseCliArgs(e.Args);
            var signaledRunningInstance = TrySendToRunningInstance(launchAction);

            if (!signaledRunningInstance)
            {
                try
                {
                    using var existingEvent = EventWaitHandle.OpenExisting(BringToFrontEventName);
                    existingEvent.Set();
                    signaledRunningInstance = true;
                }
                catch
                {
                    // Previous instance may already be closing and releasing the mutex
                }
            }

            if (signaledRunningInstance)
            {
                _instanceMutex.Dispose();
                _instanceMutex = null;
                Shutdown(0);
                return;
            }

            var acquiredAfterWait = false;
            try
            {
                acquiredAfterWait = _instanceMutex.WaitOne(TimeSpan.FromSeconds(3));
            }
            catch (AbandonedMutexException)
            {
                acquiredAfterWait = true;
            }

            if (!acquiredAfterWait)
            {
                _instanceMutex.Dispose();
                _instanceMutex = null;
                Shutdown(0);
                return;
            }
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
        AppDomain.CurrentDomain.UnhandledException += (_, exArgs) =>
        {
            if (exArgs.ExceptionObject is Exception ex)
                logger.Error("UnhandledDomain", $"Unhandled AppDomain exception (terminating={exArgs.IsTerminating})", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, exArgs) =>
        {
            logger.Warn("UnobservedTask", $"Unobserved task exception: {exArgs.Exception.GetBaseException().Message}");
            exArgs.SetObserved();
        };

        // Reconcile any interrupted portable update transaction before starting background services (BUG-012)
        AppUpdateService.ReconcilePendingPortableUpdates(AppContext.BaseDirectory);

        // Best-effort cleanup of old installer temp folders from previous updates (P2-19)
        _ = Task.Run(AppUpdateService.CleanupStaleUpdateDirectories);

        var settingsService = _serviceProvider.GetRequiredService<ISettingsService>();
        var settings = settingsService.LoadAsync().GetAwaiter().GetResult();

        LocalizationService.Instance.SetLanguage(settings.Language);
        var themeManager = _serviceProvider.GetRequiredService<ThemeManager>();
        themeManager.ApplyTheme(settings.Theme, settings.AccentColorHex);

        var appPaths = _serviceProvider.GetRequiredService<AppPaths>();
        var startupService = _serviceProvider.GetRequiredService<WindowsStartupService>();
        if (!isVisualQaMode)
        {
            startupService.EnsureUriProtocolRegistered(isPortableMode: appPaths.IsPortableMode);
            if (settings.EnableExplorerContextMenu)
            {
                startupService.SetExplorerContextMenuEnabled(true);
            }
        }

        var companionBridge = _serviceProvider.GetRequiredService<CompanionBridgeServer>();
        if (!isVisualQaMode && settings.EnableBrowserCompanion)
        {
            companionBridge.Start(settings.BrowserCompanionPort);
        }

        var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
        MainWindow = mainWindow;

        StartBringToFrontListener(mainWindow);
        if (!isVisualQaMode)
        {
            StartSingleInstancePipeListener(mainWindow);
        }

        var startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase)) &&
                             !e.Args.Any(a => a.Equals("--show", StringComparison.OrdinalIgnoreCase));
        if (startMinimized && settings.MinimizeToTray)
        {
            mainWindow.StartHiddenInTray = true;
            mainWindow.WindowState = WindowState.Minimized;
            mainWindow.Show();
            mainWindow.Hide();
        }
        else
        {
            mainWindow.StartHiddenInTray = false;
            mainWindow.Show();
        }

        // Handle direct URL argument, down2u:// protocol launch, or Explorer --convert "<path>" launch
        var initialAction = LaunchArgumentsParser.ParseCliArgs(e.Args);
        if (initialAction.Kind == LaunchActionKind.AnalyzeUrl && !string.IsNullOrWhiteSpace(initialAction.Url))
        {
            var vm = _serviceProvider.GetRequiredService<MainViewModel>();
            _ = vm.Home.AnalyzeUrlExternalAsync(initialAction.Url);
        }
        else if (initialAction.Kind == LaunchActionKind.ConvertFiles && initialAction.FilePaths is { Count: > 0 })
        {
            var vm = _serviceProvider.GetRequiredService<MainViewModel>();
            var validFiles = LocalMediaConverterService.ExpandSupportedMediaPaths(initialAction.FilePaths);
            if (validFiles.Count > 0)
            {
                vm.SelectedTabIndex = 3;
                _ = vm.Converter.AddFilesAsync(validFiles);
            }
        }
        else if (initialAction.Kind == LaunchActionKind.CompressFiles && initialAction.FilePaths is { Count: > 0 })
        {
            var vm = _serviceProvider.GetRequiredService<MainViewModel>();
            var validFiles = LocalMediaConverterService.ExpandSupportedMediaPaths(initialAction.FilePaths);
            if (validFiles.Count > 0)
            {
                vm.SelectedTabIndex = 3;
                _ = vm.Converter.OpenForCompressionAsync(validFiles);
            }
        }

#if DEBUG
        var qaIndex = Array.FindIndex(e.Args, a => a.Equals("--render-qa", StringComparison.OrdinalIgnoreCase));
        if (qaIndex >= 0 && qaIndex + 1 < e.Args.Length)
        {
            var vm = _serviceProvider.GetRequiredService<MainViewModel>();
            vm.SuppressStartupUpdateCheck = true;
            var outDir = e.Args[qaIndex + 1];
            _ = RunVisualQaCaptureAsync(mainWindow, vm, themeManager, outDir);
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

            vm.Home.IsQuickToolsDrawerOpen = true;
            vm.Home.IsBatchPanelOpen = true;
            await Task.Delay(200);
            await SnapAsync("qa_1b_home_submenus_dark.png");
            vm.Home.IsQuickToolsDrawerOpen = false;
            vm.Home.IsBatchPanelOpen = false;

            vm.SelectedTabIndex = 1;
            await Task.Delay(250);
            await SnapAsync("qa_2_downloads_dark.png");

            vm.SelectedTabIndex = 2;
            await Task.Delay(250);
            await SnapAsync("qa_2b_history_dark.png");

            vm.SelectedTabIndex = 3;
            await Task.Delay(250);
            await SnapAsync("qa_3_converter_dark.png");

            vm.Converter.IsProfileEditorOpen = true;
            await Task.Delay(200);
            await SnapAsync("qa_3b_converter_profiles_dark.png");
            vm.Converter.IsProfileEditorOpen = false;

            vm.SelectedTabIndex = 4;
            await Task.Delay(250);
            await SnapAsync("qa_4_tools_dark.png");

            vm.Tools.OpenToolById("ai_subtitles");
            await Task.Delay(250);
            await SnapAsync("qa_4b_tools_ai_subtitles_dark.png");
            vm.Tools.BackToCatalogCommand.Execute(null);

            vm.SelectedTabIndex = 5;
            await Task.Delay(350);
            vm.Automations.SelectedSectionIndex = 0;
            await Task.Delay(250);
            await SnapAsync("qa_4c_automations_pipelines_dark.png");
            vm.Automations.IsCreatePipelineOpen = true;
            await Task.Delay(200);
            await SnapAsync("qa_4g_automations_create_dark.png");
            vm.Automations.IsCreatePipelineOpen = false;
            vm.Automations.SelectedSectionIndex = 1;
            await Task.Delay(250);
            await SnapAsync("qa_4d_automations_watch_dark.png");
            vm.Automations.SelectedSectionIndex = 2;
            await Task.Delay(250);
            await SnapAsync("qa_4e_automations_schedules_dark.png");
            vm.Automations.SelectedSectionIndex = 3;
            await Task.Delay(250);
            await SnapAsync("qa_4f_automations_bookmarks_dark.png");
            vm.Automations.SelectedSectionIndex = 0;

            vm.SelectedTabIndex = 6;
            await Task.Delay(450);
            await SnapAsync("qa_5_settings_dark.png");

            vm.Settings.SelectCategoryCommand.Execute("components");
            await Task.Delay(450);
            await SnapAsync("qa_5b_settings_components_dark.png");
            vm.Settings.SelectCategoryCommand.Execute("capture");
            await Task.Delay(450);
            await SnapAsync("qa_5c_settings_capture_dark.png");
            vm.Settings.SelectCategoryCommand.Execute("advanced");
            await Task.Delay(450);
            await SnapAsync("qa_5d_settings_advanced_dark.png");
            vm.Settings.SelectCategoryCommand.Execute("general");

            // Narrow Snap 50/50 resolution (768x640 = 1080p @ 125% half-screen, compact sidebar active)
            window.WindowState = WindowState.Normal;
            window.Width = 768;
            window.Height = 640;
            await Task.Delay(300);

            vm.SelectedTabIndex = 0;
            vm.Home.IsAnalyzing = true;
            await Task.Delay(250);
            await SnapAsync("qa_narrow_home_analyzing.png");
            vm.Home.IsAnalyzing = false;

            vm.SelectedTabIndex = 1;
            await Task.Delay(250);
            await SnapAsync("qa_narrow_downloads.png");

            vm.SelectedTabIndex = 2;
            await Task.Delay(250);
            await SnapAsync("qa_narrow_history.png");

            vm.SelectedTabIndex = 3;
            await Task.Delay(250);
            await SnapAsync("qa_narrow_converter.png");

            vm.SelectedTabIndex = 5;
            vm.Automations.SelectedSectionIndex = 0;
            await Task.Delay(250);
            await SnapAsync("qa_narrow_automations.png");

            vm.SelectedTabIndex = 6;
            vm.Settings.SelectCategoryCommand.Execute("downloads");
            await Task.Delay(250);
            await SnapAsync("qa_narrow_settings_downloads.png");

            // Restore standard width for Light Mode QA
            window.Width = 1160;
            window.Height = 750;
            await Task.Delay(250);

            themeManager.ApplyTheme(Core.Enums.AppThemeMode.Light, "#A7CCF7", window);
            vm.SelectedTabIndex = 0;
            await SnapAsync("qa_5_home_light.png");
            vm.SelectedTabIndex = 3;
            await Task.Delay(250);
            await SnapAsync("qa_6_converter_light.png");
            vm.SelectedTabIndex = 5;
            vm.Automations.SelectedSectionIndex = 0;
            await Task.Delay(250);
            await SnapAsync("qa_7_automations_light.png");
        }
        finally
        {
            window.AllowTrueClose = true;
            window.Close();
        }
    }
#endif

    private static bool TrySendToRunningInstance(LaunchAction action)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", SingleInstancePipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(timeout: 800);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true);
            writer.WriteLine(LaunchArgumentsParser.SerializeIpcPayload(action));
            writer.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void StartSingleInstancePipeListener(MainWindow window)
    {
        var token = _ipcCts!.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        SingleInstancePipeName,
                        PipeDirection.In,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                    await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                    using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                    var payload = await reader.ReadLineAsync(token).ConfigureAwait(false);

                    _ = Dispatcher.BeginInvoke(async () =>
                    {
                        try
                        {
                            window.BringToForeground();
                            if (_serviceProvider is null)
                                return;

                            var parsed = LaunchArgumentsParser.ParseIpcPayload(payload);
                            var vm = _serviceProvider.GetRequiredService<MainViewModel>();
                            if (parsed.Kind == LaunchActionKind.AnalyzeUrl && !string.IsNullOrWhiteSpace(parsed.Url))
                            {
                                vm.SelectedTabIndex = 0;
                                await vm.Home.AnalyzeUrlExternalAsync(parsed.Url);
                            }
                            else if (parsed.Kind == LaunchActionKind.ConvertFiles && parsed.FilePaths is { Count: > 0 })
                            {
                                var valid = LocalMediaConverterService.ExpandSupportedMediaPaths(parsed.FilePaths);
                                if (valid.Count > 0)
                                {
                                    vm.SelectedTabIndex = 3;
                                    await vm.Converter.AddFilesAsync(valid);
                                }
                            }
                            else if (parsed.Kind == LaunchActionKind.CompressFiles && parsed.FilePaths is { Count: > 0 })
                            {
                                var valid = LocalMediaConverterService.ExpandSupportedMediaPaths(parsed.FilePaths);
                                if (valid.Count > 0)
                                {
                                    vm.SelectedTabIndex = 3;
                                    await vm.Converter.OpenForCompressionAsync(valid);
                                }
                            }
                        }
                        catch
                        {
                            // Non-fatal IPC activation error
                        }
                    });
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    if (!token.IsCancellationRequested)
                    {
                        try { await Task.Delay(250, token).ConfigureAwait(false); } catch { break; }
                    }
                }
            }
        }, token);
    }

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
        // Release single-instance IPC & mutex FIRST so an immediately relaunched updated instance never collides
        try { _ipcCts?.Cancel(); } catch { }
        try { _bringToFrontEvent?.Dispose(); _bringToFrontEvent = null; } catch { }
        try { _instanceMutex?.ReleaseMutex(); } catch { }
        try { _instanceMutex?.Dispose(); _instanceMutex = null; } catch { }

        try
        {
            if (_serviceProvider is not null)
            {
                var converter = _serviceProvider.GetService<ConverterViewModel>();
                // Cancel conversion without deadlocking UI thread awaiting a UI-bound continuation (P1-14)
                converter?.CancelForShutdown();

                _serviceProvider.GetService<ToolsViewModel>()?.CancelForShutdown();
                _serviceProvider.GetService<SettingsViewModel>()?.CancelComponentInstallCommand.Execute(null);
                _serviceProvider.GetService<MediaViewerViewModel>()?.CloseCommand.Execute(null);
                _serviceProvider.GetService<HomeViewModel>()?.StopAudioPreview();

                var dm = _serviceProvider.GetService<IDownloadManager>();
                if (dm is not null)
                {
                    Task.Run(() => dm.ShutdownAsync()).Wait(TimeSpan.FromSeconds(3));
                }

                var thumbs = _serviceProvider.GetService<IThumbnailCache>();
                thumbs?.PruneOldEntries();

                _serviceProvider.GetService<IWatchFolderService>()?.Dispose();
                _serviceProvider.GetService<IDownloadSchedulerService>()?.Dispose();
                _serviceProvider.GetService<IAutomationEngine>()?.Dispose();
                _serviceProvider.GetService<CompanionBridgeServer>()?.Dispose();
                _serviceProvider.GetService<CaptureCoordinatorService>()?.Dispose();
                _serviceProvider.GetService<ClipboardMonitorService>()?.Dispose();
                _serviceProvider.GetService<NotificationService>()?.Dispose();
                _serviceProvider.GetService<TrayIconService>()?.Dispose();
                _serviceProvider.GetService<AiExecutionGate>()?.Dispose();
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
            base.OnExit(e);
        }
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton(_ => new AppPaths());
        services.AddSingleton<IDiagnosticsLogger, DiagnosticsLogger>();
        services.AddSingleton<SqliteConnectionFactory>();
        services.AddSingleton<IHistoryRepository, SqliteHistoryRepository>();
        services.AddSingleton<IDownloadQueueRepository, SqliteDownloadQueueRepository>();
        services.AddSingleton<IRssSubscriptionRepository, SqliteRssRepository>();
        services.AddSingleton<IMediaProfileRepository, SqliteMediaProfileRepository>();
        services.AddSingleton<ICapturePresetRepository, SqliteCapturePresetRepository>();
        services.AddSingleton<IOptionalComponentRepository, SqliteOptionalComponentRepository>();
        services.AddSingleton<IAutomationRepository, SqliteAutomationRepository>();
        services.AddSingleton<IWatchFolderRepository, SqliteWatchFolderRepository>();
        services.AddSingleton<IBookmarksRepository, SqliteBookmarksRepository>();
        services.AddSingleton<IScheduledDownloadsRepository, SqliteScheduledDownloadsRepository>();
        services.AddSingleton<IProfileService, ProfileService>();
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<IBackupService, BackupService>();
        services.AddSingleton<AiExecutionGate>();
        services.AddSingleton(sp => new ProcessRunner(sp.GetRequiredService<IDiagnosticsLogger>()));

        services.AddSingleton(_ =>
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5,
                UseProxy = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(15),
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
            // Use InfiniteTimeSpan so large transfers (FFmpeg ~170 MB, App Update, direct videos)
            // are governed by per-request / per-chunk inactivity timeouts instead of a 45s total cap (P1-01).
            return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        });

        services.AddSingleton<DependencyManager>();
        services.AddSingleton<IDependencyManager>(sp => sp.GetRequiredService<DependencyManager>());
        services.AddSingleton<IHardwareAccelerationDetector, HardwareAccelerationDetector>();
        services.AddSingleton<IThumbnailCache, ThumbnailCache>();

        // Modular Extractor Chain (priority-ordered)
        services.AddSingleton<IMediaExtractor, ThreadsExtractor>();
        services.AddSingleton<IMediaExtractor, KwaiExtractor>();
        services.AddSingleton<IMediaExtractor, DirectImageExtractor>();
        services.AddSingleton<RssPodcastExtractor>();
        services.AddSingleton<IMediaExtractor>(sp => sp.GetRequiredService<RssPodcastExtractor>());
        services.AddSingleton<IMediaExtractor, YtDlpExtractor>();
        services.AddSingleton<IMediaExtractor, GalleryDlExtractor>();
        services.AddSingleton<IMediaExtractor, PublicMediaFallbackExtractor>();
        services.AddSingleton<IMediaAnalysisService, MediaAnalysisService>();

        services.AddSingleton<IRssSubscriptionService, RssSubscriptionService>();
        services.AddSingleton<IAudioMetadataService, AudioMetadataService>();
        services.AddSingleton<IVideoMetadataService, VideoMetadataService>();
        services.AddSingleton<IBatchRenameService, BatchRenameService>();
        services.AddSingleton<IRecycleBinService, WindowsRecycleBinService>();
        services.AddSingleton<IDuplicateFinderService, DuplicateFinderService>();
        services.AddSingleton<IAudioWaveformService, AudioWaveformService>();
        services.AddSingleton<ILocalImageProcessingService, LocalImageProcessingService>();
        services.AddSingleton<IDownloadManager, DownloadManager>();
        services.AddSingleton<ILocalMediaConverterService, LocalMediaConverterService>();
        services.AddSingleton<IOptionalComponentManager, OptionalComponentManager>();
        services.AddSingleton<ILocalTranscriptionService, LocalTranscriptionService>();
        services.AddSingleton<ILocalBackgroundRemovalService, LocalBackgroundRemovalService>();
        services.AddSingleton<ILocalOcrService, LocalOcrService>();
        services.AddSingleton<ILocalImageUpscaleService, LocalImageUpscaleService>();
        services.AddSingleton<ILocalAudioEnhanceService, LocalAudioEnhanceService>();
        services.AddSingleton<IScreenCaptureService, WindowsGraphicsCaptureService>();
        services.AddSingleton<IGlobalHotkeyService, GlobalHotkeyService>();
        services.AddSingleton<IBeautifulScreenshotService, BeautifulScreenshotService>();
        services.AddSingleton<IAnnotationRenderer, AnnotationRenderer>();
        services.AddSingleton<ICaptureOcrService, CaptureOcrService>();
        services.AddSingleton<IScrollingCaptureService, ScrollingCaptureService>();
        services.AddSingleton<WasapiAudioCaptureService>();
        services.AddSingleton<IWasapiAudioCaptureService>(sp => sp.GetRequiredService<WasapiAudioCaptureService>());
        services.AddSingleton<IScreenRecorderService, ScreenRecorderService>();
        services.AddSingleton<IAppUpdateService, AppUpdateService>();
        services.AddSingleton<IAutomationEngine>(sp => new AutomationEngine(
            sp.GetRequiredService<IAutomationRepository>(),
            sp.GetRequiredService<ISettingsService>(),
            sp.GetRequiredService<IDownloadManager>(),
            sp.GetRequiredService<ILocalMediaConverterService>(),
            sp.GetRequiredService<ILocalImageProcessingService>(),
            sp.GetRequiredService<IAudioMetadataService>(),
            sp.GetRequiredService<IDiagnosticsLogger>(),
            sp.GetRequiredService<AppPaths>(),
            sp.GetRequiredService<IOptionalComponentManager>(),
            sp.GetRequiredService<ILocalTranscriptionService>(),
            sp.GetRequiredService<ILocalBackgroundRemovalService>(),
            sp.GetRequiredService<ILocalOcrService>(),
            sp.GetRequiredService<ILocalImageUpscaleService>(),
            sp.GetRequiredService<ILocalAudioEnhanceService>(),
            onGeneratedOutput: path => sp.GetRequiredService<IWatchFolderService>().RegisterGeneratedOutputPath(path)));
        services.AddSingleton<IWatchFolderService, WatchFolderService>();
        services.AddSingleton<IDownloadSchedulerService, DownloadSchedulerService>();
        services.AddSingleton<CompanionBridgeServer>();

        // Native Windows Services
        services.AddSingleton<ThemeManager>();
        services.AddSingleton<WindowsStartupService>();
        services.AddSingleton<ClipboardMonitorService>();
        services.AddSingleton<ShellService>();
        services.AddSingleton<TrayIconService>();
        services.AddSingleton<NotificationService>();
        services.AddSingleton<CaptureCoordinatorService>();

        // MVVM ViewModels & Shell
        services.AddSingleton<HomeViewModel>();
        services.AddSingleton<DownloadsViewModel>();
        services.AddSingleton<HistoryViewModel>();
        services.AddSingleton<ConverterViewModel>();
        services.AddSingleton<MetadataEditorViewModel>();
        services.AddSingleton<BatchRenameViewModel>();
        services.AddSingleton<DuplicateFinderViewModel>();
        services.AddSingleton<AiTranscriptionViewModel>();
        services.AddSingleton<AiBackgroundRemovalViewModel>();
        services.AddSingleton<AiOcrViewModel>();
        services.AddSingleton<AiUpscaleViewModel>();
        services.AddSingleton<AiAudioEnhanceViewModel>();
        services.AddSingleton<BeautifulScreenshotViewModel>();
        services.AddSingleton<ToolsViewModel>();
        services.AddSingleton<BookmarksViewModel>();
        services.AddSingleton<AutomationsViewModel>();
        services.AddSingleton<MediaViewerViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<MainWindow>();
    }
}
