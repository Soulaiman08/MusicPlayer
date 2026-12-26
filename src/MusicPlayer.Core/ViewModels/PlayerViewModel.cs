using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicPlayer.Abstractions;
using MusicPlayer.Audio;
using MusicPlayer.Database;
using MusicPlayer.Lyrics;
using MusicPlayer.Models;
using MusicPlayer.Services;
using MusicPlayer.Utilities;

namespace MusicPlayer.ViewModels;

/// <summary>
/// Platform-agnostic playback, queue, and synchronized lyrics ViewModel.
/// </summary>
public partial class PlayerViewModel : ViewModelBase, IDisposable
{
    private readonly PlaybackService _playback;
    private readonly DatabaseService _db;
    private readonly IUiDispatcher _dispatcher;
    private readonly IAppTimerFactory _timerFactory;
    private readonly IAppTimer _positionTimer;
    private readonly Action<string, int>? _showStatus;
    private readonly SettingsService? _settings;

    private bool _isUserSeeking;
    private float _volumeBeforeMute = 1.0f;
    private CancellationTokenSource? _lyricsCts;

    [ObservableProperty] private MusicTrack? _currentTrack;
    [ObservableProperty] private string _currentTrackTitle = "No track playing";
    [ObservableProperty] private string _currentTrackArtist = "Select a track from your library";
    [ObservableProperty] private string _currentTrackAlbum = string.Empty;
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _isCurrentFavorite;
    [ObservableProperty] private PlayMode _playMode = PlayMode.Order;
    [ObservableProperty] private string _playModeLabel = "Order";
    [ObservableProperty] private double _positionSeconds;
    [ObservableProperty] private double _durationSeconds = 100;
    [ObservableProperty] private string _positionText = "0:00";
    [ObservableProperty] private string _durationText = "0:00";
    [ObservableProperty] private float _volume = 1.0f;
    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private float _playbackSpeed = 1.0f;
    [ObservableProperty] private float _pitch;
    [ObservableProperty] private int _currentLyricIndex = -1;
    [ObservableProperty] private bool _hasLyrics;

    public BulkObservableCollection<MusicTrack> Queue { get; } = new();
    public BulkObservableCollection<LyricLine> Lyrics { get; } = new();

    public event EventHandler<MusicTrack>? TrackChanged;

    public PlayerViewModel(
        PlaybackService playback,
        DatabaseService db,
        IUiDispatcher dispatcher,
        IAppTimerFactory timerFactory,
        Action<string, int>? showStatus = null,
        SettingsService? settings = null)
    {
        _playback = playback;
        _db = db;
        _dispatcher = dispatcher;
        _timerFactory = timerFactory;
        _showStatus = showStatus;
        _settings = settings;

        var engine = _playback.Engine;
        PlayMode = engine.PlayMode;
        Volume = engine.Volume;
        PlaybackSpeed = settings?.Speed ?? engine.Speed;
        Pitch = settings?.Pitch ?? engine.Pitch;

        engine.TrackChanged += OnEngineTrackChanged;
        engine.PlaybackStarted += (_, _) => _dispatcher.Enqueue(() => IsPlaying = true);
        engine.PlaybackPaused += (_, _) => _dispatcher.Enqueue(() => IsPlaying = false);
        engine.PlaybackStopped += (_, _) => _dispatcher.Enqueue(() => IsPlaying = false);

        _positionTimer = _timerFactory.CreateTimer();
        _positionTimer.Interval = TimeSpan.FromMilliseconds(250);
        _positionTimer.Tick += (_, _) => UpdatePositionFromEngine();
        _positionTimer.Start();
    }

    public void BeginSeek() => _isUserSeeking = true;

    public void CommitSeek(double seconds)
    {
        _isUserSeeking = false;
        _playback.Seek(TimeSpan.FromSeconds(Math.Max(0, seconds)));
        UpdatePositionFromEngine();
    }

    [RelayCommand]
    public void PlayPause()
    {
        _playback.PlayPause();
    }

    [RelayCommand]
    public void Next() => _playback.Next();

    [RelayCommand]
    public void Previous() => _playback.Previous();

    [RelayCommand]
    public void CyclePlayMode()
    {
        var next = PlayMode switch
        {
            PlayMode.Order => PlayMode.LoopAll,
            PlayMode.LoopAll => PlayMode.Single,
            PlayMode.Single => PlayMode.Shuffle,
            _ => PlayMode.Order
        };
        PlayMode = next;
        PlayModeLabel = next.ToString();
        _playback.Engine.PlayMode = next;
        _showStatus?.Invoke($"Play mode: {next}", 1800);
    }

    [RelayCommand]
    public void ToggleMute()
    {
        if (IsMuted)
        {
            IsMuted = false;
            Volume = _volumeBeforeMute > 0.01f ? _volumeBeforeMute : 0.75f;
        }
        else
        {
            _volumeBeforeMute = Volume;
            IsMuted = true;
            Volume = 0f;
        }
    }

    public void PlayAll(IReadOnlyList<MusicTrack> tracks, bool shuffle = false)
    {
        if (tracks == null || tracks.Count == 0) return;
        if (shuffle)
        {
            PlayMode = PlayMode.Shuffle;
            PlayModeLabel = PlayMode.Shuffle.ToString();
            _playback.Engine.PlayMode = PlayMode.Shuffle;
        }
        _playback.PlayList(tracks.ToList(), 0);
        SyncQueueFromEngine();
    }

    [RelayCommand]
    public void ToggleFavorite()
    {
        if (CurrentTrack == null) return;
        ToggleFavoriteForTrack(CurrentTrack);
    }

    public void ToggleFavoriteForTrack(MusicTrack? track)
    {
        if (track == null) return;
        _db.ToggleFavorite(track.Id);
        track.IsFavorite = !track.IsFavorite;
        if (CurrentTrack != null && CurrentTrack.Id == track.Id)
            IsCurrentFavorite = track.IsFavorite;
        _showStatus?.Invoke(track.IsFavorite ? "Added to Favorites" : "Removed from Favorites", 2400);
    }

    public void PlayTrack(MusicTrack track, IReadOnlyList<MusicTrack>? contextList = null)
    {
        if (track == null || track.IsHidden) return; // hidden items never play
        if (contextList is { Count: > 0 })
        {
            int idx = -1;
            for (int i = 0; i < contextList.Count; i++)
            {
                if (contextList[i].Id == track.Id &&
                    string.Equals(contextList[i].FilePath, track.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
            if (idx >= 0)
            {
                // Never queue hidden tracks (Folders eye-on context lists):
                // queue advance would otherwise play them later.
                var audible = contextList.Where(t => !t.IsHidden).ToList();
                int audibleIdx = audible.FindIndex(t => t.Id == track.Id);
                if (audibleIdx < 0) return;
                _playback.PlayList(audible, audibleIdx);
                SyncQueueFromEngine();
                return;
            }
        }
        _playback.PlayTrack(track);
        SyncQueueFromEngine();
    }

    public void AddToQueue(MusicTrack track)
    {
        if (track == null || track.IsHidden) return;
        _playback.Engine.AddToQueue(track);
        SyncQueueFromEngine();
        _showStatus?.Invoke($"Added to queue: {track.Title}", 2400);
    }

    public void InsertNext(MusicTrack track)
    {
        if (track == null || track.IsHidden) return;
        _playback.Engine.InsertNext(track);
        SyncQueueFromEngine();
        _showStatus?.Invoke($"Playing next: {track.Title}", 2400);
    }

    public void RemoveFromQueue(int index)
    {
        _playback.Engine.RemoveFromQueue(index);
        SyncQueueFromEngine();
    }

    public void ClearQueue()
    {
        _playback.Engine.ClearQueue();
        SyncQueueFromEngine();
    }

    public void ReorderQueueItem(MusicTrack track, int newIndex)
    {
        if (track is null || newIndex < 0 || newIndex >= _playback.Engine.Queue.Count) return;

        var engineQueue = _playback.Engine.Queue;
        int oldIndex = -1;
        for (int i = 0; i < engineQueue.Count; i++)
        {
            if (ReferenceEquals(engineQueue[i], track))
            {
                oldIndex = i;
                break;
            }
        }
        if (oldIndex < 0)
        {
            for (int i = 0; i < engineQueue.Count; i++)
            {
                if (string.Equals(engineQueue[i].FilePath, track.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    oldIndex = i;
                    break;
                }
            }
        }

        // The WinUI ListView may have already moved the observable queue item.
        // In that case PlayerQueue_CollectionChanged has applied the same move
        // to the engine before DragItemsCompleted arrives.
        if (oldIndex < 0 || oldIndex == newIndex) return;
        if (_playback.Engine.MoveQueueItem(oldIndex, newIndex)) SyncQueueFromEngine();
    }

    public void SyncQueueFromEngine()
    {
        var snapshot = _playback.Engine.Queue.ToList();
        _dispatcher.Enqueue(() => Queue.ReplaceAll(snapshot));
    }

    partial void OnVolumeChanged(float value)
    {
        _playback.Engine.Volume = Math.Clamp(value, 0f, 1f);
    }

    partial void OnPlaybackSpeedChanged(float value)
    {
        _playback.Engine.Speed = Math.Clamp(value, 0.25f, 3.0f);
        if (_settings is not null) _settings.Speed = Math.Clamp(value, 0.5f, 2.0f);
    }

    partial void OnPitchChanged(float value)
    {
        value = Math.Clamp(value, -12f, 12f);
        _playback.Engine.Pitch = value;
        if (_settings is not null) _settings.Pitch = value;
    }

    [RelayCommand]
    public void ResetSpeedPitch()
    {
        PlaybackSpeed = 1.0f;
        Pitch = 0f;
        _showStatus?.Invoke("Speed & Pitch reset to 1.0x", 1600);
    }

    private void OnEngineTrackChanged(object? sender, MusicTrack track)
    {
        _dispatcher.Enqueue(() =>
        {
            CurrentTrack = track;
            CurrentTrackTitle = string.IsNullOrWhiteSpace(track.Title)
                ? Path.GetFileNameWithoutExtension(track.FilePath)
                : track.Title;
            CurrentTrackArtist = string.IsNullOrWhiteSpace(track.Artist)
                ? "Unknown Artist"
                : track.Artist;
            CurrentTrackAlbum = track.Album ?? string.Empty;
            IsCurrentFavorite = track.IsFavorite;
            DurationSeconds = Math.Max(1, _playback.Engine.Duration.TotalSeconds);
            DurationText = FormatTime(_playback.Engine.Duration);
            IsPlaying = _playback.Engine.IsPlaying;
            SyncQueueFromEngine();
            TrackChanged?.Invoke(this, track);
            _ = LoadLyricsForTrackAsync(track);
        });
    }

    private async Task LoadLyricsForTrackAsync(MusicTrack track)
    {
        _lyricsCts?.Cancel();
        _lyricsCts?.Dispose();
        _lyricsCts = new CancellationTokenSource();
        var token = _lyricsCts.Token;

        try
        {
            var parser = await LyricParser.FindLyricForTrackAsync(track.FilePath, token).ConfigureAwait(false);
            if (token.IsCancellationRequested) return;

            var lines = parser?.Lines ?? new List<LyricLine>();
            _dispatcher.Enqueue(() =>
            {
                if (token.IsCancellationRequested) return;
                Lyrics.ReplaceAll(lines);
                HasLyrics = lines.Count > 0;
                CurrentLyricIndex = -1;
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            _dispatcher.Enqueue(() =>
            {
                Lyrics.Clear();
                HasLyrics = false;
                CurrentLyricIndex = -1;
            });
        }
    }

    private void UpdatePositionFromEngine()
    {
        if (_isUserSeeking) return;
        var engine = _playback.Engine;
        var pos = engine.Position;
        var dur = engine.Duration;
        if (dur.TotalSeconds > 0)
        {
            DurationSeconds = dur.TotalSeconds;
            DurationText = FormatTime(dur);
        }
        PositionSeconds = Math.Min(pos.TotalSeconds, DurationSeconds);
        PositionText = FormatTime(pos);
        IsPlaying = engine.IsPlaying;

        if (Lyrics.Count > 0)
        {
            UpdateActiveLyric(pos);
        }
    }

    /// <summary>Lyrics sync offset in seconds (positive delays the lyrics).
    /// Set from the host's settings so the active-line calculation honors it.</summary>
    public double LyricsOffsetSeconds { get; set; }

    private void UpdateActiveLyric(TimeSpan position)
    {
        // Same sign convention as WPF: a positive offset delays the lyrics.
        if (LyricsOffsetSeconds != 0)
            position -= TimeSpan.FromSeconds(LyricsOffsetSeconds);
        int found = -1;
        for (int i = 0; i < Lyrics.Count; i++)
        {
            if (Lyrics[i].Time <= position)
                found = i;
            else
                break;
        }
        if (found != CurrentLyricIndex)
        {
            if (CurrentLyricIndex >= 0 && CurrentLyricIndex < Lyrics.Count)
                Lyrics[CurrentLyricIndex].IsCurrent = false;
            if (found >= 0 && found < Lyrics.Count)
                Lyrics[found].IsCurrent = true;
            CurrentLyricIndex = found;
        }
    }

    public static string FormatTime(TimeSpan ts)
        => ts.TotalHours >= 1
            ? ts.ToString(@"h\:mm\:ss")
            : ts.ToString(@"m\:ss");

    public void Dispose()
    {
        _positionTimer.Stop();
        _positionTimer.Dispose();
    }
}
