using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MusicPlayer.ImageLoading;
using MusicPlayer.Models;
using MusicPlayer.WinUI.Navigation;
using Windows.ApplicationModel.DataTransfer;

namespace MusicPlayer.WinUI;

public sealed partial class MainWindow
{
    private async void HandleRelatedLyricsAction(string action, string query)
    {
        switch (action)
        {
            case "edit":
                EnsureModalOverlayHost();
                ModalOverlayHost.ShowLyricsEditor(_player.CurrentTrack);
                break;
            case "online":
                ModalOverlayHost?.Close();
                try
                {
                    string search = Uri.EscapeDataString(string.IsNullOrWhiteSpace(query) ? "lyrics" : $"{query} lyrics");
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo($"https://www.google.com/search?q={search}") { UseShellExecute = true });
                }
                catch (Exception ex) { await Dialogs.ShowMessageAsync("Search lyrics", ex.Message); }
                break;
            case "local":
                ModalOverlayHost?.Close();
                string? path = await Dialogs.PickFileAsync("Open lyrics", "LRC lyrics", ".lrc");
                if (!string.IsNullOrWhiteSpace(path))
                {
                    EnsureModalOverlayHost();
                    ModalOverlayHost?.LoadLyricsFile(path);
                }
                break;
        }
    }

    private async void HandleTrackRowAction(MusicTrack track, string action)
    {
        // Hidden items never play/enqueue/etc. — Restore is the only action.
        if (track.IsHidden && !string.Equals(action, "Restore", StringComparison.Ordinal))
            return;

        switch (action)
        {
            case "Restore":
                await _shell.Library.UnhideTrackAsync(track);
                await RefreshCurrentRouteInPlaceAsync();
                break;
            case "Play":
                PlayTrackFromPlaylist(track);
                break;
            case "RemoveFromPlaylist":
                await RemoveTrackFromCurrentPlaylistAsync(track);
                break;
            case "Favorite":
                _player.ToggleFavoriteForTrack(track);
                break;
            case "Info":
                await ShowTrackInfoAsync(track);
                break;
            case "Play next":
                _player.InsertNext(track);
                break;
            case "Add to":
                await AddTrackToPlaylistAsync(track);
                break;
            case "Enqueue":
                _player.AddToQueue(track);
                break;
            case "Hide":
                HideTrack(track);
                break;
            case "Ringtone":
                await Dialogs.ShowMessageAsync("Ringtone", "Ringtone cutter coming soon.");
                break;
            case "Trim":
                await Dialogs.ShowMessageAsync("Trim", "Audio trim coming soon.");
                break;
            case "Artwork":
                await Dialogs.ShowMessageAsync("Artwork", "Artwork editing coming soon.");
                break;
            case "Share":
                await ShareTrackAsync(track);
                break;
            case "Delete":
                if (await ConfirmDeleteAsync(track))
                    await Dialogs.ShowMessageAsync("Delete", "Delete functionality coming soon.");
                break;
        }
    }

    private async void HandleMoreAction(MusicTrack track, string action)
    {
        switch (action)
        {
            case "Favorite":
                _player.ToggleFavoriteForTrack(track);
                break;
            case "Add to":
                await AddTrackToPlaylistAsync(track);
                break;
            case "Artist":
                if (!string.IsNullOrWhiteSpace(track.Artist))
                {
                    // Pre-decode the full-res artist image NOW, while the
                    // FullPlayer slide-down runs; deduped/cached by the image
                    // service single-flight, so the detail page hits cache.
                    _ = _images.GetArtistImageAsync(track.Artist, ImageQuality.Large, ImagePriority.Visible, decodePixelWidth: 320);
                    _pendingFullPlayerDetailEntrance = true;
                    NowPlayingSurface?.Close();
                    await NavigateAsync(new NavigationState("artist_detail", Key: track.Artist));
                }
                break;
            case "Album":
                if (!string.IsNullOrWhiteSpace(track.Album))
                {
                    // Warm the decode pipeline with this track's cover now;
                    // the detail page still loads its canonical album cover.
                    _ = _images.GetAlbumArtAsync(track, track.FilePath, ImageQuality.Large, ImagePriority.Visible, decodePixelWidth: 320);
                    _pendingFullPlayerDetailEntrance = true;
                    NowPlayingSurface?.Close();
                    await NavigateAsync(new NavigationState("album_detail", Key: track.Album, Label: track.Artist));
                }
                break;
            case "Artwork":
                await Dialogs.ShowMessageAsync("Artwork", "Artwork editing coming soon.");
                break;
            case "Timer":
                NowPlayingSurface?.Close();
                await NavigateAsync(new NavigationState("sleep_timer"));
                break;
            case "Ringtone":
                await Dialogs.ShowMessageAsync("Ringtone", "Ringtone cutter coming soon.");
                break;
            case "Hide":
                NowPlayingSurface?.Close();
                HideTrack(track);
                break;
            case "Delete":
                if (await ConfirmDeleteAsync(track))
                    await Dialogs.ShowMessageAsync("Delete", "Delete functionality coming soon.");
                break;
            case "Share":
                await ShareTrackAsync(track);
                break;
            case "Info":
                await ShowTrackInfoAsync(track);
                break;
        }
    }


    private void PlayTrackFromPlaylist(MusicTrack track)
    {
        var context = _currentRoute.Page == "playlist_detail" && _currentRoute.Id > 0
            ? _navigation.Database.GetPlaylistTracks(_currentRoute.Id)
            : null;
        _player.PlayTrack(track, context is { Count: > 0 } ? context : new List<MusicTrack> { track });
    }

    private async Task RemoveTrackFromCurrentPlaylistAsync(MusicTrack track)
    {
        if (_currentRoute.Page != "playlist_detail" || _currentRoute.Id <= 0) return;
        _navigation.Database.RemoveTrackFromPlaylist(_currentRoute.Id, track.Id);
        _navigation.InvalidatePlaylistCache();
        InvalidatePlaylistRouteViews();
        _shell.ShowStatusBar($"Removed '{track.Title}' from playlist", 2400);
        await RenderRouteAsync(_currentRoute, pushHistory: false);
    }

    private async Task AddTrackToPlaylistAsync(MusicTrack track)
    {
        var playlists = _navigation.Database.GetAllPlaylists();
        if (playlists.Count == 0)
        {
            await Dialogs.ShowMessageAsync("Add to playlist", "Create a playlist first.");
            return;
        }

        var picker = new ComboBox { ItemsSource = playlists, DisplayMemberPath = "Name", SelectedIndex = 0, MinWidth = 280 };
        var dialog = new ContentDialog
        {
            Title = "Add to playlist",
            Content = picker,
            PrimaryButtonText = "Add",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && picker.SelectedItem is MusicPlayer.Models.Playlist selected)
        {
            int position = _navigation.Database.GetPlaylistTracks(selected.Id).Count;
            _navigation.Database.AddTrackToPlaylist(selected.Id, track.Id, position);
            _navigation.InvalidatePlaylistCache();
            _shell.ShowStatusBar($"Added '{track.Title}' to '{selected.Name}'", 2400);
            InvalidatePlaylistRouteViews();
            await RenderRouteAsync(_currentRoute, pushHistory: false);
        }
    }

    private async Task ShareTrackAsync(MusicTrack track)
    {
        var package = new DataPackage();
        package.SetText($"{track.Title} - {track.Artist}");
        Clipboard.SetContent(package);
        await Dialogs.ShowMessageAsync("Share", "Track info copied to clipboard.");
    }

    private Task ShowTrackInfoAsync(MusicTrack track)
        => Dialogs.ShowMessageAsync("Track Info", $"Title: {track.Title}\nArtist: {track.Artist}\nAlbum: {track.Album}\nDuration: {track.DurationFormatted}\nPath: {track.FilePath}");

    private async Task<bool> ConfirmDeleteAsync(MusicTrack track)
    {
        var dialog = new ContentDialog
        {
            Title = "Confirm Delete",
            Content = $"Delete \"{track.Title}\"?",
            PrimaryButtonText = "Yes",
            CloseButtonText = "No",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = RootGrid.XamlRoot
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async void HideTrack(MusicTrack track)
    {
        // Hardened Core path: canonical resolve by Id, persist, remove from
        // queue by Id, pause if current, refresh collections/counts, and
        // show the "Hidden successfully" toast with the Hidden files action.
        await _shell.Library.HideTrackAsync(track);
        await RefreshVisibleLibraryAsync();
    }

    private async Task RefreshVisibleLibraryAsync()
    {
        // In-place refresh of the current route only: no full tab rebuild,
        // no loading placeholder, no page flash.
        try
        {
            await RefreshCurrentRouteInPlaceAsync();
        }
        catch (Exception ex)
        {
            await Dialogs.ShowMessageAsync("Hidden Files", ex.Message);
        }
    }
}
