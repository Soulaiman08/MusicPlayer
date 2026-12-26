using System;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicPlayer.Abstractions;
using MusicPlayer.Services;
using MusicPlayer.Utilities;

namespace MusicPlayer.ViewModels;

/// <summary>
/// Platform-agnostic Settings & Sleep Timer ViewModel using <see cref="IAppTimerFactory"/>
/// and <see cref="IAppLifecycle"/>.
/// </summary>
public partial class SettingsViewModel : ViewModelBase, IDisposable
{
    private readonly PlaybackService _playback;
    private readonly SettingsService _settings;
    private readonly IUiDispatcher _dispatcher;
    private readonly IAppTimerFactory _timerFactory;
    private readonly IAppLifecycle _lifecycle;
    private readonly UiOperationTracker _uiOps;
    private readonly Action<string, int>? _showStatus;

    private CancellationTokenSource? _sleepTimerCts;
    private IAppTimer? _sleepTimerTicker;
    private DateTime? _sleepTimerEndTime;
    private bool _isManualSleepTimer;

    [ObservableProperty] private int _sleepTimerSelectedMinutes;
    [ObservableProperty] private int _sleepTimerManualMinutes = 15;
    [ObservableProperty] private bool _sleepTimerPlayToEnd;
    [ObservableProperty] private string _sleepTimerAfterAction = "Pause";
    [ObservableProperty] private string _sleepTimerRemainingText = string.Empty;
    [ObservableProperty] private string _sleepTimerStatus = string.Empty;
    private bool _sleepTimerWaitingForTrackEnd;

    public bool IsManualSleepTimerActive => _isManualSleepTimer && SleepTimerSelectedMinutes > 0;
    public int SleepTimerPresetMinutes => _isManualSleepTimer ? -1 : SleepTimerSelectedMinutes;

    public SettingsViewModel(
        PlaybackService playback,
        SettingsService settings,
        IUiDispatcher dispatcher,
        IAppTimerFactory timerFactory,
        IAppLifecycle lifecycle,
        UiOperationTracker uiOps,
        Action<string, int>? showStatus = null)
    {
        _playback = playback;
        _settings = settings;
        _dispatcher = dispatcher;
        _timerFactory = timerFactory;
        _lifecycle = lifecycle;
        _uiOps = uiOps;
        _showStatus = showStatus;
    }

    partial void OnSleepTimerManualMinutesChanged(int value)
    {
        OnPropertyChanged(nameof(IsManualSleepTimerActive));
        OnPropertyChanged(nameof(SleepTimerPresetMinutes));
    }

    partial void OnSleepTimerSelectedMinutesChanged(int value)
    {
        OnPropertyChanged(nameof(IsManualSleepTimerActive));
        OnPropertyChanged(nameof(SleepTimerPresetMinutes));
    }

    [RelayCommand]
    public void SetSleepTimer(string? mins)
    {
        if (mins == null) return;
        if (mins == "0" || mins.Equals("close", StringComparison.OrdinalIgnoreCase))
        {
            CancelSleepTimer();
            return;
        }

        int result;
        if (mins.Equals("manual", StringComparison.OrdinalIgnoreCase))
        {
            _isManualSleepTimer = true;
            result = SleepTimerManualMinutes;
        }
        else if (!int.TryParse(mins, out result) || result <= 0)
        {
            return;
        }
        else
        {
            _isManualSleepTimer = false;
        }

        result = Math.Clamp(result, 1, 999);
        // Selection guard: re-clicking the already-active preset (or the
        // same manual duration) is a no-op — no restart, no duplicate toast.
        if (_sleepTimerEndTime is not null && SleepTimerSelectedMinutes == result) return;
        StartSleepTimer(result);
    }

    [RelayCommand]
    public void CancelSleepTimer()
    {
        CancellationTokenSource? cts = _sleepTimerCts;
        _sleepTimerCts = null;
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        try { cts?.Dispose(); } catch (ObjectDisposedException) { }

        _sleepTimerTicker?.Stop();
        _sleepTimerEndTime = null;
        _sleepTimerWaitingForTrackEnd = false;
        try { _playback.Engine.SuppressNextAutoAdvance = false; } catch { }
        _isManualSleepTimer = false;
        SleepTimerSelectedMinutes = 0;
        SleepTimerRemainingText = string.Empty;
        SleepTimerStatus = string.Empty;
        _showStatus?.Invoke("Sleep timer cancelled", 2000);
    }

    private void StartSleepTimer(int minutes)
    {
        if (_uiOps.IsStopping) return;

        CancellationTokenSource? previous = _sleepTimerCts;
        _sleepTimerCts = null;
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }
        try { previous?.Dispose(); } catch (ObjectDisposedException) { }

        _sleepTimerCts = CancellationTokenSource.CreateLinkedTokenSource(_uiOps.Token);
        var token = _sleepTimerCts.Token;

        SleepTimerSelectedMinutes = minutes;
        _sleepTimerWaitingForTrackEnd = false;
        _sleepTimerEndTime = DateTime.Now.AddMinutes(minutes);
        StartSleepTimerTicker();
        _ = RunSleepTimerAsync(minutes, token);
        SleepTimerRemainingText = FormatSleepTimerRemaining(TimeSpan.FromMinutes(minutes));
        SleepTimerStatus = string.Empty;
        // No transient "Sleep timer set for X min" toast: the pinned live
        // countdown pill is itself the confirmation and updates in place.
        // Transient toasts are reserved for cancel/finish (see below).
    }

    private void StartSleepTimerTicker()
    {
        _sleepTimerTicker?.Stop();
        _sleepTimerTicker ??= _timerFactory.CreateTimer();
        _sleepTimerTicker.Interval = TimeSpan.FromSeconds(1);
        _sleepTimerTicker.Tick -= OnSleepTimerTick;
        _sleepTimerTicker.Tick += OnSleepTimerTick;
        _sleepTimerTicker.Start();
    }

    private void OnSleepTimerTick(object? sender, EventArgs e)
    {
        if (_sleepTimerEndTime == null)
        {
            SleepTimerStatus = string.Empty;
            _sleepTimerTicker?.Stop();
            return;
        }

        var rem = _sleepTimerEndTime.Value - DateTime.Now;
        if (rem <= TimeSpan.Zero)
        {
            SleepTimerRemainingText = string.Empty;
            SleepTimerStatus = _sleepTimerWaitingForTrackEnd
                ? "Waiting for current track to finish..."
                : "Finishing…";
            return;
        }

        SleepTimerRemainingText = FormatSleepTimerRemaining(rem);
        // Normal countdown lives only in SleepTimerRemainingText (toast);
        // SleepTimerStatus is reserved for transient states (waiting/finished).
    }

    private static string FormatSleepTimerRemaining(TimeSpan rem)
    {
        if (rem < TimeSpan.Zero) rem = TimeSpan.Zero;
        return rem.TotalHours >= 1
            ? $"{(int)rem.TotalHours}:{rem.Minutes:D2}:{rem.Seconds:D2}"
            : $"{(int)rem.TotalMinutes:D2}:{rem.Seconds:D2}";
    }

    private async Task RunSleepTimerAsync(int minutes, CancellationToken token)
    {
        using var operation = _uiOps.TryBegin("SleepTimer");
        if (operation == null) return;
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(minutes), token);
            await HandleSleepTimerElapsedAsync(token);
        }
        catch (OperationCanceledException)
        {
            // Cancelled or replaced
        }
        catch (Exception ex)
        {
            LogHelper.LogInfo($"SleepTimer error: {ex.Message}");
        }
    }

    private async Task HandleSleepTimerElapsedAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested) return;

        bool exitOnEnd = string.Equals(SleepTimerAfterAction, "Exit", StringComparison.OrdinalIgnoreCase);

        if (SleepTimerPlayToEnd && _playback.Engine.IsPlaying)
        {
            // Case B (playing + play-to-end): wait for the current track to
            // finish naturally. SuppressNextAutoAdvance makes the engine pause
            // at track end instead of advancing; poll until playback stops.
            _sleepTimerWaitingForTrackEnd = true;
            try { _playback.Engine.SuppressNextAutoAdvance = true; } catch { }
            _dispatcher.Enqueue(() => SleepTimerStatus = "Waiting for current track to finish...");
            try
            {
                while (!token.IsCancellationRequested && _sleepTimerWaitingForTrackEnd && _playback.Engine.IsPlaying)
                    await Task.Delay(250, token);
            }
            catch (OperationCanceledException) { return; }
            _sleepTimerWaitingForTrackEnd = false;
            try { _playback.Engine.SuppressNextAutoAdvance = false; } catch { }
        }
        // Case A (nothing playing / already paused): fall through and execute
        // immediately — never hang waiting for a track end that cannot happen.

        if (token.IsCancellationRequested) return;

        bool alreadyPaused = !_playback.Engine.IsPlaying;
        _dispatcher.Enqueue(() =>
        {
            try { _playback.Engine.Pause(); } catch { }
            _sleepTimerTicker?.Stop();
            _sleepTimerEndTime = null;
            _isManualSleepTimer = false;
            SleepTimerSelectedMinutes = 0;
            SleepTimerRemainingText = string.Empty;
            if (exitOnEnd)
            {
                SleepTimerStatus = "Sleep timer finished — exiting";
                _showStatus?.Invoke("Sleep timer finished — exiting", 2000);
            }
            else if (alreadyPaused)
            {
                SleepTimerStatus = "Sleep timer ended — playback is already paused";
                _showStatus?.Invoke("Sleep timer ended — playback is already paused", 3000);
            }
            else
            {
                SleepTimerStatus = "Sleep timer finished";
                _showStatus?.Invoke("Sleep timer finished", 2000);
            }
        });

        if (!exitOnEnd) return;
        try { await Task.Delay(900, token); }
        catch (OperationCanceledException) { return; }

        if (token.IsCancellationRequested) return;
        _dispatcher.Enqueue(() =>
        {
            try { _lifecycle.Shutdown(); } catch { }
        });
    }

    public void Dispose()
    {
        _sleepTimerTicker?.Stop();
        _sleepTimerTicker?.Dispose();
        try { _playback.Engine.SuppressNextAutoAdvance = false; } catch { }
        try { _sleepTimerCts?.Cancel(); } catch { }
        try { _sleepTimerCts?.Dispose(); } catch { }
    }
}
