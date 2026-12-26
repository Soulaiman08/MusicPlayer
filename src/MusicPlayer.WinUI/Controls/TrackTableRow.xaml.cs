using System.ComponentModel;
using Windows.Foundation;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MusicPlayer.WinUI.Navigation;

namespace MusicPlayer.WinUI.Controls;

public sealed partial class TrackTableRow : UserControl
{
    private static readonly SolidColorBrush HoverBackgroundBrush = new(Windows.UI.Color.FromArgb(0x14, 255, 255, 255));
    private static readonly SolidColorBrush TransparentBackgroundBrush = new(Windows.UI.Color.FromArgb(0, 0, 0, 0));
    private static readonly SolidColorBrush PrimaryTextBrush = new(Windows.UI.Color.FromArgb(0xFF, 0xF8, 0xFA, 0xFC));
    private static readonly SolidColorBrush SecondaryTextBrush = new(Windows.UI.Color.FromArgb(0xFF, 0xB8, 0xC0, 0xD4));
    private static readonly SolidColorBrush TertiaryTextBrush = new(Windows.UI.Color.FromArgb(0xFF, 0x94, 0xA3, 0xB8));
    private static readonly SolidColorBrush MutedTextBrush = new(Windows.UI.Color.FromArgb(0xFF, 0x64, 0x74, 0x8B));
    private static readonly SolidColorBrush DashTextBrush = new(Windows.UI.Color.FromArgb(0xFF, 0x8C, 0x95, 0xAA));

    private TrackTableState? _tableState;
    // Host-provided table state: used when the row model itself has none, so
    // a row inside a view with a header can never reset to default widths.
    private TrackTableState? _fallbackTableState;
    private ArtworkNavigationItem? _boundItem;
    private string? _boundArtworkPath;
    private CancellationTokenSource? _artworkLoadCancellation;
    private Func<ArtworkNavigationItem, CancellationToken, Task<BitmapImage?>>? _artworkLoader;
    private readonly DispatcherQueue _dispatcherQueue;
    private int _appliedLayoutVersion = -1;
    private bool _isHovered;
    private bool _playButtonLoaded;
    private bool _drawerTransitionActive;

    public event EventHandler<ArtworkNavigationItem>? PlayRequested;
    public event EventHandler<ArtworkNavigationItem>? OptionsRequested;

    public TrackTableRow()
    {
        InitializeComponent();
        // Adaptive table contrast (single k source): row dividers get their
        // opacity from AdaptiveTableSurface, never from hard-coded colors.
        // Subscribed so a live k change (alpha slider / theme switch) can
        // never leave a row on a stale startup value.
        ApplyAdaptiveSurfaces();
        AdaptiveTableSurface.Changed += OnAdaptiveTableSurfaceChanged;
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("Track table rows must be created on the WinUI dispatcher.");
        DataContextChanged += (_, _) => BindItem(DataContext as ArtworkNavigationItem);
        Unloaded += (_, _) =>
        {
            CancelArtworkLoad();
            DetachSubscriptions();
            AdaptiveTableSurface.Changed -= OnAdaptiveTableSurfaceChanged;
        };
        Loaded += (_, _) =>
        {
            AdaptiveTableSurface.Changed -= OnAdaptiveTableSurfaceChanged;
            AdaptiveTableSurface.Changed += OnAdaptiveTableSurfaceChanged;
            ApplyAdaptiveSurfaces();
            BindItem(DataContext as ArtworkNavigationItem);
            AttachTableState();
        };
    }

    private void OnAdaptiveTableSurfaceChanged() => ApplyAdaptiveSurfaces();

    /// <summary>Pulls every adaptive brush from the single k source. Runs at
    /// construction and on each bind so recycled rows stay in sync after a
    /// theme/alpha change.</summary>
    private void ApplyAdaptiveSurfaces()
    {
        RowBottomDivider.Fill = AdaptiveTableSurface.CreateRowInnerDividerBrush();
        RowSideBorder.BorderBrush = AdaptiveTableSurface.CreateTableOuterBorderBrush();
        foreach (var divider in new[] { ColumnDivider0, ColumnDivider1, ColumnDivider2, ColumnDivider3, ColumnDivider4, ColumnDivider5, ColumnDivider6 })
            divider.Fill = AdaptiveTableSurface.CreateRowColumnDividerBrush();
    }

    /// <summary>Re-pulls the adaptive brushes after a live k change
    /// (wallpaper alpha / theme switch).</summary>
    public void RefreshAdaptiveSurfaces() => ApplyAdaptiveSurfaces();

    /// <summary>Restores the XAML default star layout (no table state).</summary>
    private void ResetColumnWidthsToDefaults()
    {
        double[] weights = { 2.8, 2.6, 2.0, 1.0, 0.9 };
        for (int i = 0; i < weights.Length && i + 1 < TrackRowGrid.ColumnDefinitions.Count; i++)
        {
            var definition = TrackRowGrid.ColumnDefinitions[i + 1];
            definition.Width = new GridLength(weights[i], GridUnitType.Star);
            definition.MinWidth = 0;
        }
        var dividers = new[] { ColumnDivider0, ColumnDivider1, ColumnDivider2, ColumnDivider3, ColumnDivider4, ColumnDivider5, ColumnDivider6 };
        for (int g = 0; g < dividers.Length; g++)
            dividers[g].Visibility = g < dividers.Length - 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    public void BindItem(ArtworkNavigationItem? item, TrackTableState? fallbackTableState = null)
    {
        ApplyAdaptiveSurfaces();
        // Keep the last host fallback unless the caller provides one or the
        // row is being recycled empty (a later DataContextChanged rebind
        // without the parameter must not drop it mid-life).
        if (fallbackTableState is not null) _fallbackTableState = fallbackTableState;
        if (item is null) _fallbackTableState = null;
        string? artworkPath = item?.Track?.FilePath;
        if (!ReferenceEquals(_boundItem, item)
            || !string.Equals(_boundArtworkPath, artworkPath, StringComparison.OrdinalIgnoreCase))
        {
            CancelArtworkLoad();
            SetHovered(false);
            if (_boundItem is not null) _boundItem.PropertyChanged -= Item_PropertyChanged;
            _boundItem = item;
            _boundArtworkPath = artworkPath;
            ArtworkImage.Tag = _boundArtworkPath;
            ArtworkImage.Source = null;
            GlyphText.Visibility = Visibility.Visible;
            FolderIcon.Visibility = item?.IsFolder == true ? Visibility.Visible : Visibility.Collapsed;
            ArtworkImage.Visibility = item?.IsFolder == true ? Visibility.Collapsed : Visibility.Visible;
            if (_boundItem is not null) _boundItem.PropertyChanged += Item_PropertyChanged;
        }

        if (item is null)
        {
            Opacity = 1;
            GlyphText.Text = string.Empty;
            GlyphText.Visibility = Visibility.Collapsed;
            FolderIcon.Visibility = Visibility.Collapsed;
            ArtworkImage.Visibility = Visibility.Visible;
            ArtworkImage.Source = null;
            ArtworkImage.Tag = null;
            _boundArtworkPath = null;
            TitleText.Text = string.Empty;
            ArtistText.Text = string.Empty;
            AlbumText.Text = string.Empty;
            GenreText.Text = string.Empty;
            YearText.Text = string.Empty;
            DetachTableState();
            return;
        }

        if (item.IsFolder)
        {
            Opacity = 1; // folder rows are never dimmed as hidden tracks
            // Folder row: muted glyph in the artwork cell, name in Title,
            // empty metadata cells. Click/⋮ handling lives in the host list.
            GlyphText.Visibility = Visibility.Collapsed;
            FolderIcon.Visibility = Visibility.Visible;
            ArtworkImage.Visibility = Visibility.Collapsed;
            ArtworkImage.Source = null;
            TitleText.Text = item.Title;
            TitleText.Foreground = IsPlaceholder(item.Title) ? MutedTextBrush : PrimaryTextBrush;
            ArtistText.Text = string.Empty;
            AlbumText.Text = string.Empty;
            GenreText.Text = string.Empty;
            YearText.Text = string.Empty;
            AttachTableState();
            return;
        }

        // Hidden tracks shown in Folders (eye on) render translucent; set on
        // every bind so recycling/restore always lands on the right opacity.
        Opacity = item.Track?.IsHidden == true ? 0.45 : 1.0;
        GlyphText.Text = "♫";
        FolderIcon.Visibility = Visibility.Collapsed;
        ArtworkImage.Visibility = Visibility.Visible;
        ApplyArtwork(item.Artwork);
        TitleText.Text = item.Title;
        TitleText.Foreground = IsPlaceholder(item.Title) ? MutedTextBrush : PrimaryTextBrush;
        SetCell(ArtistText, item.Artist, SecondaryTextBrush, centerAlways: false);
        SetCell(AlbumText, item.Album, SecondaryTextBrush, centerAlways: false);
        SetCell(GenreText, item.Genre, TertiaryTextBrush, centerAlways: false);
        SetCell(YearText, item.Year, TertiaryTextBrush, centerAlways: true);
        AttachTableState();
        StartArtworkLoad(item);
    }

    private static bool IsPlaceholder(string text)
        => string.IsNullOrWhiteSpace(text) || text == "—" || text == "Unknown";

    private static void SetCell(TextBlock cell, string text, Brush normalBrush, bool centerAlways)
    {
        cell.Text = text;
        bool dash = string.Equals(text, "—", StringComparison.Ordinal);
        cell.Foreground = dash ? DashTextBrush : IsPlaceholder(text) ? MutedTextBrush : normalBrush;
        // Empty "—" placeholders (and the Year column) sit dead-center in
        // their column; real metadata returns to the normal left alignment.
        // The dash also drops the asymmetric cell inset so it lands on the
        // column's exact geometric midpoint between the divider lines.
        var horizontal = centerAlways || dash ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        if (cell.HorizontalAlignment != horizontal)
            cell.HorizontalAlignment = horizontal;
        var alignment = centerAlways || dash ? TextAlignment.Center : TextAlignment.Left;
        if (cell.TextAlignment != alignment)
            cell.TextAlignment = alignment;
        cell.VerticalAlignment = VerticalAlignment.Center;
        var margin = dash ? new Thickness(0) : new Thickness(12, 0, 8, 0);
        if (cell.Margin != margin)
            cell.Margin = margin;
    }

    public void SetArtworkLoader(Func<ArtworkNavigationItem, CancellationToken, Task<BitmapImage?>> loader)
    {
        _artworkLoader = loader ?? throw new ArgumentNullException(nameof(loader));
        if (_boundItem is { } item) StartArtworkLoad(item);
    }

    /// <summary>Re-check realized row artwork after layout/presentation; never
    /// rebinds/cancels a load already in progress or reassigns an identical source.</summary>
    public void RefreshArtwork()
    {
        if (_boundItem is not { } item) return;
        if (!string.Equals(_boundArtworkPath, item.Track?.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            // Container rebound to another file; reset stale source/async first.
            BindItem(item); // BindItem handles _boundArtworkPath mismatch + cancellation + per-file reset
            return;
        }
        ApplyArtwork(item.Artwork); // restore fallback/source; identical reference isn't reassigned
        StartArtworkLoad(item);     // no-op if resolved / in-flight; starts only missing artwork
    }

    private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_boundItem is null || !ReferenceEquals(sender, _boundItem)) return;
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(ArtworkNavigationItem.Artwork))
            ApplyArtwork(_boundItem.Artwork);
    }

    private void ApplyArtwork(Microsoft.UI.Xaml.Media.Imaging.BitmapImage? artwork)
    {
        if (_boundItem?.IsFolder == true)
        {
            ArtworkImage.Source = null;
            ArtworkImage.Visibility = Visibility.Collapsed;
            FolderIcon.Visibility = Visibility.Visible;
            GlyphText.Visibility = Visibility.Collapsed;
            return;
        }
        if (_boundItem?.Track is { } track
            && !string.Equals(_boundArtworkPath, track.FilePath, StringComparison.OrdinalIgnoreCase))
            return;
        bool sourceAlreadyIdentical = ReferenceEquals(ArtworkImage.Source, artwork);
        if (!sourceAlreadyIdentical)
            ArtworkImage.Source = artwork; // no duplicate render/re-trigger for same BitmapImage
        GlyphText.Visibility = artwork is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StartArtworkLoad(ArtworkNavigationItem item)
    {
        if (_artworkLoader is null
            || item.Track is null
            || string.IsNullOrWhiteSpace(item.Track.FilePath)
            || item.Artwork is not null
            || _artworkLoadCancellation is not null)
            return;

        string requestedPath = item.Track.FilePath;
        var cancellation = new CancellationTokenSource();
        _artworkLoadCancellation = cancellation;
        _ = LoadArtworkAsync(item, requestedPath, cancellation);
    }

    private async Task LoadArtworkAsync(ArtworkNavigationItem item, string requestedPath, CancellationTokenSource cancellation)
    {
        try
        {
            var image = await _artworkLoader!(item, cancellation.Token).ConfigureAwait(false);
            if (cancellation.IsCancellationRequested) return;

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_dispatcherQueue.TryEnqueue(() =>
            {
                bool stillBoundToSameFile = !cancellation.IsCancellationRequested
                    && ReferenceEquals(_boundItem, item)
                    && string.Equals(_boundArtworkPath, requestedPath, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(item.Track?.FilePath, requestedPath, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(ArtworkImage.Tag as string, requestedPath, StringComparison.OrdinalIgnoreCase);
                if (stillBoundToSameFile)
                {
                    if (image is null)
                    {
                        item.Artwork = null; // no stale/inherited artwork; music-note remains visible
                        ApplyArtwork(null);
                    }
                    else
                    {
                        item.Artwork = image; // only this exact FilePath's embedded artwork can apply
                    }
                }
                completion.TrySetResult(true); // stale completions are ignored
            }))
                return;
            await completion.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            App.WriteStartupTrace($"Track-table artwork load failed for '{requestedPath}': {ex}");
        }
        finally
        {
            if (ReferenceEquals(_artworkLoadCancellation, cancellation))
                _artworkLoadCancellation = null;
            cancellation.Dispose();
        }
    }

    /// <summary>Cancel only in-flight thumbnail work; keep any resolved artwork and placeholder intact.</summary>
    public void CancelPendingArtwork() => CancelArtworkLoad();

    private void CancelArtworkLoad()
    {
        if (_artworkLoadCancellation is null) return;
        _artworkLoadCancellation.Cancel();
        _artworkLoadCancellation = null;
    }

    private void AttachTableState()
    {
        // Item state first; the host-provided fallback covers rows whose model
        // has none (folder drill rows) while a header is displayed above them.
        if ((_boundItem?.TableState ?? _fallbackTableState) is not { } state)
        {
            // Recycled into a surface without a table state (e.g. an in-tab
            // folder drill row): drop any previous subscription instead of
            // keeping stale widths + a live event handler from the old table,
            // and return to the default star layout so every such row renders
            // identically no matter which table it was recycled from.
            DetachTableState();
            if (_appliedLayoutVersion != -1) ResetColumnWidthsToDefaults();
            _appliedLayoutVersion = -1;
            return;
        }
        if (ReferenceEquals(_tableState, state))
        {
            // Every (re)bind applies the latest widths unconditionally: a
            // recycled container must never skip an update just because this
            // row already applied that layout version in an earlier life.
            ApplyColumnWidths();
            _appliedLayoutVersion = state.LayoutVersion;
            return;
        }

        DetachTableState();
        _tableState = state;
        _appliedLayoutVersion = -1;
        _tableState.Changed += TableState_Changed;
        ApplyColumnWidths();
        _appliedLayoutVersion = state.LayoutVersion;
    }

    private void DetachTableState()
    {
        if (_tableState is not null) _tableState.Changed -= TableState_Changed;
        _tableState = null;
    }

    private void DetachSubscriptions()
    {
        DetachTableState();
        if (_boundItem is not null) _boundItem.PropertyChanged -= Item_PropertyChanged;
        _boundItem = null;
    }

    private void TableState_Changed(object? sender, EventArgs e) => UpdateColumnLayout();

    public void SetHovered(bool hovered)
    {
        if (_isHovered == hovered) return;
        _isHovered = hovered;
        RowHoverHighlight.Background = hovered ? HoverBackgroundBrush : TransparentBackgroundBrush;
        if (hovered)
        {
            if (!_playButtonLoaded)
            {
                _playButtonLoaded = FindName("PlayButton") is not null;
            }
            if (_playButtonLoaded && PlayButton is not null && _boundItem?.Track is not null)
                PlayButton.Visibility = Visibility.Visible;
        }
        else if (_playButtonLoaded && PlayButton is not null)
        {
            PlayButton.Visibility = Visibility.Collapsed;
        }
    }

    private void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_boundItem is { Track: { IsHidden: false } } item)
            PlayRequested?.Invoke(this, item);
    }

    private void OptionsButton_Click(object sender, RoutedEventArgs e)
    {
        // Folders and tracks share the ⋮ column; the host decides the menu.
        if (_boundItem is not null)
            OptionsRequested?.Invoke(this, _boundItem);
    }

    public void ApplyLiveColumnWidths()
    {
        if (_tableState is null) return;
        ApplyColumnWidths();
        _appliedLayoutVersion = _tableState.LayoutVersion;
    }

    /// <summary>Drag-live update for ONLY the two columns at the dragged
    /// boundary: no full column loop, no divider re-evaluation (visibility
    /// cannot change mid-drag), so untouched cells never re-measure.</summary>
    public void ApplyLiveResizeWidths(int leftIndex, int rightIndex)
    {
        if (_tableState is null) return;
        ApplyLiveWidthForColumn(leftIndex);
        ApplyLiveWidthForColumn(rightIndex);
        _appliedLayoutVersion = _tableState.LayoutVersion;
    }

    /// <summary>Drawer-live update for ONLY the secondary (Pixel) column:
    /// the primary (Star) column squeezes natively via the spacer-driven
    /// layout pass; this pushes the flex-delta-updated Pixel width (from
    /// the live SetViewportWidth(flexOnly)) straight into the row grid so
    /// Artists glides with the sidebar instead of snapping at settle.</summary>
    public void ApplyDrawerSecondaryWidth(int secondaryIndex)
    {
        var table = _tableState ?? _fallbackTableState;
        if (table is null) return;
        if (secondaryIndex < 0 || secondaryIndex >= table.Columns.Count
            || secondaryIndex + 1 >= TrackRowGrid.ColumnDefinitions.Count)
            return;
        var definition = TrackRowGrid.ColumnDefinitions[secondaryIndex + 1];
        var width = table.Columns[secondaryIndex].GridWidth;
        // Fast double guard: skip the WinRT/ABI GridLength write (and the
        // layout invalidation it queues) for sub-half-pixel changes.
        if (width.GridUnitType == GridUnitType.Pixel
            && definition.Width.GridUnitType == GridUnitType.Pixel
            && Math.Abs(definition.Width.Value - width.Value) < 0.5)
            return;
        if (!definition.Width.Equals(width))
            definition.Width = width;
    }

    private void ApplyLiveWidthForColumn(int columnIndex)
    {
        if (columnIndex < 0 || columnIndex >= _tableState!.Columns.Count
            || columnIndex + 1 >= TrackRowGrid.ColumnDefinitions.Count)
            return;
        var definition = TrackRowGrid.ColumnDefinitions[columnIndex + 1];
        var width = _tableState.Columns[columnIndex].GridWidth;
        // Fast double guard: skip the WinRT/ABI GridLength write (and the
        // layout invalidation it queues) for sub-half-pixel changes.
        if (width.GridUnitType == GridUnitType.Pixel
            && definition.Width.GridUnitType == GridUnitType.Pixel
            && Math.Abs(definition.Width.Value - width.Value) < 0.5)
            return;
        if (!definition.Width.Equals(width))
            definition.Width = width;
    }

    public void SetColumnResizeInProgress(bool active)
        => SetCellTrimmingDisabled(active || _drawerTransitionActive);

    // WPF-style live column drag: no Composition translation, no InsetClip,
    // no MaxWidth caps. The host flushes at most once per VSync and calls
    // ApplyLiveResizeWidths, which writes ONLY the two ColumnDefinition
    // widths at the dragged boundary (Equals-guarded). Ellipsis, text
    // alignment, and divider positions all come natively from XAML layout,
    // exactly like WPF.

    public void SetDrawerTransitionActive(bool active)
    {
        if (_drawerTransitionActive == active) return;
        _drawerTransitionActive = active;
        SetCellTrimmingDisabled(active || (_tableState?.IsResizing == true));
        if (!active) UpdateColumnLayout();
    }

    private void SetCellTrimmingDisabled(bool disabled)
    {
        var trimming = disabled ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        TitleText.TextTrimming = trimming;
        ArtistText.TextTrimming = trimming;
        AlbumText.TextTrimming = trimming;
        GenreText.TextTrimming = trimming;
        YearText.TextTrimming = trimming;
    }

    private void UpdateColumnLayout()
    {
        if (_tableState is null || _drawerTransitionActive) return;
        if (_appliedLayoutVersion == _tableState.LayoutVersion) return;
        ApplyColumnWidths();
        _appliedLayoutVersion = _tableState.LayoutVersion;
    }

    private void ApplyColumnWidths()
    {
        if (_tableState is null) return;
        for (int i = 0; i < _tableState.Columns.Count && i + 1 < TrackRowGrid.ColumnDefinitions.Count; i++)
        {
            var column = _tableState.Columns[i];
            var definition = TrackRowGrid.ColumnDefinitions[i + 1];
            var width = column.GridWidth;
            if (!definition.Width.Equals(width)) definition.Width = width;
            if (Math.Abs(definition.MinWidth - column.EffectiveMinWidth) > .01)
                definition.MinWidth = column.EffectiveMinWidth;
        }
        // One clean divider at each visible column's right edge - including a
        // single boundary before the ⋮ column after the last visible data
        // column. Hidden columns' dividers collapse (they would stack there).
        var dividers = new[] { ColumnDivider0, ColumnDivider1, ColumnDivider2, ColumnDivider3, ColumnDivider4, ColumnDivider5, ColumnDivider6 };
        int lastVisible = -1;
        for (int i = 0; i < _tableState.Columns.Count; i++)
            if (_tableState.Columns[i].IsVisible) lastVisible = i;
        for (int g = 0; g < dividers.Length; g++)
        {
            bool show;
            if (g == 0) show = lastVisible >= 0;
            else if (g == 6) show = false;
            else
            {
                int idx = g - 1;
                show = idx < _tableState.Columns.Count && _tableState.Columns[idx].IsVisible;
            }
            dividers[g].Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
