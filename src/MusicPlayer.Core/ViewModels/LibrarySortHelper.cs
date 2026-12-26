using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MusicPlayer.Models;

namespace MusicPlayer.ViewModels;

/// <summary>
/// The kind of list a sort is applied to. It decides which field the cards are
/// sorted by: the track title, the artist name, the album name, the genre name
/// or the folder name.
/// </summary>
public enum LibrarySortCollection
{
    Tracks,
    Artists,
    Albums,
    Genres,
    Folders
}

/// <summary>
/// Platform-agnostic canonical library sorting and criterion normalization shared across WPF and WinUI 3.
/// </summary>
public static class LibrarySortHelper
{
    public static IReadOnlyList<MusicTrack> SortItems(
        IEnumerable<MusicTrack> tracks,
        LibrarySortCollection collection,
        string librarySortOrder,
        bool isDescending)
    {
        var list = tracks as IReadOnlyList<MusicTrack> ?? tracks.ToList();
        if (list.Count < 2) return list;

        string rawOrder = (librarySortOrder ?? string.Empty).Trim().ToLowerInvariant();

        bool descending = isDescending;
        if (rawOrder == "title_za") descending = true;
        else if (rawOrder == "title_az") descending = false;

        string order = EffectiveSortCriterion(rawOrder, collection);
        StringComparer textComparer = StringComparer.CurrentCultureIgnoreCase;

        IOrderedEnumerable<MusicTrack> sorted = order switch
        {
            "date_added" => collection == LibrarySortCollection.Tracks
                ? list.OrderBy(t => t.DateAdded)
                : list.OrderBy(t => t.CardNewestDateAdded),
            "date_modified" => list.OrderBy(t => t.DateModified),
            "duration" => collection == LibrarySortCollection.Tracks
                ? list.OrderBy(t => t.Duration)
                : list.OrderBy(t => t.CardTotalDuration),
            "size" => collection == LibrarySortCollection.Tracks
                ? list.OrderBy(t => t.FileSize)
                : list.OrderBy(t => t.CardTrackCount),
            "year" => collection == LibrarySortCollection.Tracks
                ? list.OrderBy(t => t.Year)
                : list.OrderBy(t => t.CardNewestYear),
            "track_number" => list.OrderBy(t => t.TrackNumber),
            "artist" => list.OrderBy(t => t.Artist ?? string.Empty, textComparer),
            "album" => list.OrderBy(t => t.Album ?? string.Empty, textComparer),
            "folder" => list.OrderBy(t => SafeDirectoryName(t.FilePath), textComparer),
            "random" => list.OrderBy(_ => Guid.NewGuid()),
            _ => list.OrderBy(t => SortTextKey(t, collection), textComparer),
        };

        IOrderedEnumerable<MusicTrack> ordered = sorted.ThenBy(t => SortTieBreaker(t, collection));
        IEnumerable<MusicTrack> result = ordered;

        if (descending && order != "random")
        {
            result = result.Reverse();
        }

        result = MoveUnknownToEnd(result, order, collection);
        return result.ToList();
    }

    public static List<FolderItem> SortFolderItems(List<FolderItem> items, string librarySortOrder, bool isDescending)
    {
        if (items == null || items.Count < 2) return items ?? new List<FolderItem>();

        string order = EffectiveSortCriterion(librarySortOrder, LibrarySortCollection.Folders);
        IOrderedEnumerable<FolderItem> sorted = order switch
        {
            "size" => items.OrderBy(f => f.TrackCount),
            "duration" => items.OrderBy(f => f.TotalDuration),
            "year" => items.OrderBy(f => f.NewestYear),
            "date_added" => items.OrderBy(f => f.NewestDateAdded),
            "random" => items.OrderBy(_ => Guid.NewGuid()),
            _ => items.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase),
        };

        IOrderedEnumerable<FolderItem> ordered = sorted.ThenBy(f => f.Path);
        IEnumerable<FolderItem> result = ordered;

        if (isDescending && order != "random")
        {
            result = result.Reverse();
        }

        if (order is "duration" or "year" or "date_added")
        {
            var list = result.ToList();
            Func<FolderItem, bool> isUnknown = order switch
            {
                "duration" => f => f.TotalDuration == 0,
                "year" => f => f.NewestYear == 0,
                _ => f => f.NewestDateAdded == 0,
            };
            return list.Where(f => !isUnknown(f)).Concat(list.Where(isUnknown)).ToList();
        }

        return result.ToList();
    }

    public static string SortCriteriaForCollection(LibrarySortCollection collection) => collection switch
    {
        LibrarySortCollection.Artists => "title|size|duration|year|date_added|random",
        LibrarySortCollection.Albums => "title|artist|year|size|duration|date_added|random",
        LibrarySortCollection.Genres => "title|size|duration|year|date_added|random",
        LibrarySortCollection.Folders => "title|size|duration|year|date_added|random",
        _ => "title|artist|album|year|duration|size|date_added|folder|random",
    };

    public static string ApplicableSortCriteria(string scope) =>
        SortCriteriaForCollection(CollectionForScope(scope));

    public static LibrarySortCollection CollectionForScope(string scope) => scope switch
    {
        "artists" => LibrarySortCollection.Artists,
        "albums" => LibrarySortCollection.Albums,
        "genres" => LibrarySortCollection.Genres,
        "folders" => LibrarySortCollection.Folders,
        _ => LibrarySortCollection.Tracks,
    };

    public static bool IsSortCriterionApplicable(string scope, string criterion) =>
        SortCriteriaForCollection(CollectionForScope(scope))
            .Split('|')
            .Contains(criterion, StringComparer.OrdinalIgnoreCase);

    public static string EffectiveSortCriterion(string? criterion, LibrarySortCollection collection)
    {
        string order = NormalizeSortCriterion(criterion);
        bool applicable = SortCriteriaForCollection(collection)
            .Split('|')
            .Contains(order, StringComparer.OrdinalIgnoreCase);

        return applicable ? order : "title";
    }

    public static string SortCriterionDisplayName(string? criterion) => NormalizeSortCriterion(criterion) switch
    {
        "artist" => "Artist",
        "album" => "Album",
        "year" => "Year",
        "duration" => "Duration",
        "size" => "Size",
        "date_added" => "Date added",
        "folder" => "Folder",
        "random" => "Random",
        _ => "Title",
    };

    public static bool ResolveDirection(IReadOnlyDictionary<string, bool> directions, string criterion)
    {
        string key = NormalizeSortCriterion(criterion);
        return directions.TryGetValue(key, out bool descending) ? descending : DefaultSortDirection(key);
    }

    public static bool DefaultSortDirection(string? criterion) =>
        string.Equals(NormalizeSortCriterion(criterion), "date_added", StringComparison.Ordinal);

    public static string NormalizeSortCriterion(string? criterion)
    {
        string value = (criterion ?? string.Empty).Trim().ToLowerInvariant();
        return value switch
        {
            "title_az" or "title_za" or "a-z" or "z-a" or "title" => "title",
            "artist" => "artist",
            "album" => "album",
            "year" => "year",
            "duration" => "duration",
            "size" => "size",
            "date_added" => "date_added",
            "date_modified" => "date_modified",
            "folder" => "folder",
            "track_number" => "track_number",
            "random" => "random",
            _ => "title",
        };
    }

    private static string SortTieBreaker(MusicTrack track, LibrarySortCollection collection) =>
        collection == LibrarySortCollection.Tracks
            ? track.FilePath ?? track.Id.ToString()
            : SortTextKey(track, collection);

    private static IEnumerable<MusicTrack> MoveUnknownToEnd(
        IEnumerable<MusicTrack> sorted,
        string order,
        LibrarySortCollection collection)
    {
        Func<MusicTrack, bool> isUnknown = order switch
        {
            "title" => t => string.IsNullOrWhiteSpace(SortTextKey(t, collection)),
            "artist" => t => string.IsNullOrWhiteSpace(t.Artist),
            "album" => t => string.IsNullOrWhiteSpace(t.Album),
            "folder" => t => string.IsNullOrWhiteSpace(SafeDirectoryName(t.FilePath)),
            "year" => t => (collection == LibrarySortCollection.Tracks ? t.Year : t.CardNewestYear) == 0,
            "duration" => t => (collection == LibrarySortCollection.Tracks ? t.Duration : t.CardTotalDuration) == 0,
            "size" => t => (collection == LibrarySortCollection.Tracks ? t.FileSize : t.CardTrackCount) == 0,
            "date_added" => t => (collection == LibrarySortCollection.Tracks ? t.DateAdded : t.CardNewestDateAdded) == 0,
            _ => _ => false,
        };

        var list = sorted.ToList();
        if (list.Count == 0) return list;
        return list.Where(t => !isUnknown(t)).Concat(list.Where(isUnknown));
    }

    private static string SortTextKey(MusicTrack track, LibrarySortCollection collection) => collection switch
    {
        LibrarySortCollection.Artists => track.Artist ?? string.Empty,
        LibrarySortCollection.Albums => track.Album ?? string.Empty,
        LibrarySortCollection.Genres => track.Genre ?? string.Empty,
        _ => track.Title ?? string.Empty,
    };

    private static string SafeDirectoryName(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return string.Empty;
        try { return Path.GetDirectoryName(filePath) ?? string.Empty; }
        catch { return string.Empty; }
    }
}
