using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using MusicPlayer.Models;

namespace MusicPlayer.WinUI.Navigation;

/// <summary>Mutable UI projection so recycled WinUI rows can receive artwork asynchronously.</summary>
public sealed class ArtworkNavigationItem : INotifyPropertyChanged
{
    private BitmapImage? _artwork;
    private bool _artworkUnavailable;
    private CancellationTokenSource? _loadCancellation;
    private readonly TrackTableState? _tableState;

    public ArtworkNavigationItem(LibraryNavigationItem item, TrackTableState? tableState = null)
    {
        Item = item;
        _tableState = tableState;
    }
    public LibraryNavigationItem Item { get; }
    public string Kind => Item.Kind;
    public string Title => Item.Title;
    public string Subtitle => Item.Subtitle;
    public string Glyph => Item.Glyph;
    public string IconData => Kind switch
    {
        "folder" or "folders" => "M3,5 C3,3.9 3.9,3 5,3 L9.6,3 C10.4,3 11.1,3.4 11.6,4.1 L12.9,5.9 C13.2,6.3 13.6,6.5 14,6.5 L19,6.5 C20.1,6.5 21,7.4 21,8.5 L21,18 C21,19.1 20.1,20 19,20 L5,20 C3.9,20 3,19.1 3,18 Z M5,8.5 L19,8.5 L19,18 L5,18 Z",
        "playlist" or "playlists" => "M3,4 C3,3.45 3.45,3 4,3 L15,3 C15.55,3 16,3.45 16,4 C16,4.55 15.55,5 15,5 L4,5 C3.45,5 3,4.55 3,4 Z M3,9 C3,8.45 3.45,8 4,8 L13,8 C13.55,8 14,8.45 14,9 C14,9.55 13.55,10 13,10 L4,10 C3.45,10 3,9.55 3,9 Z M3,14 C3,13.45 3.45,13 4,13 L11,13 C11.55,13 12,13.45 12,14 C12,14.55 11.55,15 11,15 L4,15 C3.45,15 3,14.55 3,14 Z M16,11.5 C15.45,11.15 14.75,11.55 14.75,12.2 L14.75,19.8 C14.75,20.45 15.45,20.85 16,20.5 L21.8,16.7 C22.3,16.35 22.3,15.65 21.8,15.3 Z",
        _ => "M18.85,2 L9.54,3.74 L8.76,4.34 L8.64,17.2 L7.44,16.83 L6.35,16.83 L5.39,17.08 L4.13,17.98 L3.65,18.94 L3.65,19.84 L4.13,20.86 L4.91,21.52 L6.41,22 L7.32,22 L8.64,21.64 L9.72,20.74 L10.08,19.96 L10.14,9.09 L10.62,8.43 L18.07,6.8 L18.79,7.05 L18.85,15.03 L17.83,14.67 L16.38,14.67 L15,15.21 L14.04,16.29 L13.86,17.62 L14.16,18.4 L14.82,19.12 L16.38,19.78 L17.29,19.84 L18.67,19.54 L19.33,19.18 L20.05,18.4 L20.35,17.62 L20.35,2.96 L19.93,2.24 L19.45,2 L18.91,2 Z"
    };
    public MusicTrack? Track => Item.Track;
    public string Artist => string.IsNullOrWhiteSpace(Item.Track?.Artist) ? (string.IsNullOrWhiteSpace(Item.Track?.AlbumArtist) ? "Unknown" : Item.Track.AlbumArtist) : Item.Track.Artist;
    public string Album => string.IsNullOrWhiteSpace(Item.Track?.Album) ? "—" : Item.Track.Album;
    public string Genre => string.IsNullOrWhiteSpace(Item.Track?.Genre) ? "—" : Item.Track.Genre;
    public string Year => Item.Track?.Year > 0 ? Item.Track.Year.ToString() : "—";
    public string Duration => Item.Track is { } track ? track.DurationFormatted : string.Empty;
    public string TrackNumber => Item.Track is { TrackNumber: > 0 } track ? track.TrackNumber.ToString("00") : string.Empty;
    public TrackTableState? TableState => _tableState;
    public BitmapImage? Artwork
    {
        // Never let a recycled artist card expose a prior/source placeholder
        // bitmap for names that should use the person silhouette.
        get => string.Equals(Kind, "artist", StringComparison.OrdinalIgnoreCase) && IsPlaceholderArtist(Title) ? null : _artwork;
        set
        {
            bool isArtist = string.Equals(Kind, "artist", StringComparison.OrdinalIgnoreCase);
            bool isTrack = string.Equals(Kind, "track", StringComparison.OrdinalIgnoreCase);

            // Artists keep permanently resolved portraits. Repeated cached-view
            // reattachment must not clear, replace, or replay them.
            if (isArtist)
            {
                if (IsPlaceholderArtist(Title) || _artwork is not null || value is null) return;
                _artwork = value;
                _artworkUnavailable = false;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ArtworkVisibility));
                OnPropertyChanged(nameof(FallbackVisibility));
                return;
            }

            if (value is null)
            {
                if (!isTrack || _artwork is null) return; // tracks can reset stale artwork; albums stay resolved
                _artwork = null;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ArtworkVisibility));
                OnPropertyChanged(nameof(FallbackVisibility));
                return;
            }

            if (_artwork is not null && !isTrack) return; // preserve album permanent artwork
            if (ReferenceEquals(_artwork, value)) return;

            _artwork = value; // tracks correct/reset artwork for their own unique file only
            _artworkUnavailable = false;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ArtworkVisibility));
            OnPropertyChanged(nameof(FallbackVisibility));
        }
    }
    public bool IsHidden => Track?.IsHidden ?? false;
    /// <summary>Hidden tracks shown in Folders (eye on) render translucent in
    /// both table rows and grid cards; everything else is fully opaque.</summary>
    public double CardOpacity => IsHidden ? 0.45 : 1.0;
    public bool IsFolder => string.Equals(Kind, "folder", StringComparison.OrdinalIgnoreCase);
    public Visibility FolderVisibility => IsFolder ? Visibility.Visible : Visibility.Collapsed;
    public Visibility TrackVisibility => IsFolder ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ArtworkVisibility => Artwork is not null
        ? Visibility.Visible
        : Visibility.Collapsed;
    public Visibility FallbackVisibility => Artwork is null
        ? Visibility.Visible
        : Visibility.Collapsed;

    private static bool IsPlaceholderArtist(string name) => string.IsNullOrWhiteSpace(name) ||
        new[] { "unknown", "<unknown>", "unknown artist", "various artists", "various", "none", "n/a", ".misc", "instrumental", "soundtrack" }
            .Contains(name.Trim(), StringComparer.OrdinalIgnoreCase);

    public bool TryBeginLoad(CancellationToken routeToken, out CancellationToken token)
    {
        lock (this)
        {
            if (_artwork is not null || _artworkUnavailable || IsPlaceholderArtist(Title))
            {
                token = CancellationToken.None;
                return false;
            }
            if (_loadCancellation is { IsCancellationRequested: false } active)
            {
                token = active.Token;
                return false;
            }

            // A route can be reattached before the previous, cancelled decode has
            // reached its finally block. Replace that cancelled request now so the
            // visible row doesn't remain stuck on its placeholder.
            _loadCancellation?.Dispose();
            _loadCancellation = CancellationTokenSource.CreateLinkedTokenSource(routeToken);
            token = _loadCancellation.Token;
            return true;
        }
    }

    /// <summary>Remembers that a completed lookup produced no image so cached
    /// grids do not repeat the same network/disk request on every return.</summary>
    public void MarkArtworkUnavailable()
    {
        lock (this)
        {
            if (_artwork is not null) return;
            _artworkUnavailable = true;
        }
    }

    public void CancelLoad()
    {
        lock (this)
        {
            _loadCancellation?.Cancel();
            _loadCancellation?.Dispose();
            _loadCancellation = null;
        }
    }

    public void FinishLoad(CancellationToken token)
    {
        lock (this)
        {
            if (_loadCancellation is null || _loadCancellation.Token != token) return;
            _loadCancellation.Dispose();
            _loadCancellation = null;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
