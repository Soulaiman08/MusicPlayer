using Microsoft.Extensions.Logging.Abstractions;
using MusicPlayer.Database;
using MusicPlayer.Models;
using MusicPlayer.Utilities;
using MusicPlayer.WinUI.Platform;

namespace MusicPlayer.WinUI.Navigation;

public sealed record NavigationState(string Page = "home", string Tab = "songs", string? Key = null, int Id = 0, string? Label = null, string DetailTab = "tracks", string TrackLayout = "list");
public sealed record LibraryNavigationItem(string Kind, string Title, string Subtitle, string Key = "", int Id = 0, MusicTrack? Track = null, Playlist? Playlist = null, FolderItem? Folder = null)
{
    public string Glyph => Kind switch
    {
        "artist" => "\uE77B",
        "folder" => "\uE8B7",
        "genre" or "album" or "track" => "\uE8D6",
        "playlist" => "\uE8A5",
        _ => "\uE8D6"
    };
}
public sealed record HomeNavigationData(int Songs, int Folders, int Favorites, int RecentPlay, int RecentAdd, int MostPlayed, IReadOnlyList<LibraryNavigationItem> Playlists);
public sealed record NavigationPageData(string Title, string Subtitle, IReadOnlyList<LibraryNavigationItem> Items, IReadOnlyList<LibraryNavigationItem> RelatedItems, HomeNavigationData? Home = null, IReadOnlyList<string>? Subfolders = null);

/// <summary>WinUI navigation data adapter over its isolated library database.</summary>
public sealed class NavigationService : IDisposable
{
    private readonly DatabaseService _database;
    private readonly Dictionary<string, IReadOnlyList<LibraryNavigationItem>> _pageCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _cacheLock = new();

    public bool IncludeHiddenInFolders { get; set; }

    public NavigationService()
    {
        WinUiAppPaths.EnsureDirectories();
        _database = new DatabaseService(WinUiAppPaths.DatabasePath, NullLogger<DatabaseService>.Instance);
    }

    internal DatabaseService Database => _database;

    public void InvalidateCache()
    {
        lock (_cacheLock) _pageCache.Clear();
    }

    public void InvalidatePlaylistCache()
    {
        lock (_cacheLock) _pageCache.Remove("playlists");
    }

    public Task<NavigationPageData> LoadAsync(NavigationState state, CancellationToken token)
        => Task.Run(() => Load(state, token), token);

    public Task PreloadLibraryTabsAsync(CancellationToken token)
        => Task.Run(() =>
        {
            foreach (string tab in new[] { "songs", "artists", "albums", "genres", "folders" })
            {
                token.ThrowIfCancellationRequested();
                LoadLibrary(tab, token);
            }
        }, token);

    public NavigationPageData? GetCachedLibraryPage(string tab)
    {
        lock (_cacheLock)
            return _pageCache.TryGetValue("library:" + tab, out var items)
                ? new NavigationPageData(LibraryTitle(tab), "", items, Array.Empty<LibraryNavigationItem>())
                : null;
    }

    private NavigationPageData Load(NavigationState state, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        switch (state.Page)
        {
            case "home":
            {
                var counts = _database.GetAllCounts();
                var home = new HomeNavigationData(counts.TrackCount, counts.FolderCount, counts.FavoriteCount, counts.RecentPlayCount, counts.RecentAddCount, counts.MostPlayedCount, LoadPlaylists(token));
                return new("Home", "Pick up where you left off, or explore your collection.", Array.Empty<LibraryNavigationItem>(), Array.Empty<LibraryNavigationItem>(), home);
            }
            case "settings": return new("Settings", "Playback, library, lyrics, and app information", Array.Empty<LibraryNavigationItem>(), Array.Empty<LibraryNavigationItem>());
            case "sleep_timer": return new("Sleep Timer", "Choose when playback should stop", Array.Empty<LibraryNavigationItem>(), Array.Empty<LibraryNavigationItem>());
            case "library": return LoadLibrary(state.Tab, token);
            case "folders": return new("Folders", "", LoadFolders(), Array.Empty<LibraryNavigationItem>());
            case "hidden_files": return TrackPage("Hidden files", _database.GetHiddenTracks(), token);
            case "playlists": return new("Playlists", "Your saved collections", LoadPlaylists(token), Array.Empty<LibraryNavigationItem>());
            case "favorites": return TrackPage("Favorites", _database.GetFavoriteTracks(), token);
            case "recent": return TrackPage("Recent plays", _database.GetRecentPlay(), token);
            case "recent_add": return TrackPage("Recently added", _database.GetRecentAdd(), token);
            case "most_played": return TrackPage("Most played", _database.GetMostPlay(), token);
            case "artist_detail": return LoadArtist(state, token);
            case "album_detail": return LoadAlbum(state, token);
            case "playlist_detail": return LoadPlaylistDetail(state, token);
            case "folder_detail": return LoadFolderDetailPage(state, token);
            case "genre_detail": return TrackPage(state.Key ?? "Genre", _database.GetGenreTracks(state.Key ?? string.Empty), token);
            default: return new("Home", "", Array.Empty<LibraryNavigationItem>(), Array.Empty<LibraryNavigationItem>());
        }
    }

    private NavigationPageData LoadLibrary(string tab, CancellationToken token)
    {
        string key = "library:" + tab;
        lock (_cacheLock)
            if (_pageCache.TryGetValue(key, out var cached)) return new(LibraryTitle(tab), "", cached, Array.Empty<LibraryNavigationItem>());

        IReadOnlyList<LibraryNavigationItem> items = tab switch
        {
            "artists" => _database.GetArtistCards().Select(x => new LibraryNavigationItem("artist", x.Artist, $"{x.CardTrackCount} tracks", x.Artist, Track: x)).ToList(),
            "albums" => _database.GetAlbumCards().Select(x => new LibraryNavigationItem("album", x.Album, $"{(string.IsNullOrWhiteSpace(x.Artist) ? "Unknown Artist" : x.Artist)} · {x.CardTrackCount} tracks", x.Album, Track: x)).ToList(),
            "genres" => _database.GetGenreCards().Select(x => new LibraryNavigationItem("genre", x.Genre, $"{x.CardTrackCount} tracks", x.Genre, Track: x)).ToList(),
            "folders" => LoadFolders(),
            // Managed-folder tracks only: with zero folders this is empty,
            // so orphan/ghost rows can never appear in All Songs.
            _ => _database.GetManagedFolderTracks().OrderBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase).Select(TrackItem).ToList()
        };
        token.ThrowIfCancellationRequested();
        lock (_cacheLock) _pageCache[key] = items;
        return new(LibraryTitle(tab), "", items, Array.Empty<LibraryNavigationItem>());
    }

    private IReadOnlyList<LibraryNavigationItem> LoadFolders()
    {
        var folders = _database.GetManagedFolders();
        var tracks = _database.GetManagedFolderTracks();
        return folders.Select(managedFolder =>
        {
            string path = managedFolder.Path;
            string name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var descendants = tracks.Where(track => PathContainment.IsWithin(track.FilePath, path)).ToList();
            var folder = new FolderItem
            {
                Name = string.IsNullOrWhiteSpace(managedFolder.Name)
                    ? string.IsNullOrWhiteSpace(name) ? path : name
                    : managedFolder.Name,
                Path = path,
                Id = managedFolder.Id,
                IsManaged = true,
                TrackCount = descendants.Count,
                TotalDuration = descendants.Sum(track => Math.Max(0, track.Duration)),
                NewestYear = descendants.Where(track => track.Year > 0).Select(track => track.Year).DefaultIfEmpty(0).Max(),
                NewestDateAdded = descendants.Select(track => track.DateAdded).DefaultIfEmpty(0).Max()
            };
            return new LibraryNavigationItem("folder", folder.Name, $"{folder.TrackCount} {(folder.TrackCount == 1 ? "track" : "tracks")}", path, Folder: folder);
        }).ToList();
    }

    private NavigationPageData LoadArtist(NavigationState state, CancellationToken token)
    {
        string artist = state.Key ?? state.Label ?? string.Empty;
        var tracks = _database.GetArtistDetailTracks(artist);
        if (tracks.Count == 0)
        {
            // Core's WPF-oriented detail helper limits results to enabled managed
            // folders. Artist cards are built from the visible library table, so a
            // card can legitimately exist while that folder filter yields no rows.
            // Recover through the same visible-track set used by the library page.
            tracks = _database.GetManagedFolderTracks()
                .Where(track => ArtistFieldMatches(track.Artist, artist) || ArtistFieldMatches(track.AlbumArtist, artist))
                .OrderBy(track => track.Album, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(track => track.TrackNumber)
                .ToList();
        }
        token.ThrowIfCancellationRequested();
        var canonicalAlbumCards = _database.GetAlbumCards()
            .Where(card => !string.IsNullOrWhiteSpace(card.Album))
            .GroupBy(card => card.Album.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var albums = tracks.Where(x => !string.IsNullOrWhiteSpace(x.Album))
            .GroupBy(x => x.Album.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                string albumName = g.Key;
                var canonicalTrack = canonicalAlbumCards.TryGetValue(albumName, out var cardTrack)
                    ? cardTrack
                    : _database.GetAlbumDetail(albumName).Tracks.FirstOrDefault() ?? g.First();
                string albumArtist = string.IsNullOrWhiteSpace(canonicalTrack.Artist) ? artist : canonicalTrack.Artist;
                return new LibraryNavigationItem(
                    "album",
                    canonicalTrack.Album,
                    $"{albumArtist} · {g.Count()} tracks",
                    canonicalTrack.Album,
                    Track: canonicalTrack);
            })
            .ToList();
        var items = tracks.Select(TrackItem).ToList();
        string sub = $"{albums.Count} {(albums.Count == 1 ? "album" : "albums")} · {tracks.Count} {(tracks.Count == 1 ? "track" : "tracks")}";
        return new(artist, sub, items, albums);
    }

    private NavigationPageData LoadAlbum(NavigationState state, CancellationToken token)
    {
        string album = state.Key ?? string.Empty;
        var result = _database.GetAlbumDetail(album);
        if (result.Tracks.Count == 0)
            result = (_database.GetAlbumTracks(album), _database.GetAlbumArtist(album));
        token.ThrowIfCancellationRequested();
        string artist = string.IsNullOrWhiteSpace(result.Artist) ? state.Label ?? "Unknown Artist" : result.Artist;
        int year = result.Tracks.Where(x => x.Year > 0).Select(x => x.Year).DefaultIfEmpty(0).Max();
        return new(album, $"{artist} · {(year > 0 ? year.ToString() : "Unknown year")} · {result.Tracks.Count} tracks", result.Tracks.Select(TrackItem).ToList(), Array.Empty<LibraryNavigationItem>());
    }

    private NavigationPageData LoadPlaylistDetail(NavigationState state, CancellationToken token)
    {
        var playlist = _database.GetPlaylist(state.Id);
        string title = playlist?.Name ?? state.Label ?? "Playlist";
        var tracks = _database.GetPlaylistTracks(state.Id);
        token.ThrowIfCancellationRequested();
        int minutes = (int)TimeSpan.FromMilliseconds(tracks.Sum(x => Math.Max(0, x.Duration))).TotalMinutes;
        return new(title, $"{tracks.Count} {(tracks.Count == 1 ? "song" : "songs")} · {minutes} min", tracks.Select(TrackItem).ToList(), Array.Empty<LibraryNavigationItem>());
    }

    /// <summary>Folder explorer contents for one directory level: tracks
    /// plus immediate subfolders. Runs inside LoadAsync's Task.Run, so
    /// opening a folder (standalone or All Songs drill) never enumerates
    /// directories or queries tracks synchronously on the UI thread.</summary>
    private NavigationPageData LoadFolderDetailPage(NavigationState state, CancellationToken token)
    {
        string directory = state.Key ?? string.Empty;
        var tracks = _database.GetFolderTracks(directory, includeHidden: IncludeHiddenInFolders);
        token.ThrowIfCancellationRequested();
        IReadOnlyList<string> subfolders = Array.Empty<string>();
        if (!string.IsNullOrWhiteSpace(directory))
        {
            try
            {
                subfolders = Directory.EnumerateDirectories(directory)
                    .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch { subfolders = Array.Empty<string>(); }
        }
        string title = state.Label ?? Path.GetFileName(state.Key ?? string.Empty);
        return new NavigationPageData(
            title,
            $"{tracks.Count} {(tracks.Count == 1 ? "track" : "tracks")}",
            tracks.Select(TrackItem).ToList(),
            Array.Empty<LibraryNavigationItem>(),
            Subfolders: subfolders);
    }

    private static NavigationPageData TrackPage(string title, IReadOnlyList<MusicTrack> tracks, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return new(title, $"{tracks.Count} {(tracks.Count == 1 ? "track" : "tracks")}", tracks.Select(TrackItem).ToList(), Array.Empty<LibraryNavigationItem>());
    }

    private IReadOnlyList<LibraryNavigationItem> LoadPlaylists(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var counts = _database.GetAllPlaylistTrackCounts();
        return _database.GetAllPlaylists().Select(p => new LibraryNavigationItem("playlist", p.Name, $"{counts.GetValueOrDefault(p.Id)} songs", p.Name, p.Id, Playlist: p)).ToList();
    }

    private static LibraryNavigationItem TrackItem(MusicTrack track)
        => new("track", string.IsNullOrWhiteSpace(track.Title) ? Path.GetFileNameWithoutExtension(track.FilePath) : track.Title,
            $"{(string.IsNullOrWhiteSpace(track.Artist) ? "Unknown Artist" : track.Artist)} · {(string.IsNullOrWhiteSpace(track.Album) ? "Unknown Album" : track.Album)}", Track: track);

    private static bool ArtistFieldMatches(string? field, string requestedArtist)
    {
        if (string.IsNullOrWhiteSpace(field) || string.IsNullOrWhiteSpace(requestedArtist)) return false;
        string requested = NormalizeArtistToken(requestedArtist);
        if (requested.Length == 0) return false;
        if (NormalizeArtistToken(field).Equals(requested, StringComparison.OrdinalIgnoreCase)) return true;
        return field.Split(new[] { ',', '&', ';', '/', '+', '\\' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(NormalizeArtistToken)
            .Any(candidate => candidate.Equals(requested, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeArtistToken(string artist)
    {
        string value = System.Text.RegularExpressions.Regex.Replace(artist.Trim(), @"\b(feat\.?|ft\.?|featuring)\b.*$", string.Empty, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(value, @"\s+", " ").Trim();
    }

    public int CreatePlaylist(string name)
    {
        string normalized = name.Trim();
        if (normalized.Length == 0) throw new ArgumentException("Playlist name cannot be empty.", nameof(name));
        var existing = _database.GetAllPlaylists();
        if (existing.Any(playlist => string.Equals(playlist.Name.Trim(), normalized, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Playlist name already exists.");
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int id = _database.InsertPlaylist(new Playlist { Name = normalized, SortOrder = existing.Count, DateCreated = now, DateModified = now });
        lock (_cacheLock) _pageCache.Remove("playlists");
        return id;
    }

    public void RenamePlaylist(int id, string name)
    {
        var playlist = _database.GetPlaylist(id);
        if (playlist is null || string.IsNullOrWhiteSpace(name)) return;
        string normalized = name.Trim();
        if (_database.GetAllPlaylists().Any(existing =>
                existing.Id != id &&
                string.Equals(existing.Name.Trim(), normalized, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Playlist name already exists.");
        playlist.Name = normalized; playlist.DateModified = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _database.UpdatePlaylist(playlist);
        lock (_cacheLock) _pageCache.Remove("playlists");
    }

    public void DeletePlaylist(int id)
    {
        _database.DeletePlaylist(id);
        lock (_cacheLock) _pageCache.Remove("playlists");
    }

    public List<MusicTrack> RemoveManagedFolder(int id)
    {
        var removedTracks = _database.RemoveManagedFolderAndCleanTracks(id);
        InvalidateCache();
        return removedTracks;
    }

    private static string LibraryTitle(string tab) => tab switch { "artists" => "Artists", "albums" => "Albums", "genres" => "Genres", "folders" => "Folders", _ => "Songs" };
    public void Dispose() => _database.Dispose();
}
