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

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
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
            // DatabaseService (and therefore the library routes) uses the
            // SQLitePCLRaw native provider from MusicPlayer.Core. Initialize
            // the bundled provider before MainWindow constructs that service.
            SQLitePCL.Batteries_V2.Init();
            WriteStartupTrace("SQLitePCLRaw provider initialized");
            WriteStartupTrace("Constructing MainWindow");
            _window = new MainWindow();
            WriteStartupTrace("MainWindow constructed");
            _window.Closed += (_, _) => ReleaseSingleInstance();
            _window.Activate();
            WriteStartupTrace("Window activated");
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

    internal static void WriteStartupTrace(string message)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "winui-startup-trace.log"), $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch { }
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
