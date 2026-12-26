using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MusicPlayer.ImageLoading;
using MusicPlayer.Library;
using MusicPlayer.Models;
using MusicPlayer.ViewModels;

namespace MusicPlayer.Views.Controls;

/// <summary>
/// Lightweight compiled WPF track row synchronized directly with <see cref="TrackTableState"/>,
/// eliminating per-row XAML column, converter, and highlight bindings.
/// </summary>
public partial class TrackTableRow : Grid
{
    public static readonly DependencyProperty ShowColumnRulesProperty =
        DependencyProperty.Register(nameof(ShowColumnRules), typeof(bool), typeof(TrackTableRow),
            new PropertyMetadata(true, OnShowColumnRulesChanged));

    public static readonly DependencyProperty ShowOptionsOnHoverOnlyProperty =
        DependencyProperty.Register(nameof(ShowOptionsOnHoverOnly), typeof(bool), typeof(TrackTableRow),
            new PropertyMetadata(false, OnShowOptionsOnHoverOnlyChanged));

    private static readonly Brush PlayingHighlightBrush = CreateFrozenBrush(Color.FromArgb(0x35, 0x49, 0x95, 0xF3));
    private static readonly Brush HoverBackgroundBrush = CreateFrozenBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
    private static readonly Brush RowDividerBrush = CreateFrozenBrush(Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF));
    private static readonly Brush ColumnDividerBrush = CreateFrozenBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
    private static readonly Brush PrimaryTextBrush = CreateFrozenBrush(Color.FromRgb(0xF8, 0xFA, 0xFC));
    private static readonly Brush SecondaryTextBrush = CreateFrozenBrush(Color.FromRgb(0xB8, 0xC0, 0xD4));
    private static readonly Brush TertiaryTextBrush = CreateFrozenBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
    private static readonly Brush MutedTextBrush = CreateFrozenBrush(Color.FromRgb(0x64, 0x74, 0x8B));
    private static readonly Brush DashTextBrush = CreateFrozenBrush(Color.FromRgb(0x8C, 0x95, 0xAA));

    private static readonly SemaphoreSlim ThumbnailDecodeGate = new(2, 2);
    private TrackTableState? _tableState;
    private MusicTrack? _boundTrack;
    private MusicPlayer.Models.FolderItem? _boundFolder;
    private string? _boundArtworkPath;
    private int _artworkRequestVersion;
    private CancellationTokenSource? _artworkLoadCts;
    private bool _artworkResolved;
    private bool _isHovered;

    public bool ShowColumnRules
    {
        get => (bool)GetValue(ShowColumnRulesProperty);
        set => SetValue(ShowColumnRulesProperty, value);
    }

    public bool ShowOptionsOnHoverOnly
    {
        get => (bool)GetValue(ShowOptionsOnHoverOnlyProperty);
        set => SetValue(ShowOptionsOnHoverOnlyProperty, value);
    }

    public TrackTableRow()
    {
        InitializeComponent();
        // Adaptive table contrast: follow the single k source instead of a
        // fixed brush, so a wallpaper alpha / theme change resyncs every row.
        RowOutline.SetResourceReference(Border.BorderBrushProperty, AdaptiveTableSurface.RowDividerKey);
        RowSideOutline.SetResourceReference(Border.BorderBrushProperty, AdaptiveTableSurface.OuterBorderKey);
        UpdateSideOutlineVisibility();
        foreach (var divider in new[] { ColDiv1, ColDiv2, ColDiv3, ColDiv4, ColDiv5, ColDiv6 })
            divider.SetResourceReference(Border.BackgroundProperty, AdaptiveTableSurface.RowColumnDividerKey);
        RenderOptions.SetEdgeMode(ColDiv1, EdgeMode.Aliased);
        RenderOptions.SetEdgeMode(ColDiv2, EdgeMode.Aliased);
        RenderOptions.SetEdgeMode(ColDiv3, EdgeMode.Aliased);
        RenderOptions.SetEdgeMode(ColDiv4, EdgeMode.Aliased);
        RenderOptions.SetEdgeMode(ColDiv5, EdgeMode.Aliased);
        RenderOptions.SetEdgeMode(ColDiv6, EdgeMode.Aliased);
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MusicPlayer.Models.FolderItem folder) BindFolder(folder);
            else BindTrack(DataContext as MusicTrack);
        };
        MouseRightButtonDown += (_, e) =>
        {
            if (_boundFolder is not null)
            {
                if (Window.GetWindow(this) is MainWindow folderWindow)
                {
                    e.Handled = true;
                    folderWindow.ShowFolderRowMenu(_boundFolder, this);
                }
                return;
            }
            var track = _boundTrack ?? DataContext as MusicTrack;
            if (track == null) return;
            if (Window.GetWindow(this) is MainWindow mainWindow)
            {
                e.Handled = true;
                mainWindow.ShowTrackContextMenuAtMouse(track);
            }
        };
        Loaded += (_, _) => AttachTableState();
        Unloaded += (_, _) => DetachTableState();
        // Window resize/maximize changes this row's arranged width after
        // initial bind. Re-apply shared column widths on width change so
        // Star/pixel columns recalculate immediately (settles when widths
        // stop changing; ApplyColumnWidths no-ops on equal GridLengths).
        SizeChanged += (_, e) =>
        {
            if (!e.WidthChanged) return;
            if (_tableState is null) AttachTableState();
            else UpdateColumnLayout();
        };
    }

    // The shared TrackTableState arrives through an inherited attached
    // property (TrackTable.State on the hosting TrackTableView). If that
    // value resolves AFTER this row loaded/bound (common for folder rows
    // realized during a tab switch), nothing used to re-attach the row and
    // its middle columns kept the XAML default widths while the header used
    // the state's pixel widths. React to the inherited change directly.
    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == TrackTable.StateProperty)
            AttachTableState();
        else if (e.Property == TrackTable.ShowFrameProperty)
            UpdateSideOutlineVisibility();
    }

    // Header and rows must agree on the side hairlines: when the header hides
    // them (detail pages set ShowFrame=False), the row box must not appear
    // detached below a borderless header.
    private void UpdateSideOutlineVisibility()
        => RowSideOutline.Visibility = TrackTable.GetShowFrame(this)
            ? Visibility.Visible
            : Visibility.Collapsed;

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static void OnShowColumnRulesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TrackTableRow row) row.UpdateDividerVisibility();
    }

    private static void OnShowOptionsOnHoverOnlyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TrackTableRow row) row.UpdateOptionsOpacity();
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        if (!_isHovered)
        {
            _isHovered = true;
            UpdateRowBackground();
            UpdateOptionsOpacity();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_isHovered)
        {
            _isHovered = false;
            UpdateRowBackground();
            UpdateOptionsOpacity();
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (e.Handled) return;
        if (e.OriginalSource is DependencyObject source && IsInsideButton(source)) return;
        if (_boundFolder is not null)
        {
            if (Window.GetWindow(this)?.DataContext is MainViewModel folderVm)
            {
                // Folders tab drill stays in-tab; elsewhere open the detail page.
                if (folderVm.IsAllSongsFoldersTabActive)
                    folderVm.OpenFolderInAllSongsTab(_boundFolder.Path);
                else
                    folderVm.NavigateToFolder(_boundFolder.Path);
                e.Handled = true;
            }
            return;
        }
        if (_boundTrack is null) return;
        if (_boundTrack.IsHidden) return; // hidden items never play (Folders eye-on only)
        if (Window.GetWindow(this)?.DataContext is MainViewModel vm)
        {
            vm.PlayTrackCommand.Execute(_boundTrack);
            e.Handled = true;
        }
    }

    private static bool IsInsideButton(DependencyObject source)
    {
        for (DependencyObject? current = source; current is not null;)
        {
            if (current is Button) return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private void OptionsButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_boundFolder is not null)
        {
            if (Window.GetWindow(this) is MainWindow folderWindow)
                folderWindow.ShowFolderRowMenu(_boundFolder, sender as FrameworkElement ?? this);
            return;
        }
        if (_boundTrack is null) return;
        if (Window.GetWindow(this) is MainWindow mainWindow)
            mainWindow.ShowTrackContextMenu(_boundTrack, sender as FrameworkElement ?? this, nowPlaying: false);
    }

    /// <summary>Folder row in the unified Folder Details table: glyph + name,
    /// empty metadata cells. Clicking enters the folder (handled above).</summary>
    private void BindFolder(MusicPlayer.Models.FolderItem folder)
    {
        Opacity = 1; // folder rows are never dimmed as hidden tracks
        bool reusedSameFolder = ReferenceEquals(_boundFolder, folder);
        if (!reusedSameFolder)
        {
            _isHovered = false;
            _boundFolder = folder;
            _boundTrack = null;
            UpdateOptionsOpacity();
        }

        CancelArtworkLoad();
        _boundArtworkPath = null;
        _artworkResolved = false;
        ArtworkImage.Source = null;
        ArtworkImage.Visibility = Visibility.Collapsed;
        FolderIcon.Visibility = Visibility.Visible;
        Cell0Text.Text = folder.Name;
        Cell0Text.FontWeight = FontWeights.SemiBold;
        Cell1Text.Text = string.Empty;
        Cell2Text.Text = string.Empty;
        Cell3Text.Text = string.Empty;
        Cell4Text.Text = string.Empty;
        AttachTableState();
        UpdateRowBackground();
    }

    private void BindTrack(MusicTrack? track)
    {
        bool reusedSameTrack = ReferenceEquals(_boundTrack, track);
        if (!reusedSameTrack)
        {
            _isHovered = false;
            _boundTrack = track;
            _boundFolder = null;
            FolderIcon.Visibility = Visibility.Collapsed;
            ArtworkImage.Visibility = Visibility.Visible;
            UpdateOptionsOpacity();
        }

        // Hidden tracks shown in Folders (eye on) render translucent; set on
        // every bind (including the reused-track fast path below) so restore
        // and recycling always land on the correct opacity.
        Opacity = track?.IsHidden == true ? 0.45 : 1.0;

        if (track is null)
        {
            CancelArtworkLoad();
            _boundArtworkPath = null;
            _artworkResolved = false;
            ArtworkImage.Source = null;
            ArtworkImage.Opacity = 1;
            Cell0Text.Text = string.Empty;
            Cell1Text.Text = string.Empty;
            Cell2Text.Text = string.Empty;
            Cell3Text.Text = string.Empty;
            Cell4Text.Text = string.Empty;
            UpdateRowBackground();
            return;
        }

        // Recycle/rebind reset: cancel stale async work immediately. The
        // native vector placeholder is shown synchronously; no fade.
        CancelArtworkLoad();
        string artworkPath = track.FilePath ?? string.Empty;
        if (reusedSameTrack
            && _artworkResolved
            && string.Equals(_boundArtworkPath, artworkPath, StringComparison.OrdinalIgnoreCase)
            && ArtworkImage.Source is not null)
        {
            AttachTableState();
            ApplyTrackCells(track);
            UpdateRowBackground();
            return; // same row/track already realized; no source churn or layout invalidation
        }

        _artworkResolved = false;
        ArtworkImage.Opacity = 1;
        var placeholder = GetDefaultArtwork();
        if (!ReferenceEquals(ArtworkImage.Source, placeholder))
            ArtworkImage.Source = placeholder; // original WPF ♫ vector placeholder, centered
        _boundArtworkPath = artworkPath;
        ArtworkImage.Tag = artworkPath;
        int requestVersion = ++_artworkRequestVersion;

        // 0ms path: only the in-memory embedded-only LRU. A miss waits 45ms and
        // is canceled if the recycled row has already scrolled past.
        if (AlbumArtLoader.Instance?.TryGetEmbeddedTrackArt(track, 64) is { } cachedArtwork)
        {
            _artworkResolved = true;
            ApplyArtwork(cachedArtwork);
        }
        else
        {
            StartArtworkLoad(track, artworkPath, requestVersion);
        }

        AttachTableState();
        ApplyTrackCells(track);
        UpdateRowBackground();
    }

    private static ImageSource? _cachedDefaultArtwork;
    private static ImageSource? GetDefaultArtwork()
    {
        // Native WPF ♫ vector placeholder, resolved once for every recycled row.
        return _cachedDefaultArtwork ??= AlbumArtLoader.Instance?.GetDefaultAlbumArt();
    }

    private void ApplyArtwork(ImageSource? artwork)
    {
        ImageSource? target = artwork ?? GetDefaultArtwork();
        if (ReferenceEquals(ArtworkImage.Source, target))
        {
            ArtworkImage.Opacity = 1;
            return;
        }

        ArtworkImage.Source = target;
        ArtworkImage.Opacity = 1; // no scrolling fade-in; cached thumbnails appear instantly
    }

    private void StartArtworkLoad(MusicTrack track, string artworkPath, int requestVersion)
    {
        var coordinator = ImageLoadingCoordinator.Instance;
        if (coordinator is null || string.IsNullOrWhiteSpace(artworkPath)) return;

        var cts = new CancellationTokenSource();
        _artworkLoadCts = cts;
        CancellationToken token = cts.Token;

        _ = LoadArtworkAsync(coordinator, track, artworkPath, requestVersion, token);
    }

    private async Task LoadArtworkAsync(
        ImageLoadingCoordinator coordinator,
        MusicTrack track,
        string artworkPath,
        int requestVersion,
        CancellationToken token)
    {
        ImageSource? result;
        try
        {
            // 45ms settle debounce: fast scrolling recycles the row and cancels
            // this token before any TagLib file open or disk extraction starts.
            // 35ms settle debounce: fast scrolling recycles the row and cancels
            // this token before any TagLib file open or disk extraction starts.
            await Task.Delay(35, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (requestVersion != Volatile.Read(ref _artworkRequestVersion)) return;

            // Throttle the expensive extraction/decode pipeline to two rows.
            await ThumbnailDecodeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                // Thumbnail surface; per-track embedded pictures only; 64px decode.
                result = await coordinator.LoadAlbumArtAsync(
                    track,
                    track.FilePath,
                    ImageQuality.Thumbnail,
                    ImagePriority.Visible,
                    token,
                    embeddedOnly: true,
                    decodePixelWidth: 64).ConfigureAwait(false);
            }
            finally
            {
                ThumbnailDecodeGate.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch
        {
            return;
        }

        // Freeze off the UI thread before marshaling; WPF can then share the
        // bitmap across recycled rows without a dispatcher-side clone/freeze.
        if (result is BitmapSource bitmap && bitmap.CanFreeze && !bitmap.IsFrozen)
        {
            try { bitmap.Freeze(); }
            catch (InvalidOperationException) { }
        }

        if (token.IsCancellationRequested) return;

        var dispatcher = Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted) return;
        _ = dispatcher.BeginInvoke(() =>
        {
            // Reject stale completions: recycled row, rebound track, or
            // different file path must never apply an old cover.
            if (token.IsCancellationRequested) return;
            if (requestVersion != _artworkRequestVersion) return;
            if (!string.Equals(_boundArtworkPath, artworkPath, StringComparison.OrdinalIgnoreCase)) return;
            if (!ReferenceEquals(_boundTrack, track)) return;
            if (!string.Equals(track.FilePath, artworkPath, StringComparison.OrdinalIgnoreCase)) return;

            _artworkResolved = true; // attempted for this binding; don't reopen TagLib on same-track reuse
            ApplyArtwork(result);
        }, DispatcherPriority.Render);
    }

    private void CancelArtworkLoad()
    {
        var cts = _artworkLoadCts;
        _artworkLoadCts = null;
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { cts.Dispose(); }
    }

    private void ApplyTrackCells(MusicTrack track)
    {
        var cols = _tableState?.Columns;
        if (cols is null)
        {
            SetCellText(Cell0Text, string.IsNullOrWhiteSpace(track.Title) ? "Unknown" : track.Title, "Title");
            SetCellText(Cell1Text, string.IsNullOrWhiteSpace(track.Artist) ? "Unknown" : track.Artist, "Artist");
            SetCellText(Cell2Text, string.IsNullOrWhiteSpace(track.Album) ? "—" : track.Album, "Album");
            SetCellText(Cell3Text, string.IsNullOrWhiteSpace(track.Genre) ? "—" : track.Genre, "Genre");
            SetCellText(Cell4Text, track.Year > 0 ? track.Year.ToString() : "—", "Year");
            return;
        }

        TextBlock[] cells = { Cell0Text, Cell1Text, Cell2Text, Cell3Text, Cell4Text };
        for (int i = 0; i < cells.Length; i++)
        {
            if (i < cols.Count)
            {
                if (cells[i].Visibility != Visibility.Visible)
                    cells[i].Visibility = Visibility.Visible;
                SetCellText(cells[i], FormatCell(track, cols[i].Key), cols[i].Key);
            }
            else
            {
                if (cells[i].Visibility != Visibility.Collapsed)
                    cells[i].Visibility = Visibility.Collapsed;
                SetCellText(cells[i], string.Empty, string.Empty);
            }
        }
    }

    private static void SetCellText(TextBlock cell, string text, string key)
    {
        if (!string.Equals(cell.Text, text, StringComparison.Ordinal))
            cell.Text = text; // recycle only touches changed strings; no redundant invalidation

        bool dash = text == "—";
        bool placeholder = string.IsNullOrEmpty(text) || dash || text == "Unknown";
        Brush brush = dash
            ? DashTextBrush
            : placeholder
                ? MutedTextBrush
                : key switch
                {
                    "Title" => PrimaryTextBrush,
                    "Artist" or "Album" => SecondaryTextBrush,
                    _ => TertiaryTextBrush
                };
        if (!ReferenceEquals(cell.Foreground, brush))
            cell.Foreground = brush;

        // Empty "—" placeholders (and the Year column) sit dead-center in
        // their column; real metadata returns to the normal left alignment.
        // The dash also drops the asymmetric cell inset so it lands on the
        // column's exact geometric midpoint between the divider lines.
        bool centered = dash || key == "Year";
        var horizontal = centered ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        if (cell.HorizontalAlignment != horizontal)
            cell.HorizontalAlignment = horizontal;
        var alignment = centered ? TextAlignment.Center : TextAlignment.Left;
        if (cell.TextAlignment != alignment)
            cell.TextAlignment = alignment;
        cell.VerticalAlignment = VerticalAlignment.Center;
        var margin = dash ? new Thickness(0) : new Thickness(12, 0, 8, 0);
        if (cell.Margin != margin)
            cell.Margin = margin;
    }

    private static string FormatCell(MusicTrack track, string key) => key switch
    {
        "Title" => string.IsNullOrWhiteSpace(track.Title) ? "Unknown" : track.Title,
        "Artist" => string.IsNullOrWhiteSpace(track.Artist) ? "Unknown" : track.Artist,
        "Album" => string.IsNullOrWhiteSpace(track.Album) ? "—" : track.Album,
        "Genre" => string.IsNullOrWhiteSpace(track.Genre) ? "—" : track.Genre,
        "Year" => track.Year > 0 ? track.Year.ToString() : "—",
        "Time" => FormatDuration(track.Duration),
        _ => string.Empty
    };

    private static string FormatDuration(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";
    }

    private void AttachTableState()
    {
        // The table state is stable for the lifetime of a row container.
        // Recycling within the same list must not walk the visual tree or
        // reapply column widths on every row bind; width changes arrive via
        // ColumnWidthsChanged.
        var state = _tableState ?? FindOwningTableState();
        if (state is null) return;
        if (ReferenceEquals(_tableState, state))
        {
            // Rebind/recycle against the same state: a width change may have
            // fired while this row was unloaded/detached. Re-applying is a
            // no-op when definitions already match (Equals check inside).
            UpdateColumnLayout();
            UpdateDividerVisibility();
            return;
        }

        DetachTableState();
        _tableState = state;
        _tableState.ColumnWidthsChanged += TableState_ColumnWidthsChanged;
        _tableState.PlayingTrackChanged += TableState_PlayingTrackChanged;
        UpdateColumnLayout();
        UpdateDividerVisibility();
        if (_boundTrack is not null)
        {
            ApplyTrackCells(_boundTrack);
            UpdateRowBackground();
        }
    }

    private TrackTableState? FindOwningTableState()
    {
        for (DependencyObject? current = this; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ListBoxItem item
                && ItemsControl.ItemsControlFromItemContainer(item) is ItemsControl list
                && TrackTable.GetState(list) is { } state)
                return state;
        }

        return TrackTable.GetState(this);
    }

    private void DetachTableState()
    {
        if (_tableState is not null)
        {
            _tableState.ColumnWidthsChanged -= TableState_ColumnWidthsChanged;
            _tableState.PlayingTrackChanged -= TableState_PlayingTrackChanged;
            _tableState = null;
        }
    }

    private void TableState_ColumnWidthsChanged(object? sender, EventArgs e)
    {
        UpdateColumnLayout();
        UpdateDividerVisibility();
    }

    private void TableState_PlayingTrackChanged(object? sender, EventArgs e) => UpdateRowBackground();

    private void UpdateColumnLayout()
    {
        if (_tableState is null) return;
        _tableState.ApplyColumnWidths(TrackRowGrid.ColumnDefinitions);
    }

    // Called by TrackTableView on window resize/maximize/restore: force this
    // realized row to re-apply shared column widths and re-measure/arrange
    // at its current slot width, without waiting for a scroll/recycle.
    // Invalidating only this UserControl is not enough: if its DesiredSize
    // is unchanged the inner TrackRowGrid keeps cached column layout (stale
    // Star/pixel widths) until selection/scroll recycles the container.
    // Explicitly invalidate TrackRowGrid and every ancestor up to the
    // ListBoxItem container so the whole visual-tree chain re-runs layout.
    internal void RefreshColumnWidths()
    {
        if (_tableState is null) AttachTableState();
        UpdateColumnLayout();
        TrackRowGrid.InvalidateMeasure();
        TrackRowGrid.InvalidateArrange();
        InvalidateMeasure();
        InvalidateArrange();
        for (DependencyObject? current = VisualTreeHelper.GetParent(this); current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ContentPresenter presenter)
            {
                presenter.InvalidateMeasure();
                presenter.InvalidateArrange();
            }
            else if (current is ListBoxItem item)
            {
                item.InvalidateMeasure();
                item.InvalidateArrange();
                break;
            }
        }
    }

    private void UpdateDividerVisibility()
    {
        Visibility visibility = ShowColumnRules ? Visibility.Visible : Visibility.Collapsed;
        ColDiv1.Visibility = visibility;
        ColDiv2.Visibility = visibility;
        ColDiv3.Visibility = visibility;
        ColDiv4.Visibility = visibility;
        ColDiv5.Visibility = visibility;
        ColDiv6.Visibility = visibility;
    }

    private void UpdateRowBackground()
    {
        Brush target;
        if (_boundTrack is not null && _tableState is not null && _tableState.CurrentPlayingTrackId >= 0 && _boundTrack.Id == _tableState.CurrentPlayingTrackId)
            target = PlayingHighlightBrush;
        else if (_isHovered)
            target = HoverBackgroundBrush;
        else
            target = Brushes.Transparent;

        if (!ReferenceEquals(RowHighlight.Background, target))
            RowHighlight.Background = target; // skip redundant brush invalidation while recycling
    }

    private void UpdateOptionsOpacity()
    {
        OptionsButton.Opacity = (!ShowOptionsOnHoverOnly || _isHovered) ? 1.0 : 0.0;
    }
}
