using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MusicPlayer.Abstractions;
using Windows.Graphics;
using WinRT.Interop;

namespace MusicPlayer.WinUI.Platform;

/// <summary>Owns Win32 window policy while leaving WinUI's own message handling in the chain.</summary>
public sealed class WindowPlatformService : IDisposable
{
    public const uint WmNcLButtonDown = 0x00A1;
    public const int HtCaption = 2;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmSetCursor = 0x0020;
    private const uint WmSysCommand = 0x0112;
    private const uint WmNcPointerDown = 0x0242;
    private const uint WmPointerDown = 0x0246;
    private const int ScMove = 0xF010;
    private const int PointerFlagFirstButton = 0x0010;
    private const uint WmGetMinMaxInfo = 0x0024;
    private const uint WmWindowPosChanging = 0x0046;
    private const uint WmSizing = 0x0214;
    private const uint SwpShowWindow = 0x0040;
    private const uint WmEnterSizeMove = 0x0231;
    private const uint WmExitSizeMove = 0x0232;
    private const uint WmDpiChanged = 0x02E0;
    private const uint WmNcDestroy = 0x0082;
    private const int GclpHbrBackground = -10;
    private const uint SubclassId = 0x4D505731;
    private const uint ChildSubclassId = 0x4D505732;
    private const int MinimumWidthDip = 1116;
    private const int MinimumHeightDip = 650;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProc(nint hwnd, uint message, nint wParam, nint lParam, nuint subclassId, nuint referenceData);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Point Reserved;
        public Point MaxSize;
        public Point MaxPosition;
        public Point MinTrackSize;
        public Point MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public nint Hwnd;
        public nint HwndInsertAfter;
        public int X;
        public int Y;
        public int Cx;
        public int Cy;
        public uint Flags;
    }

    private readonly FrameworkElement _layoutRoot;
    private readonly SubclassProc _callback;
    private readonly SubclassProc _childCallback;
    private readonly HashSet<nint> _subclassedChildren = new();
    private readonly string _boundsFile;
    private bool _disposed;
    private AppWindow? _appWindow;
    private static nint s_splashBackgroundBrush;
    private PointInt32 _normalPosition;
    private SizeInt32 _normalSize;
    private bool _hasNormalBounds;
    private bool _wasMinimized;
    private bool _suppressInitialShow;

    public nint WindowHandle { get; }
    public uint CurrentDpi
    {
        get
        {
            uint dpi = GetDpiForWindow(WindowHandle);
            return dpi == 0 ? 96u : dpi;
        }
    }
    public RectInt32 Bounds => _appWindow?.Position is { } position && _appWindow.Size is { } size
        ? new RectInt32(position.X, position.Y, size.Width, size.Height)
        : default;
    public event Action<uint, nint, nint>? MessageReceived;
    public event Action<int, int>? ClientPointerPressed;
    public event Action? InteractiveResizeStarted;
    public event Action? InteractiveResizeCompleted;
    public event Action? WindowRestored;
    public bool IsInteractiveResize { get; private set; }

    public WindowPlatformService(Window window, FrameworkElement layoutRoot)
    {
        _layoutRoot = layoutRoot;
        WindowHandle = WindowNative.GetWindowHandle(window);
        _callback = WindowSubclassProc;
        _childCallback = ChildWindowSubclassProc;
        _boundsFile = Path.Combine(WinUiAppPaths.AppDataPath, "window-bounds.json");
    }

    public void Initialize()
    {
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(WindowHandle);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        if (_appWindow.Presenter is not OverlappedPresenter presenter)
        {
            presenter = OverlappedPresenter.Create();
            _appWindow.SetPresenter(presenter);
        }
        presenter.IsResizable = true;
        presenter.IsMaximizable = true;
        presenter.IsMinimizable = true;
        presenter.SetBorderAndTitleBar(true, true);

        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            var titleBar = _appWindow.TitleBar;
            titleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
            titleBar.ButtonForegroundColor = Microsoft.UI.Colors.White;
            titleBar.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(160, 255, 255, 255);
            titleBar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(35, 255, 255, 255);
            titleBar.ButtonHoverForegroundColor = Microsoft.UI.Colors.White;
            titleBar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(65, 255, 255, 255);
            titleBar.ButtonPressedForegroundColor = Microsoft.UI.Colors.White;
        }

        // Paint the Win32 window class background with #FF0B0812 (COLORREF 0x0012080B)
        // before Activate() so the native Windows open animation shows #FF0B0812
        // instead of #000000 black before WinUI 3 commits its first frame.
        if (s_splashBackgroundBrush == 0)
            s_splashBackgroundBrush = CreateSolidBrush(0x0012080Bu);
        if (s_splashBackgroundBrush != 0)
            SetClassLongPtr(WindowHandle, GclpHbrBackground, s_splashBackgroundBrush);

        _appWindow.Changed += OnAppWindowChanged;
        _suppressInitialShow = true;
        if (!SetWindowSubclass(WindowHandle, _callback, SubclassId, 0))
            throw new InvalidOperationException($"Could not install the window message hook (Win32 {Marshal.GetLastWin32Error()}).");

        RestoreBounds();
    }

    public void ShowAfterFirstFrame()
    {
        if (!_suppressInitialShow) return;
        _suppressInitialShow = false;
        _appWindow?.Show();
    }

    public void EnsureChildWindowHooks()
    {
        if (_disposed || WindowHandle == 0) return;
        EnumChildWindows(WindowHandle, (childHwnd, _) =>
        {
            if (_subclassedChildren.Add(childHwnd) && !SetWindowSubclass(childHwnd, _childCallback, ChildSubclassId, 0))
                _subclassedChildren.Remove(childHwnd);
            return true;
        }, 0);
    }

    private nint ChildWindowSubclassProc(nint hwnd, uint message, nint wParam, nint lParam, nuint subclassId, nuint referenceData)
    {
        try
        {
            if (message == WmNcDestroy)
            {
                _subclassedChildren.Remove(hwnd);
                RemoveWindowSubclass(hwnd, _childCallback, ChildSubclassId);
                return DefSubclassProc(hwnd, message, wParam, lParam);
            }

            if (TryGetClientPointerPress(hwnd, isChildWindow: true, message, wParam, lParam, out int clientX, out int clientY))
                ClientPointerPressed?.Invoke(clientX, clientY);

            return DefSubclassProc(hwnd, message, wParam, lParam);
        }
        catch
        {
            return DefSubclassProc(hwnd, message, wParam, lParam);
        }
    }

    private nint WindowSubclassProc(nint hwnd, uint message, nint wParam, nint lParam, nuint subclassId, nuint referenceData)
    {
        nint result = 0;
        bool forwarded = false;
        try
        {
            if (message == WmWindowPosChanging && _suppressInitialShow && lParam != 0)
            {
                var pos = Marshal.PtrToStructure<WindowPos>(lParam);
                if ((pos.Flags & SwpShowWindow) != 0)
                {
                    pos.Flags &= ~SwpShowWindow;
                    Marshal.StructureToPtr(pos, lParam, false);
                }
            }

            if (message == WmEnterSizeMove)
            {
                if (!IsInteractiveResize)
                {
                    IsInteractiveResize = true;
                    DispatcherQueue.GetForCurrentThread()?.TryEnqueue(() => InteractiveResizeStarted?.Invoke());
                }
            }

            if (message == WmSizing)
            {
                // Preserve the native edge/corner rectangle. WinUI lays out at the
                // resulting client size instead of scaling a cached full-window image.
                return DefSubclassProc(hwnd, message, wParam, lParam);
            }

            // WM_SIZING is deliberately passed through unchanged. WinUI remeasures
            // its layout at the new client size; forcing a fixed aspect ratio or
            // stretching a cached whole-window bitmap would distort controls/art.
            // WM_DPICHANGED is left to the framework/default procedure so its
            // suggested monitor rectangle and composition scale are honored.
            if (message == WmNcLButtonDown && wParam.ToInt32() == HtCaption)
                MessageReceived?.Invoke(message, wParam, lParam);
            if (TryGetClientPointerPress(hwnd, isChildWindow: false, message, wParam, lParam, out int clientX, out int clientY))
                ClientPointerPressed?.Invoke(clientX, clientY);

            result = DefSubclassProc(hwnd, message, wParam, lParam);
            forwarded = true;
            if (message == WmGetMinMaxInfo)
                ApplyMinimumTrackingSize(hwnd, lParam);
            if (message is 0x800 or 0x0312) MessageReceived?.Invoke(message, wParam, lParam);
            if (message == WmDpiChanged)
                DispatcherQueue.GetForCurrentThread()?.TryEnqueue(UpdateLayoutForDpi);
            if (message == WmExitSizeMove)
            {
                bool wasResizing = IsInteractiveResize;
                IsInteractiveResize = false;
                if (wasResizing)
                    DispatcherQueue.GetForCurrentThread()?.TryEnqueue(() => InteractiveResizeCompleted?.Invoke());
            }
            if (message == WmNcDestroy)
                IsInteractiveResize = false;
            return result;
        }
        catch
        {
            // Never allow a managed exception to unwind through the native WndProc.
            return forwarded ? result : DefSubclassProc(hwnd, message, wParam, lParam);
        }
    }

    private static void ApplyMinimumTrackingSize(nint hwnd, nint pointer)
    {
        if (pointer == 0) return;
        var info = Marshal.PtrToStructure<MinMaxInfo>(pointer);
        uint dpi = GetDpiForWindow(hwnd);
        if (dpi == 0) dpi = 96;
        info.MinTrackSize.X = (int)Math.Ceiling(MinimumWidthDip * dpi / 96d);
        info.MinTrackSize.Y = (int)Math.Ceiling(MinimumHeightDip * dpi / 96d);
        Marshal.StructureToPtr(info, pointer, false);
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        // Keep size/position callbacks free of disk I/O. Persist only on close,
        // matching the WPF shell and avoiding work during continuous resize.
        if (sender.Presenter is OverlappedPresenter presenter)
        {
            if (presenter.State == OverlappedPresenterState.Minimized)
            {
                _wasMinimized = true;
            }
            else
            {
                if (_wasMinimized)
                {
                    _wasMinimized = false;
                    DispatcherQueue.GetForCurrentThread()?.TryEnqueue(() =>
                    {
                        if (_disposed) return;
                        _layoutRoot.InvalidateMeasure();
                        _layoutRoot.InvalidateArrange();
                        WindowRestored?.Invoke();
                    });
                }
                if (presenter.State != OverlappedPresenterState.Maximized)
                {
                    _normalPosition = sender.Position;
                    _normalSize = sender.Size;
                    _hasNormalBounds = true;
                }
            }
        }
    }

    private void UpdateLayoutForDpi()
    {
        if (_disposed) return;
        _layoutRoot.InvalidateMeasure();
        _layoutRoot.InvalidateArrange();
    }

    private void RestoreBounds()
    {
        if (_appWindow is null) return;
        try
        {
            if (!File.Exists(_boundsFile))
            {
                uint dpi = CurrentDpi;
                var initialSize = new SizeInt32((int)Math.Round(1280 * dpi / 96d), (int)Math.Round(720 * dpi / 96d));
                _appWindow.Resize(initialSize);
                CenterOnCurrentDisplay(initialSize);
                if (_appWindow.Presenter is OverlappedPresenter presenter) presenter.Restore();
                return;
            }

            var state = JsonSerializer.Deserialize<SavedWindowBounds>(WinUiAppPaths.ReadAllTextShared(_boundsFile));
            if (state is null) return;
            uint currentDpi = CurrentDpi;
            int width = (int)Math.Round(state.WidthDip * currentDpi / 96d);
            int height = (int)Math.Round(state.HeightDip * currentDpi / 96d);
            int minWidth = (int)Math.Ceiling(MinimumWidthDip * currentDpi / 96d);
            int minHeight = (int)Math.Ceiling(MinimumHeightDip * currentDpi / 96d);
            width = Math.Max(width, minWidth);
            height = Math.Max(height, minHeight);
            _appWindow.Resize(new SizeInt32(width, height));
            if (IsOnVirtualScreen(state.X, state.Y, width, height))
                _appWindow.Move(new PointInt32(state.X, state.Y));
            _normalPosition = _appWindow.Position;
            _normalSize = new SizeInt32(width, height);
            _hasNormalBounds = true;
            if (state.Maximized && _appWindow.Presenter is OverlappedPresenter restoredPresenter)
                restoredPresenter.Maximize();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            // Invalid or stale saved bounds fall back to the platform's default placement.
        }
    }

    private void CenterOnCurrentDisplay(SizeInt32 size)
    {
        if (_appWindow is null) return;
        var display = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Nearest);
        var work = display.WorkArea;
        _appWindow.Move(new PointInt32(work.X + (work.Width - size.Width) / 2, work.Y + (work.Height - size.Height) / 2));
        _normalPosition = _appWindow.Position;
        _normalSize = size;
        _hasNormalBounds = true;
    }

    private void SaveBounds()
    {
        if (_appWindow is null) return;
        try
        {
            uint dpi = CurrentDpi;
            bool maximized = _appWindow.Presenter is OverlappedPresenter presenter && presenter.State == OverlappedPresenterState.Maximized;
            var position = _hasNormalBounds ? _normalPosition : _appWindow.Position;
            var size = _hasNormalBounds ? _normalSize : _appWindow.Size;
            var bounds = new SavedWindowBounds(
                position.X, position.Y,
                size.Width * 96d / dpi, size.Height * 96d / dpi, maximized);
            WinUiAppPaths.AtomicWriteAllText(_boundsFile, JsonSerializer.Serialize(bounds));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Window persistence is best-effort; it must never prevent closing.
        }
    }

    private static bool IsOnVirtualScreen(int x, int y, int width, int height)
    {
        int left = GetSystemMetrics(76); // SM_XVIRTUALSCREEN
        int top = GetSystemMetrics(77); // SM_YVIRTUALSCREEN
        int right = left + GetSystemMetrics(78);
        int bottom = top + GetSystemMetrics(79);
        return x < right && x + Math.Min(width, 240) > left && y < bottom && y + Math.Min(height, 140) > top;
    }

    private bool TryGetClientPointerPress(nint hwnd, bool isChildWindow, uint message, nint wParam, nint lParam, out int clientX, out int clientY)
    {
        clientX = 0;
        clientY = 0;
        Point pt;
        switch (message)
        {
            case WmLButtonDown when isChildWindow:
                pt = UnpackPoint(lParam);
                ClientToScreen(hwnd, ref pt);
                ScreenToClient(WindowHandle, ref pt);
                clientX = pt.X;
                clientY = pt.Y;
                return true;
            case WmNcLButtonDown when wParam.ToInt32() == HtCaption:
                pt = UnpackPoint(lParam);
                ScreenToClient(WindowHandle, ref pt);
                clientX = pt.X;
                clientY = pt.Y;
                return true;
            case WmPointerDown when isChildWindow && IsFirstPointerButton(wParam):
            case WmNcPointerDown when IsFirstPointerButton(wParam):
                pt = UnpackPoint(lParam);
                ScreenToClient(WindowHandle, ref pt);
                clientX = pt.X;
                clientY = pt.Y;
                return true;
            case WmSetCursor when !isChildWindow
                && (lParam.ToInt64() & 0xFFFF) == HtCaption
                && ((lParam.ToInt64() >> 16) & 0xFFFF) == WmLButtonDown:
            case WmSysCommand when !isChildWindow && (wParam.ToInt32() & 0xFFF0) == ScMove:
                if (!GetCursorPos(out pt)) return false;
                ScreenToClient(WindowHandle, ref pt);
                clientX = pt.X;
                clientY = pt.Y;
                return true;
            default:
                return false;
        }
    }

    private static bool IsFirstPointerButton(nint wParam) =>
        ((wParam.ToInt64() >> 16) & PointerFlagFirstButton) != 0;

    private static Point UnpackPoint(nint lParam) => new()
    {
        X = unchecked((short)(lParam.ToInt64() & 0xFFFF)),
        Y = unchecked((short)((lParam.ToInt64() >> 16) & 0xFFFF))
    };

    public void DumpForensicState(string stage)
    {
        if (WindowHandle == 0) return;
        nint style = GetWindowLongPtr(WindowHandle, -16);   // GWL_STYLE
        nint exStyle = GetWindowLongPtr(WindowHandle, -20); // GWL_EXSTYLE
        long s = style.ToInt64();
        long ex = exStyle.ToInt64();
        bool hasThickFrame = (s & 0x00040000) != 0;
        bool hasCaption = (s & 0x00C00000) == 0x00C00000;
        bool hasNoRedir = (ex & 0x00200000) != 0;
        bool hasLayered = (ex & 0x00080000) != 0;

        bool customSupported = AppWindowTitleBar.IsCustomizationSupported();
        bool extends = _appWindow?.TitleBar.ExtendsContentIntoTitleBar ?? false;

        int ncRendering = -1;
        int hrNc = DwmGetWindowAttribute(WindowHandle, 1, out ncRendering, sizeof(int));
        int hrExt = DwmGetWindowAttribute(WindowHandle, 9, out Rect extBounds, Marshal.SizeOf<Rect>());
        GetWindowRect(WindowHandle, out Rect winRect);
        GetClientRect(WindowHandle, out Rect cliRect);

        bool fxSupported = false;
        bool fxFast = false;
        try
        {
            var caps = Windows.UI.Composition.CompositionCapabilities.GetForCurrentView();
            fxSupported = caps.AreEffectsSupported();
            fxFast = caps.AreEffectsFast();
        }
        catch { }

        App.PerfLog($"[FORENSIC {stage}] GWL_STYLE=0x{s:X8} (WS_THICKFRAME={hasThickFrame}, WS_CAPTION={hasCaption}), GWL_EXSTYLE=0x{ex:X8} (WS_EX_NOREDIRECTIONBITMAP={hasNoRedir}, WS_EX_LAYERED={hasLayered})");
        App.PerfLog($"[FORENSIC {stage}] ExtendsContentIntoTitleBar={extends}, IsCustomizationSupported={customSupported}, CompositionEffectsSupported={fxSupported}, AreEffectsFast={fxFast}");
        App.PerfLog($"[FORENSIC {stage}] DWMWA_NCRENDERING_ENABLED={ncRendering} (hr=0x{hrNc:X8}), ExtendedFrame=({extBounds.Left},{extBounds.Top},{extBounds.Right},{extBounds.Bottom}) (hr=0x{hrExt:X8}), WindowRect=({winRect.Left},{winRect.Top},{winRect.Right},{winRect.Bottom}), ClientRect=({cliRect.Left},{cliRect.Top},{cliRect.Right},{cliRect.Bottom})");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SaveBounds();
        if (_appWindow is not null) _appWindow.Changed -= OnAppWindowChanged;
        foreach (nint childHwnd in _subclassedChildren.ToArray())
            RemoveWindowSubclass(childHwnd, _childCallback, ChildSubclassId);
        _subclassedChildren.Clear();
        RemoveWindowSubclass(WindowHandle, _callback, SubclassId);
    }

    private sealed record SavedWindowBounds(int X, int Y, double WidthDip, double HeightDip, bool Maximized);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint hwnd, SubclassProc callback, nuint subclassId, nuint referenceData);
    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc callback, nuint subclassId);
    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(nint hwndParent, EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint hwnd, ref Point lpPoint);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(nint hwnd, ref Point lpPoint);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point lpPoint);
    [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")]
    private static extern nint SetClassLongPtr(nint hwnd, int nIndex, nint dwNewLong);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hwnd, int nIndex);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out Rect lpRect);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint hwnd, out Rect lpRect);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attr, out int attrValue, int attrSize);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attr, out Rect attrValue, int attrSize);
    [DllImport("gdi32.dll")]
    private static extern nint CreateSolidBrush(uint color);
}

public sealed class WinUiDispatcher : IUiDispatcher
{
    private readonly DispatcherQueue _queue = DispatcherQueue.GetForCurrentThread();
    public bool HasThreadAccess => _queue.HasThreadAccess;
    public void Enqueue(Action action) => _queue.TryEnqueue(() => action());
    public Task EnqueueAsync(Action action)
    {
        if (HasThreadAccess) { action(); return Task.CompletedTask; }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.TryEnqueue(() => { try { action(); completion.SetResult(); } catch (Exception ex) { completion.SetException(ex); } }))
            completion.SetException(new InvalidOperationException("The UI dispatcher is shutting down."));
        return completion.Task;
    }
    public async Task EnqueueAsync(Func<Task> asyncAction)
    {
        if (HasThreadAccess) { await asyncAction(); return; }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.TryEnqueue(async () => { try { await asyncAction(); completion.SetResult(); } catch (Exception ex) { completion.SetException(ex); } }))
            completion.SetException(new InvalidOperationException("The UI dispatcher is shutting down."));
        await completion.Task;
    }
}

public sealed class WinUiAppTimer : IAppTimer
{
    private readonly DispatcherQueueTimer _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
    public TimeSpan Interval { get => _timer.Interval; set => _timer.Interval = value; }
    public bool IsRunning => _timer.IsRunning;
    public event EventHandler? Tick;
    public WinUiAppTimer() => _timer.Tick += (_, _) => Tick?.Invoke(this, EventArgs.Empty);
    public void Start() => _timer.Start();
    public void Stop() => _timer.Stop();
    public void Dispose() => _timer.Stop();
}

public sealed class WinUiAppTimerFactory : IAppTimerFactory
{
    public IAppTimer CreateTimer() => new WinUiAppTimer();
}

public sealed class WinUiAppLifecycle : IAppLifecycle
{
    public void Shutdown() => Microsoft.UI.Xaml.Application.Current.Exit();
}

public sealed class WinUiDialogFilePicker : IDialogFilePicker
{
    private readonly nint _hwnd;
    private readonly Func<XamlRoot> _xamlRoot;
    public WinUiDialogFilePicker(nint hwnd, Func<XamlRoot> xamlRoot) { _hwnd = hwnd; _xamlRoot = xamlRoot; }

    public async Task<string?> PickFolderAsync(string? title = null)
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    public async Task<string?> PickFileAsync(string title, string filterDescription, params string[] extensions)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.MusicLibrary };
        foreach (string extension in extensions ?? [])
        {
            string normalized = extension.StartsWith('.') ? extension : $".{extension.TrimStart('*')}";
            if (!string.IsNullOrWhiteSpace(normalized)) picker.FileTypeFilter.Add(normalized);
        }
        if (picker.FileTypeFilter.Count == 0) picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    public async Task<bool> ConfirmAsync(string title, string message)
    {
        var dialog = new ContentDialog { XamlRoot = _xamlRoot(), Title = title, Content = message, PrimaryButtonText = "Yes", CloseButtonText = "No", DefaultButton = ContentDialogButton.Close };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    public async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new ContentDialog { XamlRoot = _xamlRoot(), Title = title, Content = message, CloseButtonText = "OK", DefaultButton = ContentDialogButton.Close };
        await dialog.ShowAsync();
    }

    public Task<string?> PromptTextAsync(string title, string prompt, string? defaultValue = null) =>
        PromptTextValidatedAsync(title, prompt, defaultValue, null);

    public async Task<string?> PromptTextValidatedAsync(string title, string prompt, string? defaultValue, Func<string, string?>? validate)
    {
        var input = new TextBox { Text = defaultValue ?? string.Empty, PlaceholderText = prompt, MinWidth = 260 };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(input);
        var validationText = new TextBlock
        {
            FontSize = 12,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.OrangeRed),
            Visibility = Visibility.Collapsed
        };
        panel.Children.Add(validationText);
        var dialog = new ContentDialog { XamlRoot = _xamlRoot(), Title = title, Content = panel, PrimaryButtonText = "OK", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };

        void UpdateValidation()
        {
            string? error = string.IsNullOrWhiteSpace(input.Text)
                ? "Playlist name cannot be empty"
                : validate?.Invoke(input.Text.Trim());
            dialog.IsPrimaryButtonEnabled = error == null;
            validationText.Text = error ?? string.Empty;
            validationText.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
        }

        input.TextChanged += (_, _) => UpdateValidation();
        input.KeyDown += (_, args) =>
        {
            if (args.Key == Windows.System.VirtualKey.Enter && !dialog.IsPrimaryButtonEnabled)
                args.Handled = true;
        };
        dialog.Opened += (_, _) =>
        {
            input.SelectAll();
            input.Focus(FocusState.Programmatic);
        };
        UpdateValidation();
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? input.Text.Trim() : null;
    }
}
