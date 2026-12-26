using System.Runtime.InteropServices;
using MusicPlayer.Models;
using Windows.Media;
using Windows.Storage;
using Windows.Storage.Streams;

namespace MusicPlayer.WinUI.Platform;

/// <summary>Win32 hot-key and Windows media-transport bridge for the WinUI window.</summary>
public sealed class WinUiWindowsIntegrationService : IDisposable
{
    private const int WmHotKey = 0x0312;
    private const int HotKeyPrevious = 4, HotKeyPlayPause = 5, HotKeyNext = 6;
    private const uint VkF9 = 0x78, VkF10 = 0x79, VkF11 = 0x7A;
    private readonly nint _hwnd;
    private SystemMediaTransportControls? _controls;
    private Func<(TimeSpan Position, TimeSpan Duration)?>? _timelineProvider;
    private int _positionTickCount;
    private bool _disposed;

    public event Action? PlayPauseRequested;
    public event Action? NextRequested;
    public event Action? PreviousRequested;

    public WinUiWindowsIntegrationService(nint hwnd)
    {
        _hwnd = hwnd;
        RegisterHotKey(hwnd, HotKeyPrevious, 0, VkF9);
        RegisterHotKey(hwnd, HotKeyPlayPause, 0, VkF10);
        RegisterHotKey(hwnd, HotKeyNext, 0, VkF11);
        try
        {
            _controls = SystemMediaTransportControlsInterop.GetForWindow(hwnd);
            _controls.IsPlayEnabled = true;
            _controls.IsPauseEnabled = true;
            _controls.IsNextEnabled = true;
            _controls.IsPreviousEnabled = true;
            _controls.PlaybackStatus = MediaPlaybackStatus.Closed;
            _controls.ButtonPressed += OnButtonPressed;
        }
        catch
        {
            _controls = null;
        }
    }

    public void SetTimelineProvider(Func<(TimeSpan Position, TimeSpan Duration)?> provider) => _timelineProvider = provider;

    public bool HandleWindowMessage(uint message, nint wParam)
    {
        if (message != WmHotKey) return false;
        switch (wParam.ToInt32())
        {
            case HotKeyPrevious: PreviousRequested?.Invoke(); break;
            case HotKeyPlayPause: PlayPauseRequested?.Invoke(); break;
            case HotKeyNext: NextRequested?.Invoke(); break;
        }
        return true;
    }

    public void UpdateTrackInfo(MusicTrack track)
    {
        if (_controls is null || track is null) return;
        try
        {
            var updater = _controls.DisplayUpdater;
            updater.Type = MediaPlaybackType.Music;
            updater.MusicProperties.Title = string.IsNullOrWhiteSpace(track.Title) ? "Unknown Title" : track.Title;
            updater.MusicProperties.Artist = string.IsNullOrWhiteSpace(track.Artist) ? "Unknown Artist" : track.Artist;
            updater.MusicProperties.AlbumTitle = track.Album ?? string.Empty;
            updater.Update();
            UpdateTimeline(track);
            _ = UpdateThumbnailAsync(track.AlbumArtPath);
        }
        catch { }
    }

    public void ReportPlaying() => SetPlaybackStatus(MediaPlaybackStatus.Playing);
    public void ReportPaused() => SetPlaybackStatus(MediaPlaybackStatus.Paused);
    public void ReportStopped() => SetPlaybackStatus(MediaPlaybackStatus.Stopped);
    public void RefreshTimeline() => UpdateTimeline(null);
    public void ReportPositionTick() { if (++_positionTickCount % 16 == 0) UpdateTimeline(null); }

    public void RequestPlayPause() => PlayPauseRequested?.Invoke();
    public void RequestNext() => NextRequested?.Invoke();
    public void RequestPrevious() => PreviousRequested?.Invoke();

    private void OnButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        Action? action = args.Button switch
        {
            SystemMediaTransportControlsButton.Play or SystemMediaTransportControlsButton.Pause => PlayPauseRequested,
            SystemMediaTransportControlsButton.Next => NextRequested,
            SystemMediaTransportControlsButton.Previous => PreviousRequested,
            _ => null
        };
        action?.Invoke();
    }

    private void SetPlaybackStatus(MediaPlaybackStatus status)
    {
        if (_controls is null) return;
        try { _controls.PlaybackStatus = status; UpdateTimeline(null); } catch { }
    }

    private void UpdateTimeline(MusicTrack? trackHint)
    {
        if (_controls is null) return;
        try
        {
            var current = _timelineProvider?.Invoke();
            if (current is null) return;
            var (position, duration) = current.Value;
            if (duration <= TimeSpan.Zero && trackHint is not null && trackHint.Duration > 0)
                duration = TimeSpan.FromMilliseconds(trackHint.Duration);
            if (duration <= TimeSpan.Zero) return;
            position = position < TimeSpan.Zero ? TimeSpan.Zero : position > duration ? duration : position;
            _controls.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero,
                EndTime = duration,
                Position = position,
                MinSeekTime = TimeSpan.Zero,
                MaxSeekTime = duration
            });
        }
        catch { }
    }

    private async Task UpdateThumbnailAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            var thumbnail = RandomAccessStreamReference.CreateFromFile(file);
            var controls = _controls;
            if (controls is null) return;
            controls.DisplayUpdater.Thumbnail = thumbnail;
            controls.DisplayUpdater.Update();
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterHotKey(_hwnd, HotKeyPrevious);
        UnregisterHotKey(_hwnd, HotKeyPlayPause);
        UnregisterHotKey(_hwnd, HotKeyNext);
        if (_controls is not null)
        {
            _controls.ButtonPressed -= OnButtonPressed;
            try { _controls.PlaybackStatus = MediaPlaybackStatus.Closed; } catch { }
            _controls = null;
        }
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint virtualKey);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hwnd, int id);
}
