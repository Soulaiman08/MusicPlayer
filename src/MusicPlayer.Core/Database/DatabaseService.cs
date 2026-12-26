using SQLite;
using MusicPlayer.Models;
using MusicPlayer.Utilities;
using Microsoft.Extensions.Logging;

namespace MusicPlayer.Database;

public class DatabaseService
{
    private readonly SQLiteConnection _db;
    private readonly ILogger<DatabaseService> _logger;

    // Concurrency: sqlite-net-pcl's SQLiteConnection is NOT thread-safe.
    // A single lock serializes all access. Transaction-aware: when a transaction
    // is active on the current thread, nested calls skip re-acquiring the lock.
    private readonly object _sync = new();
    private int _txDepth;
    private int _txOwnerThreadId;
    private int _disposedDb;

    private bool IsTransactionOwner => _txDepth > 0 && _txOwnerThreadId == Environment.CurrentManagedThreadId;

    private IDisposable LockIfNeeded()
    {
        if (IsTransactionOwner) return new NoOpScope();
        if (Volatile.Read(ref _disposedDb) != 0) throw new ObjectDisposedException(nameof(DatabaseService));
        Monitor.Enter(_sync);
        if (Volatile.Read(ref _disposedDb) != 0)
        {
            Monitor.Exit(_sync);
            throw new ObjectDisposedException(nameof(DatabaseService));
        }
        return new LockScope(this);
    }

    private void EnterTransaction()
    {
        if (IsTransactionOwner)
        {
            _txDepth++;
            return;
        }

        if (Volatile.Read(ref _disposedDb) != 0) throw new ObjectDisposedException(nameof(DatabaseService));
        Monitor.Enter(_sync);
        if (Volatile.Read(ref _disposedDb) != 0)
        {
            Monitor.Exit(_sync);
            throw new ObjectDisposedException(nameof(DatabaseService));
        }

        _txOwnerThreadId = Environment.CurrentManagedThreadId;
        _txDepth = 1;
    }

    private void ExitTransaction()
    {
        if (_txOwnerThreadId != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("ExitTransaction called by non-owner thread.");
        if (_txDepth > 0) _txDepth--;
        if (_txDepth <= 0)
        {
            _txDepth = 0;
            _txOwnerThreadId = 0;
            Monitor.Exit(_sync);
        }
    }

    private sealed class LockScope : IDisposable
    {
        private readonly DatabaseService _owner;
        private bool _released;
        public LockScope(DatabaseService owner) { _owner = owner; }
        public void Dispose()
        {
            if (_released) return;
            _released = true;
            try { Monitor.Exit(_owner._sync); } catch { }
        }
    }

    private sealed class NoOpScope : IDisposable
    {
        public void Dispose() { }
    }

    public DatabaseService(string dbPath, ILogger<DatabaseService> logger)
    {
        _logger = logger;
        _db = new SQLiteConnection(dbPath);
        Initialize();
    }

    private void Initialize()
    {
        try
        {
            using var _ = LockIfNeeded();
            _db.CreateTable<MusicTrack>();
            _db.CreateTable<Playlist>();
            _db.CreateTable<PlaylistTrack>();
            _db.CreateTable<QueueItem>();
            _db.CreateTable<HiddenFolder>();
            _db.CreateTable<Setting>();
            _db.CreateTable<LyricBinding>();
            _db.CreateTable<ManagedMusicFolder>();
            _db.CreateTable<AlbumArtRecord>();

            EnsureLibraryIndexes();

            try { DeduplicateTracksByPath(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Startup track deduplication failed"); }

            _logger.LogInformation("Database initialized successfully at {Path}", _db.DatabasePath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize database");
            throw;
        }
    }

    /// <summary>
    /// Creates the indexes used by the library queries.
    ///
    /// Before this, every album/artist lookup read the whole <c>tracks</c> table
    /// and filtered it in memory, which turned "list all albums" into
    /// O(albums × tracks) work (7.5M rows at 1500 albums × 5000 tracks).
    /// </summary>
    private void EnsureLibraryIndexes()
    {
        string[] statements =
        [
            "CREATE INDEX IF NOT EXISTS idx_tracks_album_nocase ON tracks (Album COLLATE NOCASE)",
            "CREATE INDEX IF NOT EXISTS idx_tracks_artist_nocase ON tracks (Artist COLLATE NOCASE)",
            "CREATE INDEX IF NOT EXISTS idx_tracks_genre_nocase ON tracks (Genre COLLATE NOCASE)",
            "CREATE INDEX IF NOT EXISTS idx_tracks_hidden ON tracks (IsHidden)",
            "CREATE INDEX IF NOT EXISTS idx_tracks_favorite ON tracks (IsHidden, IsFavorite, Title COLLATE NOCASE)",
            "CREATE INDEX IF NOT EXISTS idx_tracks_recent_play ON tracks (IsHidden, DateLastPlayed DESC)",
            "CREATE INDEX IF NOT EXISTS idx_tracks_recent_add ON tracks (IsHidden, DateAdded DESC)",
            "CREATE INDEX IF NOT EXISTS idx_tracks_most_played ON tracks (IsHidden, PlayCount DESC)",
        ];

        foreach (string statement in statements)
        {
            try
            {
                _db.Execute(statement);
            }
            catch (Exception ex)
            {
                // An index is an optimisation: a failure must never stop startup.
                _logger.LogWarning(ex, "Failed to create index: {Statement}", statement);
            }
        }
    }

    // Tracks
    public List<MusicTrack> GetAllTracks()
    {
        using var _ = LockIfNeeded();
        return _db.Table<MusicTrack>().Where(t => !t.IsHidden).ToList();
    }

    /// <summary>Every row including hidden ones. For scanner existence checks
    /// and deduplication only — app-facing collections must use GetAllTracks
    /// so hidden tracks never leak outside Folders views.</summary>
    public List<MusicTrack> GetAllTracksIncludingHidden()
    {
        using var _ = LockIfNeeded();
        return _db.Table<MusicTrack>().ToList();
    }

    /// <summary>
    /// One-time-safe deduplication by canonical normalized path. Duplicate
    /// rows for the same file (created by older insert paths that missed
    /// hidden/existing rows) are merged into ONE keeper row: hidden wins
    /// (any duplicate hidden ⇒ keeper hidden), favorite ORs, play count and
    /// last-played take the max, date-added the min. Extra rows are deleted
    /// after remapping playlist/queue references to the keeper (deduping
    /// collisions). Returns the number of rows removed.
    /// </summary>
    public int DeduplicateTracksByPath()
    {
        using var _ = LockIfNeeded();
        var groups = _db.Table<MusicTrack>().ToList()
            .Where(t => !string.IsNullOrWhiteSpace(t.FilePath))
            .GroupBy(t => NormalizePathKey(t.FilePath))
            .Where(g => g.Key.Length > 0 && g.Count() > 1)
            .ToList();
        if (groups.Count == 0) return 0;

        int removed = 0;
        _db.RunInTransaction(() =>
        {
            foreach (var group in groups)
            {
                var keeper = group.FirstOrDefault(t => t.IsHidden)
                    ?? group.OrderByDescending(t => t.PlayCount).ThenBy(t => t.Id).First();
                keeper.IsHidden = group.Any(t => t.IsHidden);
                keeper.IsFavorite = group.Any(t => t.IsFavorite);
                keeper.PlayCount = group.Max(t => t.PlayCount);
                keeper.DateLastPlayed = group.Max(t => t.DateLastPlayed);
                var earliestAdded = group.Where(t => t.DateAdded > 0).Select(t => (long?)t.DateAdded).Min();
                if (earliestAdded.HasValue) keeper.DateAdded = earliestAdded.Value;
                _db.Update(keeper);

                foreach (var dup in group.Where(t => t.Id != keeper.Id).ToList())
                {
                    // Playlist references: remap to keeper, drop collisions.
                    foreach (var entry in _db.Table<PlaylistTrack>().Where(pt => pt.TrackId == dup.Id).ToList())
                    {
                        bool keeperEntryExists = _db.Table<PlaylistTrack>()
                            .Any(pt => pt.PlaylistId == entry.PlaylistId && pt.TrackId == keeper.Id);
                        if (keeperEntryExists)
                            _db.Delete<PlaylistTrack>(entry.Id);
                        else
                        {
                            entry.TrackId = keeper.Id;
                            _db.Update(entry);
                        }
                    }

                    // Queue references: remap TrackId (+ shuffle order tokens).
                    foreach (var q in _db.Table<QueueItem>().Where(q => q.TrackId == dup.Id).ToList())
                    {
                        bool keeperRowExists = _db.Table<QueueItem>()
                            .Any(x => x.TrackId == keeper.Id && x.Position == q.Position);
                        if (keeperRowExists)
                            _db.Delete<QueueItem>(q.Id);
                        else
                        {
                            q.TrackId = keeper.Id;
                            _db.Update(q);
                        }
                    }
                    // Fetch first, filter in memory: sqlite-net cannot translate
                    // ShuffleOrder.Contains(dup.Id.ToString()) to SQL (it emitted
                    // a bogus tostring() call and crashed the whole refresh).
                    foreach (var q in _db.Table<QueueItem>().ToList()
                        .Where(q => !string.IsNullOrEmpty(q.ShuffleOrder)
                            && q.ShuffleOrder.Split(',').Any(tok => int.TryParse(tok.Trim(), out var pid) && pid == dup.Id)))
                    {
                        var tokens = q.ShuffleOrder.Split(',')
                            .Select(s => s.Trim())
                            .Where(s => int.TryParse(s, out var parsedId))
                            .Select(s => int.Parse(s))
                            .Select(id => id == dup.Id ? keeper.Id : id)
                            .Distinct()
                            .ToList();
                        q.ShuffleOrder = string.Join(",", tokens);
                        _db.Update(q);
                    }

                    _db.Delete<MusicTrack>(dup.Id);
                    removed++;
                }
            }
        });
        if (removed > 0)
            _logger.LogInformation("Deduplicated tracks by path: removed {Count} duplicate rows", removed);
        return removed;
    }

    public List<MusicTrack> GetManagedFolderTracks()
    {
        using var _ = LockIfNeeded();
        var managedPaths = _db.Table<ManagedMusicFolder>()
            .Where(f => f.Enabled)
            .Select(f => f.Path)
            .ToList();

        if (managedPaths.Count == 0)
            return new List<MusicTrack>();

        // Build a parameterized IN query for managed folder paths
        // We need to use PathContainment logic, so we use a subquery approach
        var placeholders = string.Join(",", managedPaths.Select((_, i) => $"@path{i}"));
        
        // Use a more efficient query that filters at the DB level where possible
        // First, get candidate tracks that might be in managed folders using LIKE
        // Then apply exact PathContainment in memory for accuracy
        var pathConditions = managedPaths.Select((p, i) => $"FilePath LIKE ? || '%'").ToList();
        string whereClause = $"IsHidden = 0 AND ({string.Join(" OR ", pathConditions)})";
        
        var query = _db.Query<MusicTrack>($"SELECT * FROM tracks WHERE {whereClause}", 
            managedPaths.Select((p, i) => (object)p).ToArray());

        return query.Where(t => 
            !string.IsNullOrEmpty(t.FilePath) && 
            managedPaths.Any(mp => PathContainment.IsWithin(t.FilePath, mp)))
            .ToList();
    }

    public List<MusicTrack> GetManagedFolderTracksSorted(string sortBy = "date_added", bool descending = true)
    {
        var tracks = GetManagedFolderTracks();
        return sortBy switch
        {
            "date_added" => descending ? tracks.OrderByDescending(t => t.DateAdded).ToList() : tracks.OrderBy(t => t.DateAdded).ToList(),
            "duration" => descending ? tracks.OrderByDescending(t => t.Duration).ToList() : tracks.OrderBy(t => t.Duration).ToList(),
            "size" => descending ? tracks.OrderByDescending(t => t.FileSize).ToList() : tracks.OrderBy(t => t.FileSize).ToList(),
            "year" => descending ? tracks.OrderByDescending(t => t.Year).ToList() : tracks.OrderBy(t => t.Year).ToList(),
            _ => descending ? tracks.OrderByDescending(t => t.Title ?? "").ToList() : tracks.OrderBy(t => t.Title ?? "").ToList()
        };
    }

    public List<MusicTrack> GetHiddenTracks()
    {
        using var _ = LockIfNeeded();
        return _db.Table<MusicTrack>().Where(t => t.IsHidden).ToList();
    }

    public int GetManagedFolderTrackCount()
    {
        using var _ = LockIfNeeded();
        var managedPaths = GetManagedFolderPathsLocked();

        if (managedPaths.Count == 0) return 0;

        var pathConditions = managedPaths.Select((p, i) => $"FilePath LIKE ? || '%'").ToList();
        string whereClause = $"IsHidden = 0 AND ({string.Join(" OR ", pathConditions)})";
        var candidates = _db.Query<FolderAggregateRow>($"SELECT FilePath FROM tracks WHERE {whereClause}",
            managedPaths.Select((p, i) => (object)p).ToArray());

        return candidates.Count(t =>
            !string.IsNullOrEmpty(t.FilePath) &&
            managedPaths.Any(mp => PathContainment.IsWithin(t.FilePath, mp)));
    }

    public void CleanOrphanTracks()
    {
        using var _ = LockIfNeeded();
        var managedPaths = _db.Table<ManagedMusicFolder>()
            .Where(f => f.Enabled)
            .Select(f => f.Path)
            .ToList();

        // Safety policy: never wipe the whole library just because no managed
        // folders are currently enabled. Tracks are preserved; membership is
        // re-evaluated when folders are (re)added.
        if (managedPaths.Count == 0)
        {
            _logger.LogWarning("CleanOrphanTracks: no enabled managed folders; skipping destructive cleanup to protect library data.");
            return;
        }

        var allTracks = _db.Table<MusicTrack>().ToList();
        foreach (var track in allTracks)
        {
            if (string.IsNullOrEmpty(track.FilePath)) continue;
            var belongsToManaged = managedPaths.Any(mp =>
                PathContainment.IsWithin(track.FilePath, mp));
            if (!belongsToManaged)
            {
                _db.Table<PlaylistTrack>().Where(pt => pt.TrackId == track.Id).Delete();
                _db.Delete<MusicTrack>(track.Id);
            }
        }
    }

    /// <summary>Hard-deletes every track and dependent row. Only call when the
    /// user has zero managed folders: nothing can legitimately reference a
    /// track then, and leftover rows would otherwise resurface as ghosts.</summary>
    public void PurgeAllTracksAndDependents()
    {
        using var _ = LockIfNeeded();
        if (_db.Table<ManagedMusicFolder>().Count() > 0)
            return; // safety: never purge while a folder is managed
        _db.RunInTransaction(() =>
        {
            _db.DeleteAll<PlaylistTrack>();
            _db.DeleteAll<QueueItem>();
            _db.DeleteAll<AlbumArtRecord>();
            _db.DeleteAll<LyricBinding>();
            _db.DeleteAll<MusicTrack>();
        });
    }

    public MusicTrack? GetTrack(int id)
    {
        using var _ = LockIfNeeded();
        return _db.Table<MusicTrack>().FirstOrDefault(t => t.Id == id);
    }

    public MusicTrack? GetTrackByPath(string path)
    {
        using var _ = LockIfNeeded();
        var exact = _db.Table<MusicTrack>().FirstOrDefault(t => t.FilePath == path);
        if (exact != null) return exact;

        // Canonical fallback: dialog/scanner paths may differ in case,
        // separators, or normalization from the stored path. Comparing
        // normalized full paths guarantees hide-by-path hits the exact
        // library entry instead of silently missing (or matching loosely).
        string key = NormalizePathKey(path);
        if (key.Length == 0) return null;
        return _db.Table<MusicTrack>().ToList()
            .FirstOrDefault(t => string.Equals(NormalizePathKey(t.FilePath), key, StringComparison.Ordinal));
    }

    private static string NormalizePathKey(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        string trimmed = path.Trim().Trim('"');
        try
        {
            return System.IO.Path.GetFullPath(trimmed)
                .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)
                .ToUpperInvariant();
        }
        catch
        {
            return trimmed.ToUpperInvariant();
        }
    }

    public List<MusicTrack> GetTracksWithUnsetDateAdded()
    {
        using var _ = LockIfNeeded();
        // Only rows with no timestamp at all are unset. Pre-1970 dates are
        // valid (NTFS supports 1601+), so a negative epoch must not be
        // treated as garbage and rewritten on every startup.
        return _db.Table<MusicTrack>()
            .Where(t => !t.IsHidden && t.DateAdded == 0)
            .ToList();
    }

    /// <summary>
    /// Aligns DateAdded/DateModified with the file timestamp for an already
    /// indexed row. Inserts ignore existing rows, so without this a file whose
    /// timestamps changed on disk (re-copied, restored, moved from a phone)
    /// never updates the library's "date added" sort key.
    /// </summary>
    public int SyncTrackFileDates(string filePath, long dateAdded, long dateModified)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return 0;
        using var _ = LockIfNeeded();
        return _db.Execute(
            "UPDATE tracks SET DateAdded = ?, DateModified = ? WHERE FilePath = ? AND (DateAdded <> ? OR DateModified <> ?)",
            dateAdded, dateModified, filePath, dateAdded, dateModified);
    }

    public void RemoveMissingTracks(IEnumerable<string>? scannedRoots = null)
    {
        if (scannedRoots == null || !scannedRoots.Any())
        {
            _logger.LogWarning("RemoveMissingTracks: no scanned roots provided; skipping to protect library data.");
            return;
        }

        var normalizedRoots = scannedRoots
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r =>
            {
                try { return System.IO.Path.GetFullPath(r.Trim()).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar); }
                catch { return r.Trim(); }
            })
            .ToList();

        using var _ = LockIfNeeded();
        var allTracks = _db.Table<MusicTrack>().ToList();
        int removed = 0;
        foreach (var track in allTracks)
        {
            if (string.IsNullOrEmpty(track.FilePath)) continue;
            if (System.IO.File.Exists(track.FilePath)) continue;
            // Only consider tracks that belong to a successfully scanned root.
            if (!normalizedRoots.Any(root => PathContainment.IsWithin(track.FilePath, root))) continue;
            _db.Delete<MusicTrack>(track.Id);
            removed++;
        }
        if (removed > 0)
            _logger.LogInformation("Removed {Count} tracks whose files no longer exist (within scanned roots)", removed);
    }

    public int InsertTrack(MusicTrack track)
    {
        using var _ = LockIfNeeded();
        return _db.Insert(track);
    }

    public void UpdateTrack(MusicTrack track)
    {
        using var _ = LockIfNeeded();
        _db.Update(track);
    }

    public void DeleteTrack(int id)
    {
        using var _ = LockIfNeeded();
        _db.Delete<MusicTrack>(id);
    }

    public int GetTrackCount()
    {
        using var _ = LockIfNeeded();
        return _db.Table<MusicTrack>().Count(t => !t.IsHidden);
    }

    public int GetFavoriteCount()
    {
        using var _ = LockIfNeeded();
        return _db.Table<MusicTrack>().Count(t => !t.IsHidden && t.IsFavorite);
    }

    public int GetFolderCount()
    {
        using var _ = LockIfNeeded();
        return _db.Table<MusicTrack>().Where(t => !t.IsHidden).Select(t => System.IO.Path.GetDirectoryName(t.FilePath)).Distinct().Count();
    }

    public int GetRecentPlayCount()
    {
        using var _ = LockIfNeeded();
        return _db.Table<MusicTrack>().Count(t => !t.IsHidden && t.DateLastPlayed > 0);
    }

    public int GetRecentAddCount()
    {
        using var _ = LockIfNeeded();
        long thirtyDaysAgo = DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeSeconds();
        return _db.Table<MusicTrack>().Count(t => !t.IsHidden && t.DateAdded > thirtyDaysAgo);
    }

    public int GetMostPlayedCount()
    {
        using var _ = LockIfNeeded();
        return _db.Table<MusicTrack>().Count(t => !t.IsHidden && t.PlayCount > 0);
    }

    public (int TrackCount, int FolderCount, int FavoriteCount, int RecentPlayCount, int RecentAddCount, int MostPlayedCount) GetAllCounts()
    {
        using var _ = LockIfNeeded();
        var managedPaths = GetManagedFolderPathsLocked();
        if (managedPaths.Count == 0)
            return (0, 0, 0, 0, 0, 0);

        // Build path conditions for SQL queries
        var pathConditions = managedPaths.Select((p, i) => $"FilePath LIKE ? || '%'").ToList();
        string whereClause = $"IsHidden = 0 AND ({string.Join(" OR ", pathConditions)})";
        var parameters = managedPaths.Select((p, i) => (object)p).ToArray();

        // Track count
        int trackCount = _db.ExecuteScalar<int>($"SELECT COUNT(*) FROM tracks WHERE {whereClause}", parameters);

        // Folder count
        int folderCount = managedPaths.Count;

        // Favorite count
        int favoriteCount = _db.ExecuteScalar<int>($"SELECT COUNT(*) FROM tracks WHERE {whereClause} AND IsFavorite = 1", parameters);

        // Recent play count
        int recentPlayCount = _db.ExecuteScalar<int>($"SELECT COUNT(*) FROM tracks WHERE {whereClause} AND DateLastPlayed > 0", parameters);

        // Recent add count
        long thirtyDaysAgo = DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeSeconds();
        int recentAddCount = _db.ExecuteScalar<int>($"SELECT COUNT(*) FROM tracks WHERE {whereClause} AND DateAdded > {thirtyDaysAgo}", parameters);

        // Most played count
        int mostPlayedCount = _db.ExecuteScalar<int>($"SELECT COUNT(*) FROM tracks WHERE {whereClause} AND PlayCount > 0", parameters);

        return (trackCount, folderCount, favoriteCount, recentPlayCount, recentAddCount, mostPlayedCount);
    }

    public Dictionary<string, int> GetFolderTrackCounts()
    {
        using var _ = LockIfNeeded();
        var managedPaths = GetManagedFolderPathsLocked();
        var tracks = _db.Table<MusicTrack>().Select(t => t.FilePath).ToList();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in tracks)
        {
            if (managedPaths.Count > 0 && !managedPaths.Any(mp => PathContainment.IsWithin(p, mp))) continue;
            var dir = System.IO.Path.GetDirectoryName(p);
            if (string.IsNullOrEmpty(dir)) continue;
            if (counts.ContainsKey(dir)) counts[dir]++;
            else counts[dir] = 1;
        }
        return counts;
    }

    /// <summary>
    /// Aggregates of every managed folder (all tracks below it, including the
    /// sub folders): track count, total duration, newest year and newest
    /// "date added" - the information the folder list can be sorted by.
    /// </summary>
    public Dictionary<string, FolderAggregate> GetFolderAggregates()
    {
        using var _ = LockIfNeeded();
        var managedPaths = GetManagedFolderPathsLocked();
        var result = new Dictionary<string, FolderAggregate>(StringComparer.OrdinalIgnoreCase);

        if (managedPaths.Count == 0) return result;

        var rows = _db.Query<FolderAggregateRow>(
            "SELECT FilePath AS FilePath, Duration AS Duration, Year AS Year, DateAdded AS DateAdded " +
            "FROM tracks WHERE IsHidden = 0");

        foreach (var row in rows)
        {
            if (string.IsNullOrEmpty(row.FilePath)) continue;

            foreach (string managed in managedPaths)
            {
                if (!PathContainment.IsWithin(row.FilePath, managed)) continue;

                if (!result.TryGetValue(managed, out FolderAggregate? aggregate))
                {
                    aggregate = new FolderAggregate();
                    result[managed] = aggregate;
                }

                aggregate.TrackCount++;
                aggregate.TotalDuration += row.Duration;
                if (row.Year > aggregate.NewestYear) aggregate.NewestYear = row.Year;
                if (row.DateAdded > aggregate.NewestDateAdded) aggregate.NewestDateAdded = row.DateAdded;
                break;
            }
        }

        return result;
    }

    public Dictionary<int, int> GetAllPlaylistTrackCounts()
    {
        using var _ = LockIfNeeded();
        var managedPaths = _db.Table<ManagedMusicFolder>()
            .Where(f => f.Enabled)
            .Select(f => f.Path)
            .ToList();

        if (managedPaths.Count == 0)
            return new Dictionary<int, int>();

        var all = _db.Table<PlaylistTrack>().ToList();
        var trackValidCache = new Dictionary<int, bool>();
        var counts = new Dictionary<int, int>();

        foreach (var pt in all)
        {
            if (!trackValidCache.TryGetValue(pt.TrackId, out bool isValid))
            {
                var track = _db.Table<MusicTrack>().FirstOrDefault(t => t.Id == pt.TrackId);
                isValid = track != null
                    && !track.IsHidden
                    && !string.IsNullOrEmpty(track.FilePath)
                    && managedPaths.Any(mp => PathContainment.IsWithin(track.FilePath, mp));
                trackValidCache[pt.TrackId] = isValid;
            }

            if (!isValid) continue;

            if (counts.ContainsKey(pt.PlaylistId)) counts[pt.PlaylistId]++;
            else counts[pt.PlaylistId] = 1;
        }
        return counts;
    }

    public int InsertOrIgnoreTrack(MusicTrack track)
    {
        using var _ = LockIfNeeded();
        var existing = GetTrackByPathLocked(track.FilePath);
        if (existing == null) return _db.Insert(track);

        existing.Title = track.Title;
        existing.Artist = track.Artist;
        existing.Album = track.Album;
        existing.AlbumArtist = track.AlbumArtist;
        existing.Genre = track.Genre;
        existing.Year = track.Year;
        existing.TrackNumber = track.TrackNumber;
        existing.DiscNumber = track.DiscNumber;
        existing.Duration = track.Duration;
        existing.FileSize = track.FileSize;
        existing.Bitrate = track.Bitrate;
        existing.SampleRate = track.SampleRate;
        existing.Channels = track.Channels;
        existing.FolderPath = track.FolderPath;
        existing.DateModified = track.DateModified;
        if (!string.IsNullOrEmpty(track.AlbumArtPath))
            existing.AlbumArtPath = track.AlbumArtPath;
        _db.Update(existing);
        return existing.Id;
    }

    public void BeginTransaction()
    {
        EnterTransaction();
        try { _db.BeginTransaction(); }
        catch { ExitTransaction(); throw; }
    }

    public void Commit()
    {
        if (_txOwnerThreadId != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Commit called by non-owner thread.");
        try { _db.Commit(); }
        finally { ExitTransaction(); }
    }

    public void Rollback()
    {
        if (_txOwnerThreadId != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Rollback called by non-owner thread.");
        try { _db.Rollback(); } catch { }
        finally { ExitTransaction(); }
    }

    public void ExecuteInTransaction(Action action)
    {
        BeginTransaction();
        try
        {
            action();
            Commit();
        }
        catch
        {
            try { Rollback(); } catch { }
            throw;
        }
    }

    public T ExecuteInTransaction<T>(Func<T> func)
    {
        BeginTransaction();
        try
        {
            var result = func();
            Commit();
            return result;
        }
        catch
        {
            try { Rollback(); } catch { }
            throw;
        }
    }

    // Playlists
    public List<Playlist> GetAllPlaylists()
    {
        using var _ = LockIfNeeded();
        return _db.Table<Playlist>().OrderBy(p => p.SortOrder).ToList();
    }

    public Playlist? GetPlaylist(int id)
    {
        using var _ = LockIfNeeded();
        return _db.Table<Playlist>().FirstOrDefault(p => p.Id == id);
    }

    public int InsertPlaylist(Playlist playlist)
    {
        using var _ = LockIfNeeded();
        return _db.Insert(playlist);
    }

    public void UpdatePlaylist(Playlist playlist)
    {
        using var _ = LockIfNeeded();
        _db.Update(playlist);
    }

    public void DeletePlaylist(int id)
    {
        using var _ = LockIfNeeded();
        _db.Table<PlaylistTrack>().Where(pt => pt.PlaylistId == id).Delete();
        _db.Delete<Playlist>(id);
    }

    public List<MusicTrack> GetPlaylistTracks(int playlistId)
    {
        using var _ = LockIfNeeded();
        var managedPaths = _db.Table<ManagedMusicFolder>()
            .Where(f => f.Enabled)
            .Select(f => f.Path)
            .ToList();

        if (managedPaths.Count == 0)
            return new List<MusicTrack>();

        var trackIds = _db.Table<PlaylistTrack>()
            .Where(pt => pt.PlaylistId == playlistId)
            .OrderBy(pt => pt.Position)
            .Select(pt => pt.TrackId)
            .ToList();

        return trackIds.Select(id => _db.Table<MusicTrack>().FirstOrDefault(t => t.Id == id))
            .Where(t => t != null
                && !t.IsHidden
                && !string.IsNullOrEmpty(t.FilePath)
                && managedPaths.Any(mp => PathContainment.IsWithin(t.FilePath, mp)))
            .Cast<MusicTrack>()
            .ToList();
    }

    public void AddTrackToPlaylist(int playlistId, int trackId, int position)
    {
        using var _ = LockIfNeeded();
        _db.Insert(new PlaylistTrack
        {
            PlaylistId = playlistId,
            TrackId = trackId,
            Position = position
        });
    }

    public void RemoveTrackFromPlaylist(int playlistId, int trackId)
    {
        using var _ = LockIfNeeded();
        _db.Table<PlaylistTrack>()
            .Where(pt => pt.PlaylistId == playlistId && pt.TrackId == trackId)
            .Delete();
    }

    // Managed Folders
    public List<ManagedMusicFolder> GetManagedFolders()
    {
        using var _ = LockIfNeeded();
        return _db.Table<ManagedMusicFolder>().Where(f => f.Enabled).OrderBy(f => f.Name).ToList();
    }

    public List<ManagedMusicFolder> GetAllManagedFolders()
    {
        using var _ = LockIfNeeded();
        return _db.Table<ManagedMusicFolder>().OrderBy(f => f.Name).ToList();
    }

    public ManagedMusicFolder? GetManagedFolder(string path)
    {
        using var _ = LockIfNeeded();
        return _db.Table<ManagedMusicFolder>().FirstOrDefault(f => f.Path == path);
    }

    public int AddManagedFolder(ManagedMusicFolder folder)
    {
        using var _ = LockIfNeeded();
        var existing = _db.Table<ManagedMusicFolder>().FirstOrDefault(f => f.Path == folder.Path);
        if (existing != null) return existing.Id;
        return _db.Insert(folder);
    }

    public void RemoveManagedFolder(int id)
    {
        using var _ = LockIfNeeded();
        _db.Delete<ManagedMusicFolder>(id);
    }

    public List<MusicTrack> RemoveManagedFolderAndCleanTracks(int id)
    {
        using var _ = LockIfNeeded();
        var folder = _db.Table<ManagedMusicFolder>().FirstOrDefault(f => f.Id == id);
        if (folder is null)
            return new List<MusicTrack>();

        var removedTracks = new List<MusicTrack>();
        _db.RunInTransaction(() =>
        {
            _db.Delete(folder);

            var managedPaths = _db.Table<ManagedMusicFolder>()
                .Where(f => f.Enabled)
                .Select(f => f.Path)
                .ToList();

            foreach (var track in _db.Table<MusicTrack>().ToList())
            {
                if (!string.IsNullOrWhiteSpace(track.FilePath)
                    && managedPaths.Any(path => PathContainment.IsWithin(track.FilePath, path)))
                    continue;

                removedTracks.Add(track);
                _db.Table<PlaylistTrack>().Where(item => item.TrackId == track.Id).Delete();
                _db.Table<QueueItem>().Where(item => item.TrackId == track.Id).Delete();
                _db.Table<AlbumArtRecord>().Where(record => record.TrackId == track.Id).Delete();
                _db.Delete<MusicTrack>(track.Id);
            }

            var removedPaths = removedTracks
                .Where(track => !string.IsNullOrWhiteSpace(track.FilePath))
                .Select(track => track.FilePath)
                .ToList();
            if (removedPaths.Count > 0)
            {
                foreach (var binding in _db.Table<LyricBinding>().ToList())
                {
                    if (removedPaths.Any(path => PathContainment.IsWithin(binding.TrackPath, path)))
                        _db.Delete<LyricBinding>(binding.Id);
                }
            }
        });

        _logger.LogInformation(
            "Removed managed folder {Folder} and purged {TrackCount} unowned tracks",
            folder.Path,
            removedTracks.Count);
        return removedTracks;
    }

    public void UpdateManagedFolderLastScan(int id)
    {
        using var _ = LockIfNeeded();
        _db.Execute("UPDATE managed_folders SET LastScanDate = ? WHERE Id = ?",
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(), id);
    }

    // Queue
    public List<MusicTrack> GetQueue()
    {
        using var _ = LockIfNeeded();
        var items = _db.Table<QueueItem>().OrderBy(q => q.Position).ToList();
        var managedPaths = GetManagedFolderPathsLocked();
        return items.Select(i => _db.Table<MusicTrack>().FirstOrDefault(t => t.Id == i.TrackId))
            .Where(t => t != null && IsTrackInManagedFolderLocked(t!, managedPaths))
            .Cast<MusicTrack>()
            .ToList();
    }

    public void SaveQueue(List<QueueItem> items)
    {
        using var _ = LockIfNeeded();
        _db.BeginTransaction();
        try
        {
            _db.DeleteAll<QueueItem>();
            _db.InsertAll(items);
            _db.Commit();
        }
        catch
        {
            try { _db.Rollback(); } catch { }
            throw;
        }
    }

    // Favorites
    public List<MusicTrack> GetFavoriteTracks()
    {
        using var _ = LockIfNeeded();
        var managedPaths = GetManagedFolderPathsLocked();
        if (managedPaths.Count == 0) return new List<MusicTrack>();

        var candidates = _db.Query<MusicTrack>(
            "SELECT * FROM tracks WHERE IsHidden = 0 AND IsFavorite = 1 ORDER BY Title COLLATE NOCASE");

        return candidates
            .Where(t => IsTrackInManagedFolderLocked(t, managedPaths))
            .OrderBy(t => t.Title)
            .ToList();
    }

    public void ToggleFavorite(int trackId)
    {
        using var _ = LockIfNeeded();
        var track = _db.Table<MusicTrack>().FirstOrDefault(t => t.Id == trackId);
        if (track != null)
        {
            track.IsFavorite = !track.IsFavorite;
            _db.Update(track);
        }
    }

    // Recent/Most played
    public List<MusicTrack> GetRecentPlay(int limit = 50)
    {
        if (limit <= 0) return new List<MusicTrack>();

        using var _ = LockIfNeeded();
        var managedPaths = GetManagedFolderPathsLocked();
        if (managedPaths.Count == 0) return new List<MusicTrack>();

        var result = new List<MusicTrack>(limit);
        int batchSize = Math.Max(limit * 2, 50);
        int offset = 0;

        while (result.Count < limit)
        {
            var batch = _db.Query<MusicTrack>(
                "SELECT * FROM tracks WHERE IsHidden = 0 AND DateLastPlayed > 0 ORDER BY DateLastPlayed DESC LIMIT ? OFFSET ?",
                batchSize, offset);

            if (batch.Count == 0) break;
            offset += batch.Count;

            foreach (var track in batch)
            {
                if (IsTrackInManagedFolderLocked(track, managedPaths))
                {
                    result.Add(track);
                    if (result.Count >= limit) break;
                }
            }

            if (batch.Count < batchSize) break;
        }

        return result;
    }

    public List<MusicTrack> GetMostPlay(int limit = 50)
    {
        if (limit <= 0) return new List<MusicTrack>();

        using var _ = LockIfNeeded();
        var managedPaths = GetManagedFolderPathsLocked();
        if (managedPaths.Count == 0) return new List<MusicTrack>();

        var result = new List<MusicTrack>(limit);
        int batchSize = Math.Max(limit * 2, 50);
        int offset = 0;

        while (result.Count < limit)
        {
            var batch = _db.Query<MusicTrack>(
                "SELECT * FROM tracks WHERE IsHidden = 0 AND PlayCount > 0 ORDER BY PlayCount DESC LIMIT ? OFFSET ?",
                batchSize, offset);

            if (batch.Count == 0) break;
            offset += batch.Count;

            foreach (var track in batch)
            {
                if (IsTrackInManagedFolderLocked(track, managedPaths))
                {
                    result.Add(track);
                    if (result.Count >= limit) break;
                }
            }

            if (batch.Count < batchSize) break;
        }

        return result;
    }

    public List<MusicTrack> GetRecentAdd(int limit = 50)
    {
        if (limit <= 0) return new List<MusicTrack>();

        using var _ = LockIfNeeded();
        var managedPaths = GetManagedFolderPathsLocked();
        if (managedPaths.Count == 0) return new List<MusicTrack>();

        var result = new List<MusicTrack>(limit);
        int batchSize = Math.Max(limit * 2, 50);
        int offset = 0;

        while (result.Count < limit)
        {
            var batch = _db.Query<MusicTrack>(
                "SELECT * FROM tracks WHERE IsHidden = 0 ORDER BY DateAdded DESC LIMIT ? OFFSET ?",
                batchSize, offset);

            if (batch.Count == 0) break;
            offset += batch.Count;

            foreach (var track in batch)
            {
                if (IsTrackInManagedFolderLocked(track, managedPaths))
                {
                    result.Add(track);
                    if (result.Count >= limit) break;
                }
            }

            if (batch.Count < batchSize) break;
        }

        return result;
    }

    // Helper: get managed folder paths (lock-free internal; caller must hold lock)
    private List<string> GetManagedFolderPathsLocked()
    {
        return _db.Table<ManagedMusicFolder>()
            .Where(f => f.Enabled)
            .Select(f => f.Path)
            .ToList();
    }

    // Helper: check if track belongs to a managed folder
    private static bool IsTrackInManagedFolderLocked(MusicTrack track, List<string> managedPaths)
    {
        if (string.IsNullOrEmpty(track.FilePath)) return false;
        return managedPaths.Any(mp => PathContainment.IsWithin(track.FilePath, mp));
    }

    // Public helper used by external callers (locks internally)
    public List<string> GetManagedFolderPaths()
    {
        using var _ = LockIfNeeded();
        return GetManagedFolderPathsLocked();
    }

    public bool IsTrackInManagedFolder(MusicTrack track, List<string> managedPaths)
    {
        return IsTrackInManagedFolderLocked(track, managedPaths);
    }

    // Hidden folders
    public List<HiddenFolder> GetHiddenFolders()
    {
        using var _ = LockIfNeeded();
        return _db.Table<HiddenFolder>().ToList();
    }

    public void AddHiddenFolder(string path)
    {
        using var _ = LockIfNeeded();
        _db.Insert(new HiddenFolder { FolderPath = path });
    }

    public void RemoveHiddenFolder(string path)
    {
        using var _ = LockIfNeeded();
        _db.Table<HiddenFolder>().Where(h => h.FolderPath == path).Delete();
    }

    // Settings
    public string GetSetting(string key, string defaultValue = "")
    {
        using var _ = LockIfNeeded();
        var setting = _db.Table<Setting>().FirstOrDefault(s => s.Key == key);
        return setting?.Value ?? defaultValue;
    }

    public void SetSetting(string key, string value)
    {
        using var _ = LockIfNeeded();
        var existing = _db.Table<Setting>().FirstOrDefault(s => s.Key == key);
        if (existing != null)
        {
            existing.Value = value;
            _db.Update(existing);
        }
        else
        {
            _db.Insert(new Setting { Key = key, Value = value });
        }
    }

    public int GetSettingInt(string key, int defaultValue = 0)
    {
        using var _ = LockIfNeeded();
        var value = GetSettingLocked(key, defaultValue.ToString());
        return int.TryParse(value, out int result) ? result : defaultValue;
    }

    public bool GetSettingBool(string key, bool defaultValue = false)
    {
        using var _ = LockIfNeeded();
        var value = GetSettingLocked(key, defaultValue.ToString());
        return bool.TryParse(value, out bool result) ? result : defaultValue;
    }

    public float GetSettingFloat(string key, float defaultValue = 0f)
    {
        using var _ = LockIfNeeded();
        var value = GetSettingLocked(key, defaultValue.ToString());
        return float.TryParse(value, out float result) ? result : defaultValue;
    }

    private string GetSettingLocked(string key, string defaultValue)
    {
        var setting = _db.Table<Setting>().FirstOrDefault(s => s.Key == key);
        return setting?.Value ?? defaultValue;
    }

    // Lyrics
    public LyricBinding? GetLyricBinding(string trackPath)
    {
        using var _ = LockIfNeeded();
        return _db.Table<LyricBinding>().FirstOrDefault(l => l.TrackPath == trackPath);
    }

    public void SaveLyricBinding(LyricBinding binding)
    {
        using var _ = LockIfNeeded();
        _db.InsertOrReplace(binding);
    }

    // Search
    public List<MusicTrack> SearchTracks(string query)
    {
        using var _ = LockIfNeeded();
        var managedPaths = GetManagedFolderPathsLocked();
        if (managedPaths.Count == 0)
            return new List<MusicTrack>();

        var lowerQuery = query.ToLower();
        return _db.Table<MusicTrack>()
            .Where(t => !t.IsHidden && (t.Title.ToLower().Contains(lowerQuery) ||
                        t.Artist.ToLower().Contains(lowerQuery) ||
                        t.Album.ToLower().Contains(lowerQuery)))
            .OrderBy(t => t.Title)
            .ToList()
            .Where(t => IsTrackInManagedFolderLocked(t, managedPaths))
            .ToList();
    }

    // Albums
    public List<string> GetAllAlbums()
    {
        using var _ = LockIfNeeded();
        return _db.Table<MusicTrack>()
            .Where(t => !t.IsHidden && !string.IsNullOrEmpty(t.Album))
            .Select(t => t.Album)
            .Distinct()
            .OrderBy(a => a)
            .ToList();
    }

    /// <summary>
    /// Returns the album cards (one representative track per album) in a single
    /// pass over the table.
    ///
    /// The previous implementation asked for every album separately, and each
    /// of those calls read the whole table: listing the albums therefore cost
    /// O(albums × tracks) row materialisations.
    /// </summary>
    public List<MusicTrack> GetAlbumCards()
    {
        using var _ = LockIfNeeded();

        var rows = _db.Query<AlbumCardRow>(
            "SELECT Id AS Id, Album AS Album, Artist AS Artist, TrackNumber AS TrackNumber, " +
            "Title AS Title, FilePath AS FilePath, AlbumArtPath AS AlbumArtPath, Duration AS Duration, " +
            "Year AS Year, FileSize AS FileSize, DateAdded AS DateAdded " +
            "FROM tracks WHERE IsHidden = 0 AND Album IS NOT NULL AND TRIM(Album) <> ''");

        if (rows.Count == 0) return new List<MusicTrack>();

        var cards = new List<MusicTrack>(rows.Count);
        foreach (var group in rows.GroupBy(r => (r.Album ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var representative = group
                .OrderBy(r => r.TrackNumber)
                .ThenBy(r => r.Title ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(r => r.FilePath ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .First();

            string albumName = group.Key;
            string artist = group
                .Where(r => !string.IsNullOrWhiteSpace(r.Artist))
                .GroupBy(r => (r.Artist ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .FirstOrDefault()?.Key ?? string.Empty;

            cards.Add(new MusicTrack
            {
                Id = representative.Id,
                Title = representative.Title ?? string.Empty,
                Album = albumName,
                Artist = artist,
                AlbumArtist = artist,
                AlbumArtPath = representative.AlbumArtPath ?? string.Empty,
                FilePath = representative.FilePath ?? string.Empty,
                Duration = representative.Duration,
                TrackNumber = representative.TrackNumber,
                // Real aggregates of the album - used when the album cards are
                // sorted by track count, total duration or newest year.
                CardTrackCount = group.Count(),
                CardTotalDuration = group.Sum(r => r.Duration),
                CardNewestYear = group.Max(r => r.Year),
                CardNewestDateAdded = group.Max(r => r.DateAdded)
            });
        }

        cards.Sort((a, b) => string.Compare(a.Album, b.Album, StringComparison.CurrentCultureIgnoreCase));
        return cards;
    }

    public List<MusicTrack> GetAlbumTracks(string album)
    {
        using var _ = LockIfNeeded();
        var key = album.Trim();

        // Indexed lookup first; the trimmed comparison is only needed for the
        // rare rows whose album name carries surrounding whitespace.
        var fast = _db.Query<MusicTrack>(
            "SELECT * FROM tracks WHERE IsHidden = 0 AND Album = ? COLLATE NOCASE ORDER BY TrackNumber",
            key).ToList();
        if (fast.Count > 0) return fast;

        return _db.Table<MusicTrack>()
            .ToList()
            .Where(t => !t.IsHidden && string.Equals(t.Album?.Trim(), key, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.TrackNumber)
            .ToList();
    }

    public string GetAlbumArtist(string album)
    {
        using var _ = LockIfNeeded();
        var key = album.Trim();

        var fast = _db.Query<AlbumArtistRow>(
            "SELECT Artist AS Artist, COUNT(*) AS TrackCount FROM tracks " +
            "WHERE IsHidden = 0 AND Artist IS NOT NULL AND TRIM(Artist) <> '' AND Album = ? COLLATE NOCASE " +
            "GROUP BY Artist COLLATE NOCASE ORDER BY TrackCount DESC LIMIT 1", key).ToList();
        if (fast.Count > 0) return fast[0].Artist?.Trim() ?? "Unknown Artist";

        return _db.Table<MusicTrack>()
            .ToList()
            .Where(t => !t.IsHidden && string.Equals(t.Album?.Trim(), key, StringComparison.OrdinalIgnoreCase)
                     && !string.IsNullOrEmpty(t.Artist))
            .GroupBy(t => t.Artist)
            .OrderByDescending(g => g.Count())
            .FirstOrDefault()?.Key ?? "Unknown Artist";
    }

    public static MusicTrack? PickCanonicalTrack(IEnumerable<MusicTrack> tracks)
    {
        return tracks
            .OrderBy(t => t.TrackNumber)
            .ThenBy(t => t.Title ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(t => t.FilePath ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    public (List<MusicTrack> Tracks, string Artist) GetAlbumDetail(string album)
    {
        using var _ = LockIfNeeded();
        var key = album.Trim();
        var managedPaths = _db.Table<ManagedMusicFolder>()
            .Where(f => f.Enabled)
            .Select(f => f.Path)
            .ToList();

        var candidates = _db.Query<MusicTrack>(
            "SELECT * FROM tracks WHERE IsHidden = 0 AND Album = ? COLLATE NOCASE ORDER BY TrackNumber, Title",
            key).ToList();
        if (candidates.Count == 0)
        {
            candidates = _db.Table<MusicTrack>()
                .ToList()
                .Where(t => !t.IsHidden && string.Equals(t.Album?.Trim(), key, StringComparison.OrdinalIgnoreCase))
                .OrderBy(t => t.TrackNumber)
                .ThenBy(t => t.Title ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(t => t.FilePath ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var tracks = candidates
            .Where(t => !string.IsNullOrEmpty(t.FilePath) && managedPaths.Any(mp => PathContainment.IsWithin(t.FilePath, mp)))
            .OrderBy(t => t.TrackNumber)
            .ThenBy(t => t.Title ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(t => t.FilePath ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var artist = tracks
            .Where(t => !string.IsNullOrWhiteSpace(t.Artist))
            .GroupBy(t => t.Artist.Trim(), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .FirstOrDefault()?.Key ?? "Unknown Artist";
        return (tracks, artist);
    }

    // Artists
    public List<string> GetAllArtists()
    {
        using var _ = LockIfNeeded();
        var all = _db.Table<MusicTrack>()
            .Where(t => !t.IsHidden && !string.IsNullOrEmpty(t.Artist))
            .Select(t => t.Artist)
            .ToList();

        return all
            .GroupBy(a => a.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => g
                .GroupBy(x => x)
                .OrderByDescending(x => x.Count())
                .ThenBy(x => x.Key, StringComparer.Ordinal)
                .First().Key)
            .OrderBy(a => a)
            .ToList();
    }

    /// <summary>
    /// One card per artist, with the real aggregates of the artist (track count,
    /// total duration, newest year, newest "date added").
    ///
    /// The plain <see cref="GetAllArtists"/> only returns the names, which would
    /// leave the artist cards without the information the artist grid sorts by.
    /// </summary>
    public List<MusicTrack> GetArtistCards()
    {
        using var _ = LockIfNeeded();
        var rows = _db.Query<GroupCardRow>(
            "SELECT Artist AS Name, Album AS Album, Duration AS Duration, Year AS Year, DateAdded AS DateAdded " +
            "FROM tracks WHERE IsHidden = 0 AND Artist IS NOT NULL AND TRIM(Artist) <> ''");

        var cards = new List<MusicTrack>();
        foreach (var group in rows.GroupBy(r => (r.Name ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase))
        {
            cards.Add(new MusicTrack
            {
                Artist = group.Key,
                Album = group.First().Album ?? string.Empty,
                Duration = group.Sum(r => r.Duration),
                CardTrackCount = group.Count(),
                CardTotalDuration = group.Sum(r => r.Duration),
                CardNewestYear = group.Max(r => r.Year),
                CardNewestDateAdded = group.Max(r => r.DateAdded)
            });
        }

        cards.Sort((a, b) => string.Compare(a.Artist, b.Artist, StringComparison.CurrentCultureIgnoreCase));
        return cards;
    }

    /// <summary>One card per genre, with the real aggregates of the genre.</summary>
    public List<MusicTrack> GetGenreCards()
    {
        using var _ = LockIfNeeded();
        var rows = _db.Query<GroupCardRow>(
            "SELECT Genre AS Name, Album AS Album, Duration AS Duration, Year AS Year, DateAdded AS DateAdded " +
            "FROM tracks WHERE IsHidden = 0 AND Genre IS NOT NULL AND TRIM(Genre) <> ''");

        var cards = new List<MusicTrack>();
        foreach (var group in rows.GroupBy(r => (r.Name ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase))
        {
            cards.Add(new MusicTrack
            {
                Genre = group.Key,
                Album = group.First().Album ?? string.Empty,
                Duration = group.Sum(r => r.Duration),
                CardTrackCount = group.Count(),
                CardTotalDuration = group.Sum(r => r.Duration),
                CardNewestYear = group.Max(r => r.Year),
                CardNewestDateAdded = group.Max(r => r.DateAdded)
            });
        }

        cards.Sort((a, b) => string.Compare(a.Genre, b.Genre, StringComparison.CurrentCultureIgnoreCase));
        return cards;
    }

    public List<MusicTrack> GetArtistTracks(string artist)
    {
        using var _ = LockIfNeeded();
        var key = artist.Trim();
        var managedPaths = _db.Table<ManagedMusicFolder>()
            .Where(f => f.Enabled)
            .Select(f => f.Path)
            .ToList();

        var candidates = _db.Query<MusicTrack>(
            "SELECT * FROM tracks WHERE IsHidden = 0 AND Artist = ? COLLATE NOCASE ORDER BY Album, TrackNumber",
            key).ToList();
        if (candidates.Count == 0)
        {
            candidates = _db.Table<MusicTrack>()
                .ToList()
                .Where(t => !t.IsHidden && string.Equals(t.Artist?.Trim(), key, StringComparison.OrdinalIgnoreCase))
                .OrderBy(t => t.Album)
                .ThenBy(t => t.TrackNumber)
                .ToList();
        }

        return candidates
            .Where(t => !string.IsNullOrEmpty(t.FilePath) && managedPaths.Any(mp => PathContainment.IsWithin(t.FilePath, mp)))
            .OrderBy(t => t.Album)
            .ThenBy(t => t.TrackNumber)
            .ToList();
    }

    public List<MusicTrack> GetArtistDetailTracks(string artistName)
    {
        using var _ = LockIfNeeded();
        var key = NormalizeArtistName(artistName);
        if (string.IsNullOrEmpty(key)) return new List<MusicTrack>();

        var managedPaths = _db.Table<ManagedMusicFolder>()
            .Where(f => f.Enabled)
            .Select(f => f.Path)
            .ToList();

        if (managedPaths.Count == 0) return new List<MusicTrack>();

        // Build path conditions for SQL using positional parameters
        var pathConditions = managedPaths.Select((p, i) => $"FilePath LIKE ? || '%'").ToList();
        string pathWhere = string.Join(" OR ", pathConditions);
        
        string sql = $@"
            SELECT * FROM tracks 
            WHERE IsHidden = 0 
            AND ({pathWhere})
            AND (
                LOWER(TRIM(Artist)) = ?
                OR LOWER(TRIM(AlbumArtist)) = ?
                OR LOWER(TRIM(Artist)) LIKE ? || ',%'
                OR LOWER(TRIM(Artist)) LIKE '%, ' || ?
                OR LOWER(TRIM(AlbumArtist)) LIKE ? || ',%'
                OR LOWER(TRIM(AlbumArtist)) LIKE '%, ' || ?
            )
            ORDER BY Album, TrackNumber";

        var parameters = new List<object>();
        foreach (var p in managedPaths) parameters.Add(p);
        // Add artist parameter 6 times
        for (int i = 0; i < 6; i++) parameters.Add(key);

        var candidates = _db.Query<MusicTrack>(sql, parameters.ToArray());

        // Apply exact PathContainment check for accuracy
        return candidates
            .Where(t => !string.IsNullOrEmpty(t.FilePath) && managedPaths.Any(mp => PathContainment.IsWithin(t.FilePath, mp)))
            .OrderBy(t => t.Album)
            .ThenBy(t => t.TrackNumber)
            .ToList();
    }

    private static string NormalizeArtistName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        return name.Trim().ToLowerInvariant()
            .Replace(" feat.", ",").Replace("feat.", ",")
            .Replace(" feat ", ",").Replace(" ft.", ",")
            .Replace("ft. ", ",").Replace(" ft ", ",")
            .Replace("featuring", ",")
            .Replace(" feats", ",")
            .Trim(',', ' ');
    }

    private static bool ArtistFieldMatches(string field, string key)
    {
        if (string.IsNullOrWhiteSpace(field)) return false;
        if (field.Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) return true;

        var tokens = field.Split(new[] { ',', '&', ';', '/', '+', '\\' }, StringSplitOptions.RemoveEmptyEntries)
                          .Select(t => t.Trim().Trim(',', ' '));
        return tokens.Any(tok =>
            tok.Equals(key, StringComparison.OrdinalIgnoreCase) ||
            tok.StartsWith(key + " ", StringComparison.OrdinalIgnoreCase));
    }

    // Genres
    public List<string> GetAllGenres()
    {
        using var _ = LockIfNeeded();
        var managedPaths = _db.Table<ManagedMusicFolder>()
            .Where(f => f.Enabled)
            .Select(f => f.Path)
            .ToList();
        
        if (managedPaths.Count == 0) return new List<string>();

        var pathConditions = managedPaths.Select((p, i) => $"FilePath LIKE ? || '%'").ToList();
        string whereClause = $"IsHidden = 0 AND Genre IS NOT NULL AND TRIM(Genre) <> '' AND ({string.Join(" OR ", pathConditions)})";
        var parameters = managedPaths.Select((p, i) => (object)p).ToArray();

        var genreRows = _db.Query<GenreNameRow>($"SELECT DISTINCT Genre AS Name FROM tracks WHERE {whereClause} ORDER BY Genre", parameters);
        
        return genreRows
            .Select(r => r.Name)
            .Where(g => !string.IsNullOrEmpty(g))
            .ToList();
    }

    public List<MusicTrack> GetGenreTracks(string genre)
    {
        using var _ = LockIfNeeded();
        var managedPaths = _db.Table<ManagedMusicFolder>()
            .Where(f => f.Enabled)
            .Select(f => f.Path)
            .ToList();
        
        if (managedPaths.Count == 0) return new List<MusicTrack>();

        var pathConditions = managedPaths.Select((p, i) => $"FilePath LIKE ? || '%'").ToList();
        string whereClause = $"IsHidden = 0 AND Genre = ? COLLATE NOCASE AND ({string.Join(" OR ", pathConditions)})";

        var parameters = new List<object>();
        parameters.Add(genre);
        foreach (var p in managedPaths) parameters.Add(p);

        var candidates = _db.Query<MusicTrack>($"SELECT * FROM tracks WHERE {whereClause} ORDER BY Artist, Album, TrackNumber", parameters.ToArray());

        return candidates
            .Where(t => !string.IsNullOrEmpty(t.FilePath) && managedPaths.Any(mp => PathContainment.IsWithin(t.FilePath, mp)))
            .ToList();
    }

    // Folders
    public List<string> GetAllFolders()
    {
        using var _ = LockIfNeeded();
        var paths = _db.Table<MusicTrack>().Where(t => !t.IsHidden).Select(t => t.FilePath).ToList();
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in paths)
        {
            var dir = System.IO.Path.GetDirectoryName(p);
            if (!string.IsNullOrEmpty(dir)) dirs.Add(dir);
        }
        return dirs.OrderBy(d => d).ToList();
    }

    public List<MusicTrack> GetFolderTracks(string folder, bool includeHidden = false)
    {
        if (string.IsNullOrWhiteSpace(folder))
            return new List<MusicTrack>();

        using var _ = LockIfNeeded();

        string cleanFolder;
        try
        {
            cleanFolder = System.IO.Path.GetFullPath(folder.Trim()).Replace('/', '\\').TrimEnd('\\');
        }
        catch
        {
            cleanFolder = folder.Trim().Replace('/', '\\').TrimEnd('\\');
        }

        if (cleanFolder.EndsWith(":", StringComparison.Ordinal))
            cleanFolder += "\\";

        // Query candidate tracks using LIKE on FilePath prefix
        string sql = includeHidden
            ? "SELECT * FROM tracks WHERE FilePath LIKE ? || '%'"
            : "SELECT * FROM tracks WHERE IsHidden = 0 AND FilePath LIKE ? || '%'";
        var candidates = _db.Query<MusicTrack>(sql, cleanFolder);

        var tracks = candidates
            .Where(t => !string.IsNullOrEmpty(t.FilePath) && PathContainment.IsWithin(t.FilePath, folder))
            .OrderBy(t => t.Title)
            .ToList();

        // Fallback for non-ASCII casing differences or uncommon path formatting in SQLite LIKE
        if (tracks.Count == 0)
        {
            var fallback = (includeHidden
                ? _db.Table<MusicTrack>()
                : _db.Table<MusicTrack>().Where(t => !t.IsHidden))
                .ToList();

            tracks = fallback
                .Where(t => !string.IsNullOrEmpty(t.FilePath) && PathContainment.IsWithin(t.FilePath, folder))
                .OrderBy(t => t.Title)
                .ToList();
        }

        return tracks;
    }

    // Internal locked helpers used by transactional callers
    private MusicTrack? GetTrackByPathLocked(string path)
    {
        var exact = _db.Table<MusicTrack>().FirstOrDefault(t => t.FilePath == path);
        if (exact != null) return exact;

        // Same canonical fallback as GetTrackByPath: scanner/dialog paths may
        // differ in case or separators from the stored path. Without this,
        // InsertOrIgnoreTrack inserts a second row for the same file (one
        // hidden, one visible) whenever casing differs.
        string key = NormalizePathKey(path);
        if (key.Length == 0) return null;
        return _db.Table<MusicTrack>().ToList()
            .FirstOrDefault(t => string.Equals(NormalizePathKey(t.FilePath), key, StringComparison.Ordinal));
    }

    /// <summary>
    /// Manual hide by path (Hidden Files → Add Files): resolves the existing
    /// library row via the canonical normalized path lookup and marks THAT row
    /// hidden. Returns false when no such row exists (file outside the added
    /// folders) — callers must not insert a replacement row in that case, so
    /// no duplicate playable entry is ever created for a hidden file.
    /// </summary>
    public bool HideTrackByPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string normalized;
        try { normalized = System.IO.Path.GetFullPath(path.Trim()); } catch { normalized = path; }
        var existing = GetTrackByPath(normalized) ?? GetTrackByPath(path);
        if (existing == null || existing.IsHidden) return false;
        existing.IsHidden = true;
        UpdateTrack(existing);
        return true;
    }

    // Album Art Records (Unified Image Loading System)
    public AlbumArtRecord? GetAlbumArtRecord(string normalizedTrackPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedTrackPath)) return null;
        using var _ = LockIfNeeded();
        return _db.Table<AlbumArtRecord>().FirstOrDefault(r => r.NormalizedTrackPath == normalizedTrackPath);
    }

    public void UpsertAlbumArtRecord(AlbumArtRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrWhiteSpace(record.NormalizedTrackPath)) return;
        using var _ = LockIfNeeded();
        var existing = _db.Table<AlbumArtRecord>().FirstOrDefault(r => r.NormalizedTrackPath == record.NormalizedTrackPath);
        if (existing == null)
        {
            _db.Insert(record);
        }
        else
        {
            _db.Update(record);
        }
    }

    public void DeleteAlbumArtRecord(string normalizedTrackPath)
    {
        if (string.IsNullOrWhiteSpace(normalizedTrackPath)) return;
        using var _ = LockIfNeeded();
        _db.Table<AlbumArtRecord>().Delete(r => r.NormalizedTrackPath == normalizedTrackPath);
    }

    public List<AlbumArtRecord> GetAllAlbumArtRecords()
    {
        using var _ = LockIfNeeded();
        return _db.Table<AlbumArtRecord>().ToList();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedDb, 1) != 0) return;
        try
        {
            Monitor.Enter(_sync);
            try { _db?.Close(); } catch (Exception ex) { try { _logger.LogError(ex, "Database close failed"); } catch { } }
            try { _db?.Dispose(); } catch (Exception ex) { try { _logger.LogError(ex, "Database dispose failed"); } catch { } }
        }
        finally
        {
            try { Monitor.Exit(_sync); } catch { }
        }
    }
}
