using System.Runtime.InteropServices;

namespace MusicPlayer.WinUI.Platform;

/// <summary>Small native notification-area bridge for restore and exit shell commands.</summary>
public sealed class WinUiSystemTrayService : IDisposable
{
    private const uint WmTrayIcon = 0x800;
    private const int WmLeftButtonUp = 0x0202;
    private const int WmLeftButtonDoubleClick = 0x0203;
    private const int WmRightButtonUp = 0x0205;
    private const int NimAdd = 0;
    private const int NimDelete = 2;
    private const uint NifMessage = 1, NifIcon = 2, NifTip = 4;
    private const uint MfString = 0, MfSeparator = 0x800;
    private const uint TpmRightButton = 2, TpmReturnCommand = 0x100, TpmNoNotify = 0x80;
    private const int CmdPlayPause = 1001, CmdNext = 1002, CmdPrevious = 1003, CmdOpen = 1004, CmdExit = 1005;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int Size;
        public nint Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Item;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    private readonly nint _hwnd;
    private nint _icon;
    private bool _ownsIcon;
    private bool _installed;
    public event Action? OpenRequested;
    public event Action? PlayPauseRequested;
    public event Action? NextRequested;
    public event Action? PreviousRequested;
    public event Action? ExitRequested;

    public WinUiSystemTrayService(nint hwnd)
    {
        _hwnd = hwnd;
        string? executable = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(executable))
        {
            _icon = ExtractIcon(0, executable, 0);
            _ownsIcon = _icon != 0 && _icon != 1;
        }
        if (_icon == 0 || _icon == 1) _icon = LoadIcon(0, (nint)32512);
        var data = new NotifyIconData { Size = Marshal.SizeOf<NotifyIconData>(), Window = hwnd, Id = 1, Flags = NifMessage | NifIcon | NifTip, CallbackMessage = WmTrayIcon, Icon = _icon, Tip = "NOVA" };
        _installed = Shell_NotifyIcon(NimAdd, ref data);
    }

    public bool HandlesMessage(uint message, nint lParam)
    {
        if (message != WmTrayIcon) return false;
        int mouseMessage = unchecked((int)(long)lParam) & 0xffff;
        if (mouseMessage is WmLeftButtonUp or WmLeftButtonDoubleClick) OpenRequested?.Invoke();
        else if (mouseMessage == WmRightButtonUp) ShowMenu();
        return true;
    }

    private void ShowMenu()
    {
        nint menu = CreatePopupMenu();
        if (menu == 0) return;
        try
        {
            AppendMenu(menu, MfString, CmdOpen, "Open NOVA");
            AppendMenu(menu, MfSeparator, 0, string.Empty);
            AppendMenu(menu, MfString, CmdPlayPause, "Play/Pause");
            AppendMenu(menu, MfString, CmdNext, "Next");
            AppendMenu(menu, MfString, CmdPrevious, "Previous");
            AppendMenu(menu, MfSeparator, 0, string.Empty);
            AppendMenu(menu, MfString, CmdExit, "Exit");
            GetCursorPos(out var point);
            SetForegroundWindow(_hwnd);
            int command = TrackPopupMenuEx(menu, TpmRightButton | TpmReturnCommand | TpmNoNotify, point.X, point.Y, _hwnd, 0);
            if (command == CmdOpen) OpenRequested?.Invoke();
            else if (command == CmdPlayPause) PlayPauseRequested?.Invoke();
            else if (command == CmdNext) NextRequested?.Invoke();
            else if (command == CmdPrevious) PreviousRequested?.Invoke();
            else if (command == CmdExit) ExitRequested?.Invoke();
        }
        finally { DestroyMenu(menu); }
    }

    public void Dispose()
    {
        if (_installed)
        {
            var data = new NotifyIconData { Size = Marshal.SizeOf<NotifyIconData>(), Window = _hwnd, Id = 1 };
            Shell_NotifyIcon(NimDelete, ref data);
            _installed = false;
        }
        if (_ownsIcon && _icon != 0) DestroyIcon(_icon);
        _icon = 0;
        _ownsIcon = false;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(int message, ref NotifyIconData data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern nint ExtractIcon(nint instance, string file, uint index);
    [DllImport("user32.dll")] private static extern nint LoadIcon(nint instance, nint iconName);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(nint menu, uint flags, nint id, string text);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint hwnd, nint parameters);
}
