using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MusicPlayer.Database;
using MusicPlayer.Services;
using MusicPlayer.Audio;
using MusicPlayer.Library;
using MusicPlayer.Lyrics;
using MusicPlayer.Models;
using MusicPlayer.ViewModels;
using MusicPlayer.Views;
using MusicPlayer.Utilities;

namespace MusicPlayer;

public partial class App : Application
{
    private static string StartupErrorLogPath => System.IO.Path.Combine(AppContext.BaseDirectory, "startup_error.log");

    public static IServiceProvider? ServiceProvider { get; private set; }
    private MusicPlayerServiceHost? _serviceHost;
    private MainViewModel? _mainViewModel;
    private bool _startupInProgress = true;
    private Mutex? _singleInstanceMutex;
    private readonly CancellationTokenSource _wallpaperPreloadCts = new();
    private Task? _wallpaperPreloadTask;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);
    private const uint ES_CONTINUOUS = 0x80000000;
    private const uint ES_SYSTEM_REQUIRED = 0x00000001;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct DEVMODE
    {
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public System.Windows.Rect rcMonitor;
        public System.Windows.Rect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumDisplaySettings(string? lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);
    private const int DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public uint cb;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    private static void ForceIntegratedGpu()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath)) return;

            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                @"Software\Microsoft\DirectX\UserGpuPreferences");
            // GpuPreference=1 forces the app onto the Integrated GPU (Intel HD Graphics).
            // On dual-GPU laptops (Intel + NVIDIA Optimus), forcing WPF onto the discrete
            // secondary GPU (GpuPreference=2) causes severe performance degradation because
            // Direct3D 9 has to copy every frame across PCIe from NVIDIA VRAM to the Intel
            // frame buffer for DWM composition, bottlenecking the entire app at 2-14 FPS.
            key?.SetValue(exePath, "GpuPreference=1",
                Microsoft.Win32.RegistryValueKind.String);
        }
        catch { }
    }

    public App()
    {
        // Cap WPF timeline animations to 60 FPS to prevent GPU/CPU drain on high-refresh monitors (144Hz/240Hz)
        try
        {
            System.Windows.Media.Animation.Timeline.DesiredFrameRateProperty.OverrideMetadata(
                typeof(System.Windows.Media.Animation.Timeline),
                new FrameworkPropertyMetadata(60));
        }
        catch { }

        // Keep WPF's dirty-rectangle partial presentation enabled by default.
        // With Windows-owned caption buttons there is no DComp titlebar surface
        // to desync, so full-window repaints are pure overhead during resize.
        // The opt-out switch remains available for GPU-driver workarounds.
        bool disableDirtyRectangles =
            string.Equals(
                Environment.GetEnvironmentVariable("MUSICPLAYER_DISABLE_DIRTY_RECTANGLES"),
                "1",
                StringComparison.OrdinalIgnoreCase);
        AppContext.SetSwitch(
            "Switch.System.Windows.Media.MediaContext.DisableDirtyRectangles",
            disableDirtyRectangles);

        ForceIntegratedGpu();
        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.Default;
        // Raise scheduling priority so the UI thread gets CPU time ahead of background
        // services — reduces the OS-scheduler jitter that causes dropped frames on
        // integrated graphics hardware (Intel HD) where the render budget is tight.
        try
        {
            System.Diagnostics.Process.GetCurrentProcess().PriorityClass =
                System.Diagnostics.ProcessPriorityClass.AboveNormal;
        }
        catch { }

        // Recover from sleep/resume: WPF's GPU rendering context becomes invalid
        // after the system sleeps. Toggle render mode on resume to force WPF
        // to reinitialize its renderer. Also handle app launch after sleep.
        Microsoft.Win32.SystemEvents.PowerModeChanged += (_, e) =>
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Resume)
            {
                try
                {
                    RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () =>
                    {
                        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.Default;
                        if (MainWindow is { IsLoaded: true })
                        {
                            MainWindow.InvalidateArrange();
                            MainWindow.InvalidateVisual();
                            MainWindow.Background = new System.Windows.Media.SolidColorBrush(
                                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FF15181F"));
                        }
                    });
                }
                catch { }
            }
        };

        // Log (never silently swallow) exceptions so the real root cause is visible.
        // A swallowed exception on the audio thread produces a silent freeze with no
        // diagnostic — always record type + stack, and do NOT auto-handle by default.
        DispatcherUnhandledException += (_, args) =>
        {
            LogStartupException("DispatcherUnhandledException", args.Exception);
            LogHelper.LogError("DispatcherUnhandledException", args.Exception);
            if (_startupInProgress)
                MessageBox.Show(args.Exception.ToString(), "Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogHelper.LogError("UnobservedTaskException",
                args.Exception ?? new Exception("Unobserved task exception"));
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                LogStartupException("AppDomainUnhandledException", ex);
                LogHelper.LogError("AppDomainUnhandledException", ex);
            }
        };
    }

    private static void LogStartupException(string source, Exception exception)
    {
        string entry = $"[{DateTimeOffset.Now:O}] {source}{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}";
        try
        {
            File.AppendAllText(StartupErrorLogPath, entry);
        }
        catch (Exception fileException)
        {
            System.Diagnostics.Trace.WriteLine(entry);
            System.Diagnostics.Trace.WriteLine($"Could not write {StartupErrorLogPath}: {fileException}");
            try
            {
                LogHelper.LogError($"Could not write startup error log: {source}",
                    new AggregateException(exception, fileException));
            }
            catch (Exception fallbackException)
            {
                System.Diagnostics.Trace.WriteLine(fallbackException);
            }
        }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        _singleInstanceMutex = new Mutex(true, "MusicPlayer_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("Music Player is already running.", "Music Player", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        ShutdownMode = ShutdownMode.OnMainWindowClose;
        SessionEnding += (_, _) => { Shutdown(); };

        MainWindow mainWindow;
        try
        {
            AppPaths.EnsureDirectories();
            var persisted = ReadPersistedWindowBounds();
            mainWindow = new MainWindow();
            mainWindow.ApplyPersistedWindowState(persisted.W, persisted.H, persisted.X, persisted.Y, persisted.Maximized);
            Application.Current.MainWindow = mainWindow;
        }
        catch (Exception ex)
        {
            LogStartupException("MainWindow initialization failed", ex);
            _startupInProgress = false;
            MessageBox.Show(ex.ToString(), "Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }

        try
        {
            var tierValue = System.Windows.Media.RenderCapability.Tier >> 16;
            var refreshHz = 0.0;
            try
            {
                var devmode = new DEVMODE();
                devmode.dmSize = (ushort)System.Runtime.InteropServices.Marshal.SizeOf(typeof(DEVMODE));
                if (EnumDisplaySettings(null, -1, ref devmode))
                    refreshHz = devmode.dmDisplayFrequency;
            }
            catch (Exception ex)
            {
                LogStartupException("Monitor refresh-rate diagnostics failed", ex);
            }

            // Inform the scroll engine of the real refresh rate so the
            // DispatcherTimer interval matches the monitor's vsync period.
            if (refreshHz > 0)
                MusicPlayer.Views.SmoothScrollHelper.SetRefreshRate(refreshHz);

            var adapterName = "unknown";
            try
            {
                var dd = new DISPLAY_DEVICE();
                dd.cb = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(DISPLAY_DEVICE));
                for (uint i = 0; i < 4; i++)
                {
                    if (EnumDisplayDevices(null, i, ref dd, 0)
                        && (dd.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) != 0)
                    {
                        adapterName = $"{dd.DeviceString} | {dd.DeviceID}";
                        break;
                    }
                    dd.cb = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(DISPLAY_DEVICE));
                }
            }
            catch (Exception ex)
            {
                LogStartupException("Display adapter diagnostics failed", ex);
            }

            var hwndRenderMode = "unknown";
            if (Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST") == "1")
            {
                // Idle + synthetic-motion FPS are measured only once the window has
                // presented its first frame (WPF renders on demand; starting the
                // probe at t=0 yields zero because nothing was dirty yet). We
                // schedule the measurement ~10s after startup, on the UI thread,
                // which also lets the music library finish initializing first.
                var idleFps5s = 0.0;
                var animFps3s = 0.0;
                var flInited = false;
                var measureTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = System.TimeSpan.FromSeconds(10)
                };
                measureTimer.Tick += (_, _) =>
                {
                    measureTimer.Stop();
                    try
                    {
                        var hwndSource = System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(mainWindow).Handle);
                        if (hwndSource?.CompositionTarget is System.Windows.Interop.HwndTarget targetComposition)
                            hwndRenderMode = targetComposition.RenderMode.ToString();
                    }
                    catch { }

                    // 1) Idle: nothing dirty → frames should be ~zero (on-demand rendering).
                    var idleFrameCount = 0;
                    var idleTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                    EventHandler? idleSub = null;
                    idleSub = (_, _) =>
                    {
                        idleFrameCount++;
                        var elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - idleTicks) / (double)System.Diagnostics.Stopwatch.Frequency * 1000.0;
                        if (elapsedMs >= 5000.0)
                        {
                            System.Windows.Media.CompositionTarget.Rendering -= idleSub;
                            idleFps5s = idleFrameCount / (elapsedMs / 1000.0);
                            StartMotionProbe();
                        }
                    };
                    System.Windows.Media.CompositionTarget.Rendering += idleSub;

                    void StartMotionProbe()
                    {
                        try
                        {
                            // 2) Synthetic motion: animate the blurred background's opacity
                            // by an invisible 1% for 3s — keeps composition dirty each vsync
                            // so we count real delivered frames (frame-pacing headroom).
                            var animFrameCount = 0;
                            var animTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                            EventHandler? animSub = null;
                            animSub = (_, _) =>
                            {
                                animFrameCount++;
                                var elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - animTicks) / (double)System.Diagnostics.Stopwatch.Frequency * 1000.0;
                                if (elapsedMs >= 3000.0)
                                {
                                    System.Windows.Media.CompositionTarget.Rendering -= animSub;
                                    animFps3s = animFrameCount / (elapsedMs / 1000.0);
                                    WriteDiag();
                                }
                            };
                            if (mainWindow.FindName("BackgroundImage") is System.Windows.Controls.Image bgImg)
                            {
                                System.Windows.Media.CompositionTarget.Rendering += animSub;
                                bgImg.Opacity = 1.0;
                                var probeAnim = new System.Windows.Media.Animation.DoubleAnimation(1.0, 0.99,
                                    System.TimeSpan.FromMilliseconds(3000))
                                {
                                    FillBehavior = System.Windows.Media.Animation.FillBehavior.HoldEnd
                                };
                                probeAnim.Completed += (_, _) => bgImg.Opacity = 1.0;
                                bgImg.BeginAnimation(System.Windows.Controls.Image.OpacityProperty, probeAnim);
                                mainWindow.InvalidateVisual(); // kick-start the first frame
                            }
                            else
                            {
                                WriteDiag();
                            }
                        }
                        catch { WriteDiag(); }
                    }

                    void WriteDiag()
                    {
                        if (flInited) return;
                        flInited = true;
                        LogHelper.LogInfo($"RenderCapability.Tier = {tierValue} (2 = GPU hardware, <2 = software), MonitorHz = {(int)refreshHz}, HwndTarget.RenderMode = {hwndRenderMode}, IdleFps5s = {idleFps5s:0.0}, AnimationFps3s = {animFps3s:0.0}, RenderMode = {RenderOptions.ProcessRenderMode}, Adapter = {adapterName}");
                    }
                };
                measureTimer.Start();
            }
            else
            {
                LogHelper.LogInfo($"RenderCapability.Tier = {tierValue} (2 = GPU hardware, <2 = software), MonitorHz = {(int)refreshHz}, RenderMode = {RenderOptions.ProcessRenderMode}, Adapter = {adapterName}");
            }
        }
        catch (Exception ex)
        {
            LogStartupException("Startup rendering diagnostics failed", ex);
        }

        try
        {
            // Step 1: Build DI container on background thread
            var services = new ServiceCollection();
            await Task.Run(() =>
            {
                ConfigureServices(services);
                ServiceProvider = services.BuildServiceProvider();
            });

            // Step 2: Start service host (SQLite init)
            await Task.Run(() =>
            {
                var provider = ServiceProvider!;

                _serviceHost = provider.GetRequiredService<MusicPlayerServiceHost>();
                _serviceHost.Start();

                // Pre-create all singleton services on background thread to avoid UI thread blocking
                provider.GetRequiredService<PlaybackService>();
                provider.GetRequiredService<MusicScanner>();
                provider.GetRequiredService<MusicPlayer.ImageLoading.ImageLoadingCoordinator>();
                // Clean up any leftover temp files from a previous crash/abrupt shutdown.
                try
                {
                    MusicPlayer.ImageLoading.ImageLoadingCoordinator.Instance?.DiskCache
                        .CleanOldTempFiles(TimeSpan.FromHours(1));
                }
                catch { }
                provider.GetRequiredService<AlbumArtLoader>();
                provider.GetRequiredService<WindowsIntegrationService>();
                provider.GetRequiredService<SystemTrayService>();
                provider.GetRequiredService<SettingsService>();

                // Pre-warm album-art image decoding (PNG/thumbnail pipeline) on a
                // background thread so the first row that needs an album cover does not
                // pay the one-time image-decoder init on the UI thread at first play.
                try { provider.GetRequiredService<AlbumArtLoader>().GetDefaultAlbumArt(); } catch { }
            });

            AlbumArtLoader.Instance = ServiceProvider!.GetRequiredService<AlbumArtLoader>();

            // Step 3: Create ViewModel and set DataContext
            var vm = ServiceProvider!.GetRequiredService<MainViewModel>();
            _mainViewModel = vm;
            mainWindow.DataContext = vm;

            // Apply the bound visual state before showing the window so overlays
            // whose default VM values are false never flash open during startup.
            mainWindow.LoadContent();
            mainWindow.ShowInTaskbar = true;
            mainWindow.Show();
            mainWindow.Activate();

            // Optional one-time prewarms (audio analyzer ctor/Timer thread,
            // wallpaper JPEG decode, TagLib native boot + first full-art
            // decode) run fire-and-forget AFTER the window is shown, so they
            // never delay the first frame. They still complete during the
            // InitializeAsync loading period, ahead of first user interaction.
            _ = Task.Run(() =>
            {
                try { _ = AudioAnalyzer.Instance; } catch { }

                try
                {
                    var db = ServiceProvider!.GetRequiredService<DatabaseService>();
                    string saved = db.GetSetting("app_wallpaper", "");
                    var entry = MusicPlayer.Models.WallpaperCatalog.Resolve(saved);
                    string? uri = entry != null ? entry.ResourceUri
                        : (System.IO.File.Exists(saved) ? saved
                        : MusicPlayer.Models.WallpaperCatalog.FindById(MusicPlayer.Models.WallpaperCatalog.DefaultId)?.ResourceUri);
                    if (!string.IsNullOrEmpty(uri))
                        _wallpaperPreloadTask = MusicPlayer.Utilities.WallpaperDecodeCache.PreloadAsync(
                            new[] { uri! },
                            MusicPlayer.Utilities.WallpaperDecodeCache.GetDisplayDecodeWidth(),
                            _wallpaperPreloadCts.Token);
                }
                catch (Exception ex)
                {
                    LogHelper.LogError("App startup: wallpaper preload failed", ex);
                }

                try
                {
                    var db = ServiceProvider!.GetRequiredService<DatabaseService>();
                    var dbTracks = db.GetAllTracks();
                    if (dbTracks != null)
                    {
                        foreach (var t in dbTracks)
                        {
                            if (t == null || string.IsNullOrEmpty(t.FilePath) || !File.Exists(t.FilePath))
                                continue;
                            ServiceProvider!.GetRequiredService<AlbumArtLoader>().LoadFullAlbumArt(t);
                            break;
                        }
                    }
                }
                catch { }
            });

            // Step 5: Load all core data on background thread (loading overlay stays visible)
            await vm.InitializeAsync(status =>
            {
                mainWindow.Dispatcher.BeginInvoke(() =>
                {
                    try { mainWindow.LoadingStatusText.Text = status; } catch { }
                });
            });

            // Step 6: Initialize tray/integration services
            var hwnd = new System.Windows.Interop.WindowInteropHelper(mainWindow).Handle;
            mainWindow.InitializeServices(hwnd);

            _startupInProgress = false;
        }
        catch (Exception ex)
        {
            LogStartupException("Startup failed", ex);
            _startupInProgress = false;
            MessageBox.Show(ex.ToString(), "Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }

        base.OnStartup(e);
    }

    private static (double W, double H, double X, double Y, bool Maximized) ReadPersistedWindowBounds()
    {
        double w = 1280, h = 720, x = double.NaN, y = double.NaN;
        bool maximized = false;
        try
        {
            SQLitePCL.Batteries_V2.Init();
            var db = new DatabaseService(AppPaths.DatabasePath,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<DatabaseService>.Instance);
            try
            {
                var s = db.GetSetting("WindowWidth", string.Empty);
                if (double.TryParse(s, out var wv) && wv > 0) w = wv;
                s = db.GetSetting("WindowHeight", string.Empty);
                if (double.TryParse(s, out var hv) && hv > 0) h = hv;
                s = db.GetSetting("WindowX", string.Empty);
                if (double.TryParse(s, out var xv)) x = xv;
                s = db.GetSetting("WindowY", string.Empty);
                if (double.TryParse(s, out var yv)) y = yv;
                maximized = db.GetSettingBool("WindowMaximized", false);
            }
            finally { db.Dispose(); }
        }
        catch { }
        return (w, h, x, y, maximized);
    }

    public static void PreventSleep()
    {
        SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED);
    }

    public static void AllowSleep()
    {
        SetThreadExecutionState(ES_CONTINUOUS);
    }

    private void ConfigureServices(IServiceCollection services)
    {
        services.AddLogging(builder =>
        {
            builder.AddConsole();
            builder.SetMinimumLevel(LogLevel.Information);
        });

        services.AddSingleton<DatabaseService>(sp =>
            new DatabaseService(AppPaths.DatabasePath, sp.GetRequiredService<ILogger<DatabaseService>>()));

        services.AddSingleton<MusicPlayer.ImageLoading.ImageLoadingCoordinator>(sp =>
            new MusicPlayer.ImageLoading.ImageLoadingCoordinator(sp.GetRequiredService<DatabaseService>(), sp.GetService<ILogger<MusicPlayer.ImageLoading.ImageLoadingCoordinator>>()));
        
        services.AddSingleton<AudioEngine>();
        services.AddSingleton<MusicScanner>(sp =>
            new MusicScanner(sp.GetRequiredService<DatabaseService>(), sp.GetRequiredService<ILogger<MusicScanner>>()));
        
        services.AddSingleton<AlbumArtLoader>(sp =>
            new AlbumArtLoader(sp.GetRequiredService<ILogger<AlbumArtLoader>>()));
        
        services.AddSingleton<SettingsService>();
        services.AddSingleton<PlaybackService>();
        services.AddSingleton<MusicPlayerServiceHost>();
        services.AddSingleton<WindowsIntegrationService>();
        services.AddSingleton<SystemTrayService>();
        services.AddSingleton<ArtistImageService>();
        services.AddSingleton<LyricsFileService>();
        services.AddSingleton<MainViewModel>();
        
        services.AddSingleton<MainWindow>();
    }
    protected override void OnExit(ExitEventArgs e)
    {
        AllowSleep();
        StopWallpaperPreload();
        // ServiceProvider is the sole owner of singleton services (including
        // AudioEngine and DatabaseService). ServiceHost only coordinates; it must
        // not dispose services owned by the container.
        MusicPlayer.ViewModels.ApplicationShutdownResult? shutdownResult = null;
        try
        {
            var shutdownTask = _mainViewModel?.ShutdownAsync();
            if (shutdownTask != null)
            {
                if (!shutdownTask.Wait(TimeSpan.FromSeconds(30)))
                {
                    LogHelper.LogError("App.OnExit: shutdown did not finish within the fallback deadline", new TimeoutException());
                }
                else
                {
                    shutdownResult = shutdownTask.Result;
                }
            }
        }
        catch (Exception ex)
        {
            LogHelper.LogError("App.OnExit: shutdown failed", ex);
        }
        try { _serviceHost?.Stop(); } catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        // ServiceProvider is the sole owner of singleton services. Dispose it only
        // when shutdown proved that no active operation still depends on it.
        if (shutdownResult?.CanDisposeServiceProvider == true)
        {
            try { (ServiceProvider as IDisposable)?.Dispose(); } catch { }
        }
        else
        {
            LogHelper.LogError(
                "App.OnExit: ServiceProvider retained because shutdown was not proven safe.",
                new InvalidOperationException(shutdownResult == null
                    ? "shutdown result unavailable"
                    : $"Outcome={shutdownResult.Outcome}; Pending={string.Join(",", shutdownResult.PendingOperations)}; Retained={string.Join(",", shutdownResult.RetainedResources)}"));
        }
        base.OnExit(e);
    }

    private void StopWallpaperPreload()
    {
        try
        {
            _wallpaperPreloadCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        Task? preload = _wallpaperPreloadTask;
        if (preload == null)
        {
            _wallpaperPreloadCts.Dispose();
            return;
        }

        try
        {
            if (preload.Wait(TimeSpan.FromSeconds(3)))
            {
                preload.GetAwaiter().GetResult();
                _wallpaperPreloadCts.Dispose();
                return;
            }
        }
        catch (Exception ex)
        {
            LogHelper.LogError("App.OnExit: wallpaper preload failed", ex);
            _wallpaperPreloadCts.Dispose();
            return;
        }

        LogHelper.LogError(
            "App.OnExit: wallpaper preload did not stop before the shutdown deadline",
            new TimeoutException());
        _ = preload.ContinueWith(
            _ => _wallpaperPreloadCts.Dispose(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}

internal class MusicPlayerServiceHost
{
    private readonly DatabaseService _db;
    private readonly AudioEngine _engine;

    public MusicPlayerServiceHost(DatabaseService db, AudioEngine engine)
    {
        _db = db;
        _engine = engine;
    }

    public void Start()
    {
        SQLitePCL.Batteries_V2.Init();
    }

    public void Stop()
    {
        // No-op: ServiceProvider owns and disposes AudioEngine/DatabaseService.
        // Manual disposal here would cause double disposal.
    }
}
