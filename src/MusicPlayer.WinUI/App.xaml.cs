using System.Collections.Concurrent;
using System.Threading;
using Microsoft.UI.Xaml;
using MusicPlayer.WinUI.Platform;

namespace MusicPlayer.WinUI;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private MainWindow? _window;
    private bool _ownsInstance;

    public App()
    {
        WriteStartupTrace("App constructor entered");
        UnhandledException += (_, args) => LogUnhandledException(args.Exception);
        InitializeComponent();
        WriteStartupTrace("App XAML initialized");
    }

    private static readonly object s_perfLock = new();
    private static StreamWriter? s_perfWriter;
    internal static long LaunchTimestamp { get; private set; }

    internal static void PerfLog(string message)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double elapsedMs = LaunchTimestamp == 0 ? 0 : (now - LaunchTimestamp) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        lock (s_perfLock)
        {
            try
            {
                if (s_perfWriter is null)
                {
                    string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    string path = Path.Combine(desktop, "nova_perf.log");
                    s_perfWriter = new StreamWriter(path, append: false, System.Text.Encoding.UTF8) { AutoFlush = true };
                }
                s_perfWriter.WriteLine($"[+{elapsedMs,8:F2} ms] {message}");
            }
            catch { }
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        LaunchTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        PerfLog("App.OnLaunched start");
        WriteStartupTrace("OnLaunched entered");
        _singleInstanceMutex = new Mutex(initiallyOwned: true, "Local\\MusicPlayer.WinUI.SingleInstance", out _ownsInstance);
        WriteStartupTrace($"Mutex createdNew={_ownsInstance}");
        if (!_ownsInstance)
        {
            NativeMessageBox(0, "NOVA is already running.", "NOVA", 0x40);
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Exit();
            return;
        }

        try
        {
            PerfLog("new MainWindow() start");
            _window = new MainWindow();
            PerfLog("new MainWindow() end");
            _window.Closed += (_, _) =>
            {
                PerfLog("Window.Closed");
                lock (s_perfLock)
                {
                    s_perfWriter?.Dispose();
                    s_perfWriter = null;
                }
                ReleaseSingleInstance();
            };
            PerfLog("_window.Activate() start");
            _window.Activate();
            PerfLog("_window.Activate() end");
            _window.DumpForensicAfterActivate();
        }
        catch (Exception ex)
        {
            ReleaseSingleInstance();
            try
            {
                File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "winui-startup-error.log"), ex.ToString());
            }
            catch { }
            NativeMessageBox(0, ex.ToString(), "NOVA could not start", 0x10);
            Exit();
        }
    }

    private static void LogUnhandledException(Exception exception)
    {
        string details = exception.ToString();
        PerfLog($"UNHANDLED EXCEPTION: {details}");
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            File.AppendAllText(Path.Combine(desktop, "nova_crash.log"), $"{DateTimeOffset.Now:O} [UnhandledException]{Environment.NewLine}{details}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { }
        try
        {
            WinUiAppPaths.EnsureDirectories();
            string path = Path.Combine(WinUiAppPaths.LogsPath, "winui-unhandled-exceptions.log");
            File.AppendAllText(path, $"{DateTimeOffset.Now:O}{Environment.NewLine}{details}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception logException)
        {
            WriteStartupTrace($"Unhandled WinUI exception (local log write failed):{Environment.NewLine}{details}{Environment.NewLine}Logging error:{Environment.NewLine}{logException}");
        }
    }

    private static readonly ConcurrentQueue<string> s_traceQueue = new();
    private static readonly SemaphoreSlim s_traceSignal = new(0);
    private static int s_traceWorkerStarted;

    internal static void WriteStartupTrace(string message)
    {
        s_traceQueue.Enqueue($"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        if (Interlocked.CompareExchange(ref s_traceWorkerStarted, 1, 0) == 0)
        {
            _ = Task.Run(DrainStartupTraceQueueAsync);
        }
        s_traceSignal.Release();
    }

    private static async Task DrainStartupTraceQueueAsync()
    {
        string tracePath = Path.Combine(AppContext.BaseDirectory, "winui-startup-trace.log");
        var batch = new System.Text.StringBuilder();
        while (true)
        {
            try
            {
                await s_traceSignal.WaitAsync().ConfigureAwait(false);
                while (s_traceQueue.TryDequeue(out string? line))
                {
                    batch.Append(line);
                }
                if (batch.Length > 0)
                {
                    await File.AppendAllTextAsync(tracePath, batch.ToString()).ConfigureAwait(false);
                    batch.Clear();
                }
            }
            catch
            {
                batch.Clear();
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int NativeMessageBox(nint hwnd, string text, string caption, uint type);

    private void ReleaseSingleInstance()
    {
        if (_ownsInstance)
        {
            _ownsInstance = false;
            _singleInstanceMutex?.ReleaseMutex();
        }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
    }
}
