using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicPlayer.Abstractions;
using MusicPlayer.Database;
using MusicPlayer.Library;
using MusicPlayer.Services;
using MusicPlayer.Utilities;

namespace MusicPlayer.ViewModels;

/// <summary>
/// Top-level platform-agnostic Shell ViewModel composing <see cref="PlayerViewModel"/>,
/// <see cref="LibraryViewModel"/>, <see cref="EqualizerViewModel"/>, and <see cref="SettingsViewModel"/>.
/// </summary>
public partial class ShellViewModel : ViewModelBase, IDisposable
{
    private readonly IUiDispatcher _dispatcher;
    private readonly IAppTimerFactory _timerFactory;
    private readonly IAppLifecycle _lifecycle;
    private readonly UiOperationTracker _uiOps = new();
    private readonly BackgroundTaskRegistry _backgroundTaskRegistry = new();
    private readonly Dictionary<ToastItem, IAppTimer> _toastTimers = new();
    private ToastItem? _loadingToast;
    private ToastItem? _sleepToast;

    /// <summary>Maximum simultaneously visible transient toasts; older ones
    /// are dismissed gracefully (animated out by the host) instead of being
    /// overwritten in place.</summary>
    private const int MaxTransientToasts = 3;

    /// <summary>Ordered transient toast queue, oldest first. The host renders
    /// it as a single bottom-right stack above the pinned Sleep Timer pill.</summary>
    public ObservableCollection<ToastItem> Toasts { get; } = new();

    [ObservableProperty] private string _selectedSection = "Home";
    [ObservableProperty] private string _statusBarMessage = string.Empty;
    [ObservableProperty] private bool _isStatusBarVisible;
    [ObservableProperty] private bool _isStatusBarLoading;
    [ObservableProperty] private string _statusBarActionText = string.Empty;
    [ObservableProperty] private string _backdropLabel = "Glass";
    [ObservableProperty] private bool _isNowPlayingOpen;
    [ObservableProperty] private bool _isQueueOpen;
    [ObservableProperty] private bool _isNavCollapsed = true;

    public PlayerViewModel Player { get; }
    public LibraryViewModel Library { get; }
    public EqualizerViewModel Equalizer { get; }
    public SettingsViewModel Settings { get; }
    public BackgroundTaskRegistry BackgroundTasks => _backgroundTaskRegistry;
    public UiOperationTracker UiOperations => _uiOps;

    public ShellViewModel(
        PlaybackService playback,
        DatabaseService db,
        SettingsService settings,
        MusicScanner scanner,
        IUiDispatcher dispatcher,
        IAppTimerFactory timerFactory,
        IDialogFilePicker dialogPicker,
        IAppLifecycle lifecycle)
    {
        _dispatcher = dispatcher;
        _timerFactory = timerFactory;
        _lifecycle = lifecycle;

        Player = new PlayerViewModel(playback, db, dispatcher, timerFactory, ShowStatusBar, settings);
        Library = new LibraryViewModel(db, scanner, dispatcher, dialogPicker, ShowStatusBar, playback, msg => ShowStatusBarWithHiddenAction(msg, 4000));
        Equalizer = new EqualizerViewModel(playback, db, settings, ShowStatusBar);
        Settings = new SettingsViewModel(playback, settings, dispatcher, timerFactory, lifecycle, _uiOps, ShowStatusBar);
        Settings.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.SleepTimerRemainingText))
                _dispatcher.Enqueue(SyncSleepToastCore);
        };

        _ = InitializeAsync();
    }

    public async Task InitializeAsync()
    {
        await Library.RefreshCountsAndHomeAsync(_uiOps.Token);
        await Library.LoadAllTracksAsync(_uiOps.Token);
    }

    [RelayCommand]
    private async Task SelectSectionAsync(string? section)
    {
        if (string.IsNullOrWhiteSpace(section)) return;
        IsNowPlayingOpen = false;
        SelectedSection = section;
        await Library.LoadSectionAsync(section, _uiOps.Token);
    }

    [RelayCommand]
    private void OpenNowPlaying() => IsNowPlayingOpen = true;

    [RelayCommand]
    private void CloseNowPlaying() => IsNowPlayingOpen = false;

    [RelayCommand]
    private void ToggleNowPlaying() => IsNowPlayingOpen = !IsNowPlayingOpen;

    [RelayCommand]
    private void ToggleQueue() => IsQueueOpen = !IsQueueOpen;

    [RelayCommand]
    private void ToggleNavCollapsed() => IsNavCollapsed = !IsNavCollapsed;

    [RelayCommand]
    private void ExitApp() => _lifecycle.Shutdown();

    public void ShowStatusBar(string message, int durationMs = 2500)
        => _dispatcher.Enqueue(() => ShowStatusBarCore(message, durationMs, string.Empty));

    public void ShowStatusBarWithHiddenAction(string message, int durationMs = 4000)
        => _dispatcher.Enqueue(() => ShowStatusBarCore(message, durationMs, "Hidden files"));

    public void ShowStatusBarLoading(string message)
    {
        _dispatcher.Enqueue(() =>
        {
            if (_loadingToast is not null && Toasts.Contains(_loadingToast))
            {
                // Update the single loading pill in place.
                if (_loadingToast.IsDismissing) CancelDismissCore(_loadingToast);
                _loadingToast.Message = message;
                _loadingToast.ActionText = string.Empty;
                _loadingToast.IsLoading = true;
            }
            else
            {
                _loadingToast = new ToastItem { Message = message, IsLoading = true };
                Toasts.Insert(0, _loadingToast);
            }
            SyncLegacyStatusBar();
        });
    }

    private void ShowStatusBarCore(string message, int durationMs, string actionText)
    {
        if (string.IsNullOrEmpty(message))
        {
            DismissAllToastsCore();
            return;
        }

        ToastItem item;
        if (_loadingToast is not null && Toasts.Contains(_loadingToast))
        {
            // The final message replaces the loading pill in place.
            item = _loadingToast;
            _loadingToast = null;
            if (item.IsDismissing) CancelDismissCore(item);
            item.Message = message;
            item.ActionText = actionText;
            item.IsLoading = false;
        }
        else
        {
            // Deduplication: an identical active toast just refreshes its
            // auto-dismiss timer instead of spawning a second card.
            var existing = Toasts.FirstOrDefault(t =>
                !t.IsSleepTimer && !t.IsDismissing && !t.IsLoading
                && t.Message == message && t.ActionText == actionText);
            if (existing is not null)
            {
                RestartToastTimer(existing, durationMs);
                SyncLegacyStatusBar();
                return;
            }

            item = new ToastItem { Message = message, ActionText = actionText, IsLoading = false };
            Toasts.Insert(0, item);
            EnforceTransientToastCap();
        }

        RestartToastTimer(item, durationMs);
        SyncLegacyStatusBar();
    }

    private void RestartToastTimer(ToastItem item, int durationMs)
    {
        StopToastTimer(item);
        if (durationMs <= 0) return;

        var timer = _timerFactory.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(durationMs);
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _dispatcher.Enqueue(() => BeginDismissCore(item));
        };
        _toastTimers[item] = timer;
        timer.Start();
    }

    private void StopToastTimer(ToastItem item)
    {
        if (!_toastTimers.TryGetValue(item, out var timer)) return;
        _toastTimers.Remove(item);
        try { timer.Stop(); } catch { }
        try { timer.Dispose(); } catch { }
    }

    // Two-phase dismissal shared by expiry, cap eviction, action clicks and
    // clear-all: mark IsDismissing and let the host play the exit (inner
    // slide-out plus outer height collapse). The item is removed from the
    // collection ONLY by CompleteDismissToast, which the host calls from
    // inside its exit Storyboard.Completed — never from a timer here — so
    // the animation can never be torn down mid-flight.
    private void BeginDismissCore(ToastItem item)
    {
        if (!Toasts.Contains(item) || item.IsDismissing) return;
        StopToastTimer(item);
        item.IsDismissing = true;
        SyncLegacyStatusBar();
    }

    private void CancelDismissCore(ToastItem item)
        => item.IsDismissing = false;

    /// <summary>Final dismissal step, called by the host from its exit
    /// Storyboard.Completed once the slide-out and height collapse finish.</summary>
    public void CompleteDismissToast(ToastItem? item)
    {
        if (item is null) return;
        _dispatcher.Enqueue(() => RemoveToastCore(item));
    }

    private void EnforceTransientToastCap()
    {
        while (Toasts.Count(t => !t.IsSleepTimer && !t.IsLoading && !t.IsDismissing) > MaxTransientToasts)
        {
            // Newest is at index 0, so the oldest transient is the last match.
            var oldest = Toasts.Last(t => !t.IsSleepTimer && !t.IsLoading && !t.IsDismissing);
            BeginDismissCore(oldest);
        }
    }

    /// <summary>Dismiss one toast (action-button click / host cleanup).</summary>
    public void DismissToast(ToastItem? item)
    {
        if (item is null) return;
        _dispatcher.Enqueue(() => BeginDismissCore(item));
    }

    private void RemoveToastCore(ToastItem item)
    {
        StopToastTimer(item);
        if (ReferenceEquals(_loadingToast, item)) _loadingToast = null;
        if (ReferenceEquals(_sleepToast, item)) _sleepToast = null;
        if (Toasts.Remove(item)) SyncLegacyStatusBar();
    }

    private void DismissAllToastsCore()
    {
        foreach (var item in Toasts.ToList()) BeginDismissCore(item);
    }

    // The Sleep Timer toast is a normal queue item: created at index 0 when
    // the countdown starts, its text updates in place every second (never
    // moving in the stack), and it dismisses two-phase when the countdown
    // clears (finish/cancel).
    private void SyncSleepToastCore()
    {
        string remaining = Settings.SleepTimerRemainingText;
        if (string.IsNullOrEmpty(remaining))
        {
            if (_sleepToast is not null) BeginDismissCore(_sleepToast);
            return;
        }

        if (_sleepToast is not null && Toasts.Contains(_sleepToast))
        {
            if (_sleepToast.IsDismissing) CancelDismissCore(_sleepToast);
            _sleepToast.Message = $"Sleep timer · {remaining}";
        }
        else
        {
            _sleepToast = new ToastItem { IsSleepTimer = true, Message = $"Sleep timer · {remaining}" };
            Toasts.Insert(0, _sleepToast);
        }
        SyncLegacyStatusBar();
    }

    private void SyncLegacyStatusBar()
    {
        var latest = Toasts.FirstOrDefault(t => !t.IsSleepTimer);
        StatusBarMessage = latest?.Message ?? string.Empty;
        StatusBarActionText = latest?.ActionText ?? string.Empty;
        IsStatusBarLoading = _loadingToast is not null && Toasts.Contains(_loadingToast);
        IsStatusBarVisible = Toasts.Any(t => !t.IsSleepTimer);
    }

    public static async Task<bool> RunCancellableWorkWithWatchdogAsync(
        Func<CancellationToken, Task> workFactory,
        Func<bool> isInteracting,
        CancellationToken lifetimeToken,
        int pollMs = 400)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        Task work;
        try
        {
            work = workFactory(linked.Token) ?? Task.CompletedTask;
        }
        catch
        {
            linked.Cancel();
            throw;
        }

        bool cancelledByWatchdog = false;
        Task watchdog = Task.Run(async () =>
        {
            try
            {
                while (!work.IsCompleted)
                {
                    if (lifetimeToken.IsCancellationRequested)
                    {
                        linked.Cancel();
                        break;
                    }
                    if (isInteracting())
                    {
                        cancelledByWatchdog = true;
                        linked.Cancel();
                        break;
                    }
                    await Task.Delay(pollMs, lifetimeToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                linked.Cancel();
            }
        });

        try
        {
            await work.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        finally
        {
            if (!work.IsCompleted)
            {
                try { linked.Cancel(); } catch (ObjectDisposedException) { }
            }
            try { await watchdog.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        return cancelledByWatchdog;
    }

    public void Dispose()
    {
        _uiOps.BeginShutdown();
        foreach (var timer in _toastTimers.Values)
        {
            try { timer.Stop(); } catch { }
            try { timer.Dispose(); } catch { }
        }
        _toastTimers.Clear();
        Player.Dispose();
        Equalizer.Dispose();
        Settings.Dispose();
    }
}
