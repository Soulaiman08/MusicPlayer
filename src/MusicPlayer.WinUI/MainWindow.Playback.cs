using System.ComponentModel;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MusicPlayer.WinUI.Controls;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using MusicPlayer.DSP;
using MusicPlayer.ImageLoading;
using MusicPlayer.Models;
using MusicPlayer.ViewModels;
using MusicPlayer.WinUI.Images;
using Windows.Foundation;

namespace MusicPlayer.WinUI;

public sealed partial class MainWindow
{
    private bool _syncingPlaybackControls;
    private bool _playerReady;
    private bool _seeking;
    private float _lastNonZeroVolume = 0.5f;
    private long _playbackArtworkGeneration;
    private PlayMode _repeatMode = PlayMode.LoopAll;

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_uiDispatcher.HasThreadAccess) UpdatePlaybackControls(e.PropertyName);
        else _uiDispatcher.TryEnqueue(() => UpdatePlaybackControls(e.PropertyName));
    }

    private void UpdatePlaybackControls(string? propertyName = null)
    {
        if (PlaybackSeekSlider is null) return;
        _syncingPlaybackControls = true;
        try
        {
            if (propertyName is null or nameof(PlayerViewModel.IsPlaying))
            {
                BottomPlayerSurface.SetPlayingState(_player.IsPlaying);
            }
            if (propertyName is null or nameof(PlayerViewModel.IsCurrentFavorite))
            {
                BottomPlayerSurface.SetFavoriteState(_player.IsCurrentFavorite);
                ToolTipService.SetToolTip(FavoritePlaybackButton, _player.IsCurrentFavorite ? "Remove from favorites" : "Add to favorites");
            }
            if (propertyName is null or nameof(PlayerViewModel.Volume) or nameof(PlayerViewModel.IsMuted))
            {
                double normalizedVolume = Math.Clamp(_player.Volume, 0, 1);
                PlaybackVolumeSlider.Value = normalizedVolume * 100;
                BottomPlayerSurface.SetVolumeState(normalizedVolume, _player.IsMuted);
                _settingsService.Volume = (float)normalizedVolume;
                if (normalizedVolume > 0.001)
                {
                    _lastNonZeroVolume = (float)normalizedVolume;
                    _navigation.Database.SetSetting("pref_volume_last_nonzero", _lastNonZeroVolume.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            }
            if (propertyName is null or nameof(PlayerViewModel.PlaybackSpeed) or nameof(PlayerViewModel.Pitch))
            {
                BottomPlayerSurface.SetSpeedPitchState(_player.PlaybackSpeed, _player.Pitch);
            }
            if (propertyName is null or nameof(PlayerViewModel.PlayMode))
            {
                BottomPlayerSurface.UpdatePlayMode(_audioEngine.PlayMode);
            }
            if (propertyName is null or nameof(PlayerViewModel.PositionSeconds) or nameof(PlayerViewModel.DurationSeconds) or nameof(PlayerViewModel.PositionText) or nameof(PlayerViewModel.DurationText))
            {
                PlaybackSeekSlider.Maximum = Math.Max(1, _player.DurationSeconds);
                if (!_seeking)
                {
                    PlaybackSeekSlider.Value = Math.Clamp(_player.PositionSeconds, 0, PlaybackSeekSlider.Maximum);
                    PlaybackPositionText.Text = _player.PositionText;
                }
                PlaybackDurationText.Text = _player.DurationText;
                NowPlayingSurface?.SyncPlaybackProgress(
                    _player.PositionSeconds,
                    _player.DurationSeconds,
                    _player.PositionText,
                    _player.DurationText);
            }
        }
        finally { _syncingPlaybackControls = false; }
    }

    private void OnPlayerTrackChanged(object? sender, MusicTrack track)
    {
        UpdatePlaybackControls();
        _windowsIntegration.UpdateTrackInfo(track);
        _windowsIntegration.RefreshTimeline();
        _ = LoadPlaybackArtworkAsync(track, Interlocked.Increment(ref _playbackArtworkGeneration));
    }

    private async Task LoadPlaybackArtworkAsync(MusicTrack track, long generation)
    {
        try
        {
            PlaybackArtwork.Source = null; // never show previous track artwork while this track resolves
            NowPlayingSurface?.SetArtwork(null);
            var image = await _images.GetAlbumArtAsync(track, track.FilePath, ImageQuality.Large, ImagePriority.Visible, decodePixelWidth: 320);
            if (generation != Interlocked.Read(ref _playbackArtworkGeneration)) return;
            await RunOnUiAsync(() =>
            {
                if (generation != _playbackArtworkGeneration) return;
                PlaybackArtwork.Source = image;
                NowPlayingSurface?.SetArtwork(image);
            });
        }
        catch { }
    }

    private void OnPlaybackStarted(object? sender, EventArgs e) => _uiDispatcher.TryEnqueue(() => { UpdatePlaybackControls(); _windowsIntegration.ReportPlaying(); });
    private void OnPlaybackPaused(object? sender, EventArgs e) => _uiDispatcher.TryEnqueue(() => { UpdatePlaybackControls(); _windowsIntegration.ReportPaused(); });
    private void OnPlaybackStopped(object? sender, EventArgs e) => _uiDispatcher.TryEnqueue(() => { UpdatePlaybackControls(); _windowsIntegration.ReportStopped(); });
    private void OnPlaybackPositionChanged(object? sender, TimeSpan e) => _uiDispatcher.TryEnqueue(_windowsIntegration.ReportPositionTick);

    private void PlaybackFavorite_Click(object sender, RoutedEventArgs e) => _player.ToggleFavorite();
    private void PlaybackMode_Click(object sender, RoutedEventArgs e)
    {
        var next = _audioEngine.PlayMode switch
        {
            PlayMode.Order => PlayMode.LoopAll,
            PlayMode.LoopAll => PlayMode.Single,
            PlayMode.Single => PlayMode.Shuffle,
            _ => PlayMode.Order
        };
        _audioEngine.ShuffleEnabled = next == PlayMode.Shuffle;
        _audioEngine.PlayMode = next;
        if (next != PlayMode.Shuffle) _repeatMode = next;
        _player.PlayMode = _audioEngine.PlayMode;
        _player.PlayModeLabel = _audioEngine.PlayMode.ToString();
        _navigation.Database.SetSetting("pref_shuffle", (_audioEngine.PlayMode == PlayMode.Shuffle).ToString());
        _navigation.Database.SetSetting("pref_repeat", ((int)_repeatMode).ToString());
    }
    private void PreviousPlayback_Click(object sender, RoutedEventArgs e) => _player.Previous();
    private void PlayPause_Click(object sender, RoutedEventArgs e) => _player.PlayPause();
    private void NextPlayback_Click(object sender, RoutedEventArgs e) => _player.Next();
    private void RepeatPlayback_Click(object sender, RoutedEventArgs e)
    {
        _repeatMode = _repeatMode switch { PlayMode.Order => PlayMode.LoopAll, PlayMode.LoopAll => PlayMode.Single, _ => PlayMode.Order };
        if (!_audioEngine.ShuffleEnabled) _audioEngine.PlayMode = _repeatMode;
        _player.PlayMode = _audioEngine.PlayMode;
        _player.PlayModeLabel = _audioEngine.PlayMode.ToString();
        _navigation.Database.SetSetting("pref_repeat", ((int)_repeatMode).ToString());
        UpdatePlaybackControls();
    }
    private void PlaybackSeek_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _seeking = true;
        _player.BeginSeek();
    }
    private void PlaybackSeek_PointerReleased(object sender, PointerRoutedEventArgs e) => CommitPlaybackSeek();
    private void PlaybackSeek_PointerCaptureLost(object sender, PointerRoutedEventArgs e) { if (_seeking) CommitPlaybackSeek(); }
    private void CommitPlaybackSeek()
    {
        if (!_seeking) return;
        _seeking = false;
        _player.CommitSeek(PlaybackSeekSlider.Value);
        UpdatePlaybackControls();
        _windowsIntegration.RefreshTimeline();
    }
    private void MutePlayback_Click(object sender, RoutedEventArgs e) => TogglePlaybackMute();

    private void TogglePlaybackMute()
    {
        if (_player.IsMuted || _player.Volume <= 0.001f)
        {
            float restoreVolume = _lastNonZeroVolume > 0.001f ? _lastNonZeroVolume : 0.5f;
            _player.IsMuted = false;
            _player.Volume = restoreVolume;
        }
        else
        {
            _lastNonZeroVolume = Math.Clamp(_player.Volume, 0.01f, 1f);
            _navigation.Database.SetSetting("pref_volume_last_nonzero", _lastNonZeroVolume.ToString(System.Globalization.CultureInfo.InvariantCulture));
            _player.Volume = 0;
            _player.IsMuted = true;
        }
        _settingsService.Volume = Math.Clamp(_player.Volume, 0, 1);
        UpdatePlaybackControls(nameof(PlayerViewModel.Volume));
    }
    private void NavigatePlaylists_Click(object sender, RoutedEventArgs e) => _ = ShowPlaylistsPopupAsync();
    private void PlaybackVolume_Changed(object sender, RangeBaseValueChangedEventArgs e)
    {
        // XAML can raise ValueChanged while InitializeComponent is applying the
        // initial Slider.Value, before MainWindow has constructed the player.
        if (_syncingPlaybackControls || !_playerReady) return;
        var normalizedVolume = (float)Math.Clamp(e.NewValue / 100d, 0, 1);
        _player.Volume = normalizedVolume;
        _player.IsMuted = normalizedVolume <= 0.001f;
        _settingsService.Volume = normalizedVolume;
        if (normalizedVolume > 0.001f)
        {
            _lastNonZeroVolume = normalizedVolume;
            _navigation.Database.SetSetting("pref_volume_last_nonzero", normalizedVolume.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    private async void QueuePlayback_Click(object sender, RoutedEventArgs e)
    {
        var list = new ListView
        {
            ItemsSource = _player.Queue,
            SelectionMode = ListViewSelectionMode.Single,
            IsItemClickEnabled = false,
            CanDragItems = true,
            CanReorderItems = true,
            ReorderMode = ListViewReorderMode.Enabled,
            AllowDrop = true,
            MaxHeight = 460,
            MinWidth = 360,
            ItemContainerTransitions = new Microsoft.UI.Xaml.Media.Animation.TransitionCollection(),
            ItemsPanel = (ItemsPanelTemplate)RootGrid.Resources["VirtualizedTrackItemsPanel"]
        };
        list.DragItemsStarting += (_, args) =>
        {
            if (args.Items.FirstOrDefault() is not MusicTrack track) return;
            args.Data.Properties["MusicTrackPath"] = track.FilePath;
            args.Data.RequestedOperation = DataPackageOperation.Move;
        };
        list.DragItemsCompleted += (_, args) =>
        {
            if (args.Items.Count == 0) return;
            foreach (var track in args.Items.OfType<MusicTrack>())
            {
                int newIndex = _player.Queue.IndexOf(track);
                if (newIndex >= 0) _player.ReorderQueueItem(track, newIndex);
            }
        };
        list.DragOver += (_, args) =>
        {
            args.AcceptedOperation = DataPackageOperation.Move;
        };
        list.ContainerContentChanging += (_sender, args) =>
        {
            if (args.ItemContainer is ListViewItem recycledRow)
            {
                if (FindDescendants<Image>(recycledRow).FirstOrDefault(image => image.Name == "QueueArtwork") is { } recycledArtwork)
                    recycledArtwork.Source = null;
            }
            if (args.InRecycleQueue || args.ItemContainer is not ListViewItem row) return;

            if (args.Item is MusicTrack queuedTrack
                && FindDescendants<Image>(row).FirstOrDefault(image => image.Name == "QueueArtwork") is { } artworkImage)
            {
                artworkImage.Source = null;
                string requestedPath = queuedTrack.FilePath;
                if (!string.IsNullOrWhiteSpace(requestedPath) && File.Exists(requestedPath))
                    _ = LoadQueueArtworkAsync(list, row, queuedTrack, artworkImage, requestedPath);
            }

            row.AllowDrop = true;
            if (row.Tag as string == "queue-drop-target") return;
            row.Tag = "queue-drop-target";
            row.DragOver += (_, dragArgs) => dragArgs.AcceptedOperation = DataPackageOperation.Move;
            row.Drop += (_, dragArgs) => ReorderQueueFromDrop(list, row, dragArgs);
        };
        list.Drop += (_, args) =>
        {
            Point dropPoint = args.GetPosition(list);
            ListViewItem? target = null;
            for (int i = 0; i < list.Items.Count; i++)
            {
                if (list.ContainerFromIndex(i) is not ListViewItem container) continue;
                Point origin = container.TransformToVisual(list).TransformPoint(new Point(0, 0));
                if (dropPoint.Y < origin.Y + container.ActualHeight / 2)
                {
                    target = container;
                    break;
                }
            }
            target ??= list.ContainerFromIndex(list.Items.Count - 1) as ListViewItem;
            if (target is not null) ReorderQueueFromDrop(list, target, args);
        };
        list.ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <Grid Padding="10,7" ColumnSpacing="12">
                <Grid.ColumnDefinitions><ColumnDefinition Width="48"/><ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/></Grid.ColumnDefinitions>
                <Grid Width="48" Height="48" Background="{ThemeResource AccentBrush}" CornerRadius="6">
                  <TextBlock Text="♫" FontSize="25" Foreground="White" HorizontalAlignment="Center" VerticalAlignment="Center"/>
                  <Image x:Name="QueueArtwork" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" Stretch="Fill" HorizontalAlignment="Stretch" VerticalAlignment="Stretch"/>
                </Grid>
                <StackPanel Grid.Column="1">
                  <TextBlock Text="{Binding Title}" FontWeight="SemiBold" TextTrimming="CharacterEllipsis"/>
                  <TextBlock Text="{Binding Artist}" FontSize="12" Opacity="0.7" TextTrimming="CharacterEllipsis"/>
                </StackPanel>
                <FontIcon Grid.Column="2" Glyph="&#xE74D;" FontFamily="Segoe MDL2 Assets" Opacity="0.45" VerticalAlignment="Center"/>
              </Grid>
            </DataTemplate>
            """);
        var dialog = new ContentDialog { Title = $"Up next · {_player.Queue.Count}", Content = list, PrimaryButtonText = "Remove selected", SecondaryButtonText = "Clear queue", CloseButtonText = "Done", XamlRoot = RootGrid.XamlRoot };
        list.DoubleTapped += (_, _) => { if (list.SelectedItem is MusicTrack track) { _player.PlayTrack(track, _player.Queue.ToList()); dialog.Hide(); } };
        dialog.PrimaryButtonClick += (_, _) => { if (list.SelectedIndex >= 0) _player.RemoveFromQueue(list.SelectedIndex); };
        dialog.SecondaryButtonClick += (_, _) => _player.ClearQueue();
        var showOperation = dialog.ShowAsync();
        PlayTrackRowListEntrance(list); // fresh standalone Queue list; replay every time it opens
        await showOperation;
    }

    private async Task LoadQueueArtworkAsync(ListView list, ListViewItem row, MusicTrack track, Image image, string requestedPath)
    {
        try
        {
            var bitmap = await _images.GetAlbumArtAsync(
                track,
                requestedPath,
                ImageQuality.Thumbnail,
                ImagePriority.Visible,
                decodePixelWidth: 64,
                useFallback: false,
                embeddedOnly: true);
            if (bitmap is null) return;

            bool stillBoundToSameFile = list.ItemFromContainer(row) is MusicTrack current
                && string.Equals(current.FilePath, requestedPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(track.FilePath, requestedPath, StringComparison.OrdinalIgnoreCase)
                && ReferenceEquals(image, FindDescendants<Image>(row).FirstOrDefault(candidate => candidate.Name == "QueueArtwork"));
            if (stillBoundToSameFile) image.Source = bitmap;
        }
        catch { /* leave the clean music-note fallback visible */ }
    }

    private void ReorderQueueFromDrop(ListView list, ListViewItem target, DragEventArgs args)
    {
        if (!args.DataView.Properties.TryGetValue("MusicTrackPath", out var value) || value is not string path)
            return;

        int oldIndex = -1;
        MusicTrack? draggedTrack = null;
        for (int i = 0; i < _player.Queue.Count; i++)
        {
            if (!string.Equals(_player.Queue[i].FilePath, path, StringComparison.OrdinalIgnoreCase)) continue;
            oldIndex = i;
            draggedTrack = _player.Queue[i];
            break;
        }

        int targetIndex = list.IndexFromContainer(target);
        if (draggedTrack is null || oldIndex < 0 || targetIndex < 0) return;

        Point point = args.GetPosition(target);
        int destination = targetIndex + (point.Y >= target.ActualHeight / 2 ? 1 : 0);
        if (oldIndex < destination) destination--;
        destination = Math.Clamp(destination, 0, _player.Queue.Count - 1);
        if (oldIndex != destination) _player.ReorderQueueItem(draggedTrack, destination);
        args.AcceptedOperation = DataPackageOperation.Move;
        args.Handled = true;
    }

    private void NowPlaying_Tapped(object sender, TappedRoutedEventArgs e) => ToggleNowPlaying();
    private void NowPlaying_Click(object sender, RoutedEventArgs e) => ToggleNowPlaying();
    private void ToggleNowPlaying()
    {
        NowPlayingSurface.Toggle();
    }

    private void Equalizer_Click(object sender, RoutedEventArgs e)
    {
        EnsureModalOverlayHost();
        ModalOverlayHost.ShowEqualizer();
    }

    private void SpeedPitch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement anchor)
        {
            EnsureModalOverlayHost();
            ModalOverlayHost.ShowSpeedPitch(anchor);
        }
    }

    private void SoundEffects_Click(object sender, RoutedEventArgs e)
    {
        EnsureModalOverlayHost();
        ModalOverlayHost.ShowSoundEffects();
    }

    private void PlayerQueue_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Move || e.OldStartingIndex < 0 || e.NewStartingIndex < 0) return;
        if (!_audioEngine.MoveQueueItem(e.OldStartingIndex, e.NewStartingIndex))
        {
            _player.SyncQueueFromEngine();
            return;
        }
        _player.SyncQueueFromEngine();
    }
}
