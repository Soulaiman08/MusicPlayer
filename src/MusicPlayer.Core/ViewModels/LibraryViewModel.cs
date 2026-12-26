using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicPlayer.Abstractions;
using MusicPlayer.Database;
using MusicPlayer.Library;
using MusicPlayer.Models;
using MusicPlayer.Services;
using MusicPlayer.Utilities;

namespace MusicPlayer.ViewModels;

/// <summary>
/// Platform-agnostic Library ViewModel managing tracks, artists, albums, genres,
/// folders, playlists, counts, search, and canonical sorting.
/// </summary>
public partial class LibraryViewModel : ViewModelBase
{
    private readonly DatabaseService _db;
    private readonly MusicScanner _scanner;
    private readonly IUiDispatcher _dispatcher;
    private readonly IDialogFilePicker _dialogPicker;
    private readonly PlaybackService? _playback;
    private readonly Action<string, int>? _showStatus;
    private readonly Action<string>? _showHiddenSuccess;

    [ObservableProperty] private int _allSongsCount;
    [ObservableProperty] private int _foldersCount;
    [ObservableProperty] private int _favoritesCount;
    [ObservableProperty] private int _recentPlaysCount;
    [ObservableProperty] private int _recentAddsCount;
    [ObservableProperty] private int _mostPlayedCount;
    [ObservableProperty] private int _playlistCount;

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private bool _isSearchActive;
    [ObservableProperty] private string _librarySortOrder = "title";
    [ObservableProperty] private bool _isLibrarySortDescending;
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private string _activeSectionTitle = "All Songs";
    [ObservableProperty] private string _activeSectionSubtitle = string.Empty;
    [ObservableProperty] private PlaylistViewModel? _selectedPlaylist;
    [ObservableProperty] private string _detailBreadcrumbParent = string.Empty;
    [ObservableProperty] private string _detailHeroTitle = string.Empty;
    [ObservableProperty] private string _detailHeroSubtitle = string.Empty;
    [ObservableProperty] private string _detailHeroKind = "Album";
    [ObservableProperty] private MusicTrack? _detailHeroTrack;
    [ObservableProperty] private string _detailHeroArtistName = string.Empty;

    public BulkObservableCollection<MusicTrack> Tracks { get; } = new();
    public BulkObservableCollection<MusicTrack> DetailAlbums { get; } = new();
    public BulkObservableCollection<MusicTrack> ActiveTracks { get; } = new();
    public BulkObservableCollection<MusicTrack> Artists { get; } = new();
    public BulkObservableCollection<MusicTrack> Albums { get; } = new();
    public BulkObservableCollection<MusicTrack> Genres { get; } = new();
    public BulkObservableCollection<FolderItem> Folders { get; } = new();
    public BulkObservableCollection<PlaylistViewModel> Playlists { get; } = new();
    public BulkObservableCollection<MusicTrack> FavoriteTracks { get; } = new();
    public BulkObservableCollection<MusicTrack> RecentPlayTracks { get; } = new();
    public BulkObservableCollection<MusicTrack> RecentAddTracks { get; } = new();
    public BulkObservableCollection<MusicTrack> MostPlayedTracks { get; } = new();
    public BulkObservableCollection<MusicTrack> SearchResults { get; } = new();
    public BulkObservableCollection<ManagedMusicFolder> ManagedFolders { get; } = new();
    public BulkObservableCollection<HiddenFolder> HiddenFolders { get; } = new();
    public BulkObservableCollection<MusicTrack> HiddenTracks { get; } = new();

    public LibraryViewModel(
        DatabaseService db,
        MusicScanner scanner,
        IUiDispatcher dispatcher,
        IDialogFilePicker dialogPicker,
        Action<string, int>? showStatus = null,
        PlaybackService? playback = null,
        Action<string>? showHiddenSuccess = null)
    {
        _db = db;
        _scanner = scanner;
        _dispatcher = dispatcher;
        _dialogPicker = dialogPicker;
        _showStatus = showStatus;
        _playback = playback;
        _showHiddenSuccess = showHiddenSuccess;
    }

    public async Task RefreshCountsAndHomeAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var counts = _db.GetAllCounts();
            var playlistCounts = _db.GetAllPlaylistTrackCounts();
            var playlists = _db.GetAllPlaylists();
            return (counts, playlistCounts, playlists);
        }, cancellationToken);

        _dispatcher.Enqueue(() =>
        {
            AllSongsCount = snapshot.counts.TrackCount;
            FoldersCount = snapshot.counts.FolderCount;
            FavoritesCount = snapshot.counts.FavoriteCount;
            RecentPlaysCount = snapshot.counts.RecentPlayCount;
            RecentAddsCount = snapshot.counts.RecentAddCount;
            MostPlayedCount = snapshot.counts.MostPlayedCount;
            PlaylistCount = snapshot.playlists.Count;

            var vms = snapshot.playlists.Select(p =>
            {
                snapshot.playlistCounts.TryGetValue(p.Id, out int count);
                return new PlaylistViewModel(p) { TrackCount = count };
            }).ToList();
            Playlists.ReplaceAll(vms);
        });
    }

    public async Task LoadAllTracksAsync(CancellationToken cancellationToken = default)
    {
        var items = await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var all = _db.GetManagedFolderTracks();
            if (all.Count == 0) all = _db.GetAllTracks();
            return LibrarySortHelper.SortItems(all, LibrarySortCollection.Tracks, LibrarySortOrder, IsLibrarySortDescending);
        }, cancellationToken);

        _dispatcher.Enqueue(() =>
        {
            Tracks.ReplaceAll(items);
            if (ActiveSectionTitle == "All Songs")
            {
                ActiveTracks.ReplaceAll(items);
                ActiveSectionSubtitle = $"{items.Count} tracks";
            }
        });
    }

    public async Task LoadSectionAsync(string section, CancellationToken cancellationToken = default)
    {
        switch (section)
        {
            case "Home":
                await RefreshCountsAndHomeAsync(cancellationToken);
                break;

            case "All Songs":
            {
                var items = await Task.Run(() =>
                {
                    var all = _db.GetManagedFolderTracks();
                    if (all.Count == 0) all = _db.GetAllTracks();
                    return LibrarySortHelper.SortItems(all, LibrarySortCollection.Tracks, LibrarySortOrder, IsLibrarySortDescending);
                }, cancellationToken);
                _dispatcher.Enqueue(() =>
                {
                    Tracks.ReplaceAll(items);
                    ActiveSectionTitle = "All Songs";
                    ActiveSectionSubtitle = $"{items.Count} tracks";
                    ActiveTracks.ReplaceAll(items);
                });
                break;
            }

            case "Favorites":
            {
                var items = await Task.Run(() => _db.GetFavoriteTracks(), cancellationToken);
                _dispatcher.Enqueue(() =>
                {
                    FavoriteTracks.ReplaceAll(items);
                    ActiveSectionTitle = "Favorites";
                    ActiveSectionSubtitle = $"{items.Count} favorites";
                    ActiveTracks.ReplaceAll(items);
                });
                break;
            }

            case "Recent Plays":
            {
                var items = await Task.Run(() => _db.GetRecentPlay(100), cancellationToken);
                _dispatcher.Enqueue(() =>
                {
                    RecentPlayTracks.ReplaceAll(items);
                    ActiveSectionTitle = "Recent Plays";
                    ActiveSectionSubtitle = $"{items.Count} tracks";
                    ActiveTracks.ReplaceAll(items);
                });
                break;
            }

            case "Recent Add":
            {
                var items = await Task.Run(() => _db.GetRecentAdd(100), cancellationToken);
                _dispatcher.Enqueue(() =>
                {
                    RecentAddTracks.ReplaceAll(items);
                    ActiveSectionTitle = "Recent Add";
                    ActiveSectionSubtitle = $"{items.Count} tracks";
                    ActiveTracks.ReplaceAll(items);
                });
                break;
            }

            case "Most Played":
            {
                var items = await Task.Run(() => _db.GetMostPlay(100), cancellationToken);
                _dispatcher.Enqueue(() =>
                {
                    MostPlayedTracks.ReplaceAll(items);
                    ActiveSectionTitle = "Most Played";
                    ActiveSectionSubtitle = $"{items.Count} tracks";
                    ActiveTracks.ReplaceAll(items);
                });
                break;
            }

            case "Folders":
            {
                var folderItems = await Task.Run(() =>
                {
                    var managed = _db.GetManagedFolders();
                    var aggs = _db.GetFolderAggregates();
                    var list = new List<FolderItem>();
                    foreach (var mf in managed)
                    {
                        aggs.TryGetValue(mf.Path, out var agg);
                        list.Add(new FolderItem
                        {
                            Id = mf.Id,
                            Name = string.IsNullOrWhiteSpace(mf.Name) ? System.IO.Path.GetFileName(mf.Path) : mf.Name,
                            Path = mf.Path,
                            IsManaged = true,
                            TrackCount = agg?.TrackCount ?? 0,
                            TotalDuration = agg?.TotalDuration ?? 0,
                            NewestYear = agg?.NewestYear ?? 0,
                            NewestDateAdded = agg?.NewestDateAdded ?? 0
                        });
                    }
                    return LibrarySortHelper.SortFolderItems(list, LibrarySortOrder, IsLibrarySortDescending);
                }, cancellationToken);

                _dispatcher.Enqueue(() =>
                {
                    Folders.ReplaceAll(folderItems);
                    ActiveSectionTitle = "Folders";
                    ActiveSectionSubtitle = $"{folderItems.Count} folders";
                });
                break;
            }

            case "Playlists":
                await RefreshCountsAndHomeAsync(cancellationToken);
                _dispatcher.Enqueue(() =>
                {
                    ActiveSectionTitle = "Playlists";
                    ActiveSectionSubtitle = $"{Playlists.Count} playlists";
                });
                break;

            case "Artists":
            {
                var cards = await Task.Run(() =>
                {
                    var raw = _db.GetArtistCards();
                    return LibrarySortHelper.SortItems(raw, LibrarySortCollection.Artists, LibrarySortOrder, IsLibrarySortDescending);
                }, cancellationToken);
                _dispatcher.Enqueue(() =>
                {
                    Artists.ReplaceAll(cards);
                    ActiveSectionTitle = "Artists";
                    ActiveSectionSubtitle = $"{cards.Count} artists";
                });
                break;
            }

            case "Albums":
            {
                var cards = await Task.Run(() =>
                {
                    var raw = _db.GetAlbumCards();
                    return LibrarySortHelper.SortItems(raw, LibrarySortCollection.Albums, LibrarySortOrder, IsLibrarySortDescending);
                }, cancellationToken);
                _dispatcher.Enqueue(() =>
                {
                    Albums.ReplaceAll(cards);
                    ActiveSectionTitle = "Albums";
                    ActiveSectionSubtitle = $"{cards.Count} albums";
                });
                break;
            }

            case "Genres":
            {
                var cards = await Task.Run(() =>
                {
                    var raw = _db.GetGenreCards();
                    return LibrarySortHelper.SortItems(raw, LibrarySortCollection.Genres, LibrarySortOrder, IsLibrarySortDescending);
                }, cancellationToken);
                _dispatcher.Enqueue(() =>
                {
                    Genres.ReplaceAll(cards);
                    ActiveSectionTitle = "Genres";
                    ActiveSectionSubtitle = $"{cards.Count} genres";
                });
                break;
            }

            case "Settings":
                await LoadSettingsCollectionsAsync(cancellationToken);
                break;
        }
    }

    public async Task LoadSettingsCollectionsAsync(CancellationToken cancellationToken = default)
    {
        var data = await Task.Run(() =>
        {
            var managed = _db.GetAllManagedFolders();
            var hiddenFolders = _db.GetHiddenFolders();
            var hiddenTracks = _db.GetHiddenTracks();
            return (managed, hiddenFolders, hiddenTracks);
        }, cancellationToken);

        _dispatcher.Enqueue(() =>
        {
            ManagedFolders.ReplaceAll(data.managed);
            HiddenFolders.ReplaceAll(data.hiddenFolders);
            HiddenTracks.ReplaceAll(data.hiddenTracks);
        });
    }

    public async Task OpenArtistAsync(string artist, CancellationToken cancellationToken = default)
    {
        var tracks = await Task.Run(() =>
        {
            var raw = _db.GetArtistDetailTracks(artist);
            return LibrarySortHelper.SortItems(raw, LibrarySortCollection.Tracks, LibrarySortOrder, IsLibrarySortDescending);
        }, cancellationToken);
        var albumGroups = tracks
            .GroupBy(t => string.IsNullOrWhiteSpace(t.Album) ? "Unknown Album" : t.Album, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var rep = g.First();
                return new MusicTrack
                {
                    Title = g.Key,
                    Album = g.Key,
                    Artist = rep.Artist,
                    FilePath = rep.FilePath,
                    AlbumArtPath = rep.AlbumArtPath,
                    CardTrackCount = g.Count()
                };
            }).ToList();

        _dispatcher.Enqueue(() =>
        {
            string name = string.IsNullOrWhiteSpace(artist) ? "Unknown Artist" : artist;
            DetailBreadcrumbParent = "Artists";
            DetailHeroTitle = name;
            DetailHeroSubtitle = $"{albumGroups.Count} {(albumGroups.Count == 1 ? "album" : "albums")} & {tracks.Count} {(tracks.Count == 1 ? "track" : "tracks")}";
            DetailHeroKind = "Artist";
            DetailHeroArtistName = name;
            DetailHeroTrack = tracks.FirstOrDefault();
            DetailAlbums.ReplaceAll(albumGroups);
            ActiveSectionTitle = name;
            ActiveSectionSubtitle = DetailHeroSubtitle;
            ActiveTracks.ReplaceAll(tracks);
        });
    }

    public async Task OpenAlbumAsync(string album, CancellationToken cancellationToken = default)
    {
        var tracks = await Task.Run(() =>
        {
            var raw = _db.GetAlbumTracks(album);
            return LibrarySortHelper.SortItems(raw, LibrarySortCollection.Tracks, LibrarySortOrder, IsLibrarySortDescending);
        }, cancellationToken);
        _dispatcher.Enqueue(() =>
        {
            string title = string.IsNullOrWhiteSpace(album) ? "Unknown Album" : album;
            var rep = tracks.FirstOrDefault();
            string artist = string.IsNullOrWhiteSpace(rep?.Artist) ? "Unknown Artist" : rep!.Artist;
            string year = rep != null && rep.Year > 0 ? rep.Year.ToString() : "Unknown Year";
            DetailBreadcrumbParent = "Albums";
            DetailHeroTitle = title;
            DetailHeroSubtitle = $"{artist}\n{year} · {tracks.Count} {(tracks.Count == 1 ? "track" : "tracks")}";
            DetailHeroKind = "Album";
            DetailHeroArtistName = string.Empty;
            DetailHeroTrack = rep;
            DetailAlbums.Clear();
            ActiveSectionTitle = title;
            ActiveSectionSubtitle = $"{tracks.Count} songs";
            ActiveTracks.ReplaceAll(tracks);
        });
    }

    public async Task OpenGenreAsync(string genre, CancellationToken cancellationToken = default)
    {
        var tracks = await Task.Run(() =>
        {
            var raw = _db.GetGenreTracks(genre);
            return LibrarySortHelper.SortItems(raw, LibrarySortCollection.Tracks, LibrarySortOrder, IsLibrarySortDescending);
        }, cancellationToken);
        _dispatcher.Enqueue(() =>
        {
            string title = string.IsNullOrWhiteSpace(genre) ? "Unknown Genre" : genre;
            DetailBreadcrumbParent = "Genres";
            DetailHeroTitle = title;
            DetailHeroSubtitle = $"{tracks.Count} tracks";
            DetailHeroKind = "Genre";
            DetailHeroArtistName = string.Empty;
            DetailHeroTrack = tracks.FirstOrDefault();
            DetailAlbums.Clear();
            ActiveSectionTitle = title;
            ActiveSectionSubtitle = $"{tracks.Count} songs";
            ActiveTracks.ReplaceAll(tracks);
        });
    }

    [RelayCommand]
    public async Task SetSortOrderAsync(string? criterion)
    {
        if (string.IsNullOrWhiteSpace(criterion)) return;
        string norm = LibrarySortHelper.NormalizeSortCriterion(criterion);
        if (string.Equals(LibrarySortOrder, norm, StringComparison.Ordinal))
        {
            IsLibrarySortDescending = !IsLibrarySortDescending;
        }
        else
        {
            LibrarySortOrder = norm;
            IsLibrarySortDescending = LibrarySortHelper.DefaultSortDirection(norm);
        }

        await ApplySortToActiveCollectionsAsync();
    }

    [RelayCommand]
    public async Task ToggleSortDirectionAsync()
    {
        IsLibrarySortDescending = !IsLibrarySortDescending;
        await ApplySortToActiveCollectionsAsync();
    }

    private Task ApplySortToActiveCollectionsAsync()
    {
        if (ActiveTracks.Count > 1)
        {
            var sorted = LibrarySortHelper.SortItems(ActiveTracks, LibrarySortCollection.Tracks, LibrarySortOrder, IsLibrarySortDescending);
            ActiveTracks.ReplaceAll(sorted);
        }
        if (Artists.Count > 1)
            Artists.ReplaceAll(LibrarySortHelper.SortItems(Artists, LibrarySortCollection.Artists, LibrarySortOrder, IsLibrarySortDescending));
        if (Albums.Count > 1)
            Albums.ReplaceAll(LibrarySortHelper.SortItems(Albums, LibrarySortCollection.Albums, LibrarySortOrder, IsLibrarySortDescending));
        if (Genres.Count > 1)
            Genres.ReplaceAll(LibrarySortHelper.SortItems(Genres, LibrarySortCollection.Genres, LibrarySortOrder, IsLibrarySortDescending));
        if (Folders.Count > 1)
            Folders.ReplaceAll(LibrarySortHelper.SortFolderItems(Folders.ToList(), LibrarySortOrder, IsLibrarySortDescending));
        return Task.CompletedTask;
    }

    [RelayCommand]
    public async Task RescanLibraryAsync()
    {
        var folders = _db.GetManagedFolders().Select(f => f.Path).ToList();
        if (folders.Count == 0) return;

        IsScanning = true;
        _showStatus?.Invoke("Rescanning library...", 0);
        try
        {
            await _scanner.ScanFoldersAsync(folders);
            await RefreshCountsAndHomeAsync();
            await LoadAllTracksAsync();
            await LoadSettingsCollectionsAsync();
            _showStatus?.Invoke("Library scan complete", 2200);
        }
        catch (Exception ex)
        {
            await _dialogPicker.ShowMessageAsync("Scan Error", ex.Message);
        }
        finally
        {
            IsScanning = false;
        }
    }

    [RelayCommand]
    public async Task RemoveManagedFolderAsync(ManagedMusicFolder? folder)
    {
        if (folder == null) return;
        bool ok = await _dialogPicker.ConfirmAsync("Remove Folder", $"Remove \"{folder.Name}\" from library?\n\nFiles will NOT be deleted from disk.");
        if (!ok) return;

        _db.RemoveManagedFolder(folder.Id);
        await RefreshCountsAndHomeAsync();
        await LoadAllTracksAsync();
        await LoadSettingsCollectionsAsync();
        _showStatus?.Invoke($"Removed '{folder.Name}'", 2000);
    }

    [RelayCommand]
    public async Task AddHiddenFolderAsync()
    {
        string? path = await _dialogPicker.PickFolderAsync("Select folder to hide");
        if (string.IsNullOrWhiteSpace(path)) return;
        _db.AddHiddenFolder(path);
        await RefreshCountsAndHomeAsync();
        await LoadSettingsCollectionsAsync();
        _showStatus?.Invoke("Hidden folder added", 2000);
    }

    [RelayCommand]
    public async Task RemoveHiddenFolderAsync(HiddenFolder? folder)
    {
        if (folder == null) return;
        _db.RemoveHiddenFolder(folder.FolderPath);
        await RefreshCountsAndHomeAsync();
        await LoadSettingsCollectionsAsync();
    }

    [RelayCommand]
    public async Task HideTrackAsync(MusicTrack? track)
    {
        if (track == null) return;

        // Resolve the canonical persisted row by Id so identity is always the
        // exact clicked track, never a stale/recycled list instance.
        track = _db.GetTrack(track.Id) ?? track;
        bool isCurrent = _playback?.Engine.CurrentTrack?.Id == track.Id;

        track.IsHidden = true;
        _db.UpdateTrack(track);

        // Remove from the playback queue by Id only (never FilePath fallback).
        try
        {
            var queue = _playback?.Engine.Queue.ToList();
            int index = queue?.FindIndex(t => t.Id == track.Id) ?? -1;
            if (index >= 0)
                _playback!.Engine.RemoveFromQueue(index);
        }
        catch { }

        if (isCurrent)
        {
            try { _playback?.Engine.Pause(); } catch { }
        }

        RemoveTrackById(Tracks, track.Id);
        RemoveTrackById(ActiveTracks, track.Id);
        RemoveTrackById(FavoriteTracks, track.Id);
        RemoveTrackById(RecentPlayTracks, track.Id);
        RemoveTrackById(RecentAddTracks, track.Id);
        RemoveTrackById(MostPlayedTracks, track.Id);
        RemoveTrackById(SearchResults, track.Id);

        await RefreshCountsAndHomeAsync();
        await LoadSettingsCollectionsAsync();
        if (_showHiddenSuccess != null)
            _showHiddenSuccess("Hidden successfully");
        else
            _showStatus?.Invoke("Hidden successfully", 2400);
    }

    private static void RemoveTrackById(BulkObservableCollection<MusicTrack> collection, int id)
    {
        var item = collection.FirstOrDefault(t => t.Id == id);
        if (item != null) collection.Remove(item);
    }

    [RelayCommand]
    public async Task UnhideTrackAsync(MusicTrack? track)
    {
        if (track == null) return;
        track = _db.GetTrack(track.Id) ?? track;
        track.IsHidden = false;
        _db.UpdateTrack(track);
        if (!Tracks.Any(t => t.Id == track.Id))
            Tracks.Add(track);
        await RefreshCountsAndHomeAsync();
        await LoadSettingsCollectionsAsync();
        _showStatus?.Invoke("Restored from Hidden Files", 2400);
    }

    [RelayCommand]
    public async Task UnhideAllTracksAsync()
    {
        var hidden = _db.GetHiddenTracks();
        if (hidden.Count == 0) return;
        foreach (var t in hidden)
        {
            t.IsHidden = false;
            _db.UpdateTrack(t);
            if (!Tracks.Any(x => x.Id == t.Id))
                Tracks.Add(t);
        }
        await RefreshCountsAndHomeAsync();
        await LoadSettingsCollectionsAsync();
        _showStatus?.Invoke("Restored from Hidden Files", 2400);
    }

    public async Task OpenPlaylistAsync(PlaylistViewModel playlist, CancellationToken cancellationToken = default)
    {
        if (playlist == null) return;
        var tracks = await Task.Run(() => _db.GetPlaylistTracks(playlist.Id), cancellationToken);
        _dispatcher.Enqueue(() =>
        {
            SelectedPlaylist = playlist;
            DetailBreadcrumbParent = "Playlists";
            DetailHeroTitle = playlist.Name;
            long totalMs = tracks.Sum(t => Math.Max(0, t.Duration));
            int mins = (int)TimeSpan.FromMilliseconds(totalMs).TotalMinutes;
            DetailHeroSubtitle = $"{tracks.Count} {(tracks.Count == 1 ? "song" : "songs")} · {mins} min";
            DetailHeroKind = "Playlist";
            DetailHeroTrack = tracks.FirstOrDefault();
            DetailHeroArtistName = string.Empty;
            DetailAlbums.Clear();
            ActiveSectionTitle = playlist.Name;
            ActiveSectionSubtitle = DetailHeroSubtitle;
            ActiveTracks.ReplaceAll(tracks);
        });
    }

    public async Task OpenFolderAsync(FolderItem folder, CancellationToken cancellationToken = default)
    {
        if (folder == null) return;
        var tracks = await Task.Run(() => _db.GetFolderTracks(folder.Path), cancellationToken);
        _dispatcher.Enqueue(() =>
        {
            ActiveSectionTitle = folder.Name;
            ActiveSectionSubtitle = $"{tracks.Count} songs";
            ActiveTracks.ReplaceAll(tracks);
        });
    }

    [RelayCommand]
    public async Task AddManagedFolderAsync()
    {
        string? folder = await _dialogPicker.PickFolderAsync("Select music folder to add");
        if (string.IsNullOrWhiteSpace(folder)) return;

        var existing = _db.GetManagedFolders();
        if (existing.Any(f => string.Equals(f.Path, folder, StringComparison.OrdinalIgnoreCase)))
        {
            await _dialogPicker.ShowMessageAsync("Folder Exists", "This folder is already added.");
            return;
        }

        _db.AddManagedFolder(new ManagedMusicFolder
        {
            Path = folder,
            Name = System.IO.Path.GetFileName(folder.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)),
            Enabled = true,
            AddedDate = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
        IsScanning = true;
        _showStatus?.Invoke("Scanning folder...", 0);
        try
        {
            await _scanner.ScanFolderAsync(folder);
            await RefreshCountsAndHomeAsync();
            await LoadAllTracksAsync();
            _showStatus?.Invoke("Folder added and scanned", 2000);
        }
        catch (Exception ex)
        {
            await _dialogPicker.ShowMessageAsync("Scan Error", $"Failed to scan folder:\n{ex.Message}");
        }
        finally
        {
            IsScanning = false;
        }
    }

    [RelayCommand]
    public async Task CreatePlaylistAsync(string? name)
    {
        string? resolved = string.IsNullOrWhiteSpace(name)
            ? await _dialogPicker.PromptTextAsync("New Playlist", "Enter playlist name:")
            : name.Trim();
        if (string.IsNullOrWhiteSpace(resolved)) return;

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _db.InsertPlaylist(new Playlist
        {
            Name = resolved,
            DateCreated = now,
            DateModified = now
        });
        await RefreshCountsAndHomeAsync();
        _showStatus?.Invoke($"Created playlist '{resolved}'", 2000);
    }

    [RelayCommand]
    public async Task DeletePlaylistAsync(PlaylistViewModel? playlist)
    {
        if (playlist == null) return;
        bool confirmed = await _dialogPicker.ConfirmAsync("Confirm", $"Delete playlist '{playlist.Name}'?");
        if (!confirmed) return;

        _db.DeletePlaylist(playlist.Id);
        await RefreshCountsAndHomeAsync();
        _showStatus?.Invoke($"Deleted playlist '{playlist.Name}'", 2000);
    }

    partial void OnSearchQueryChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            IsSearchActive = false;
            SearchResults.Clear();
            return;
        }

        IsSearchActive = true;
        var results = _db.SearchTracks(value.Trim());
        var sorted = LibrarySortHelper.SortItems(results, LibrarySortCollection.Tracks, LibrarySortOrder, IsLibrarySortDescending);
        SearchResults.ReplaceAll(sorted);
    }
}
