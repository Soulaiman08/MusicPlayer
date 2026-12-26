using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using MusicPlayer.WinUI.Platform;

namespace MusicPlayer.WinUI.Navigation;

public sealed class TrackTableColumn : INotifyPropertyChanged
{
    private double _weight;
    private double _pixelWidth = -1;
    private bool _isVisible = true;
    private bool _isResizing;
    private bool _isPrimaryFlex;

    internal TrackTableColumn(string key, string title, double weight, double minWidth)
    {
        Key = key;
        Title = title;
        MinWidth = minWidth;
        _weight = weight;
    }

    public string Key { get; }
    public string Title { get; }
    public double MinWidth { get; }
    public double Weight
    {
        get => _weight;
        set
        {
            double next = Math.Max(.1, value);
            if (Math.Abs(_weight - next) < .001) return;
            _weight = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(GridWidth));
        }
    }
    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (_isVisible == value) return;
            _isVisible = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(GridWidth));
            OnPropertyChanged(nameof(EffectiveMinWidth));
        }
    }
    public double PixelWidth => _pixelWidth;
    internal bool IsPrimaryFlex => _isPrimaryFlex;
    public GridLength GridWidth => !IsVisible
        ? new GridLength(0)
        : (_isPrimaryFlex && !_isResizing)
            ? new GridLength(1, GridUnitType.Star)
            : _pixelWidth >= 0
                ? new GridLength(_pixelWidth, GridUnitType.Pixel)
                : new GridLength(Weight, GridUnitType.Star);
    public double EffectiveMinWidth => 0;

    internal bool SetPrimaryFlex(bool isPrimaryFlex)
    {
        if (_isPrimaryFlex == isPrimaryFlex) return false;
        _isPrimaryFlex = isPrimaryFlex;
        OnPropertyChanged(nameof(GridWidth));
        return true;
    }

    internal void SetResizing(bool isResizing)
    {
        if (_isResizing == isResizing) return;
        _isResizing = isResizing;
        OnPropertyChanged(nameof(PixelWidth));
        OnPropertyChanged(nameof(GridWidth));
    }

    internal bool SetPixelWidth(double width)
    {
        width = Math.Max(0, width);
        if (Math.Abs(_pixelWidth - width) < .01) return false;
        _pixelWidth = width;
        OnPropertyChanged(nameof(PixelWidth));
        OnPropertyChanged(nameof(GridWidth));
        return true;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>Persistent column layout and sort state for the WinUI Songs table.</summary>
public sealed class TrackTableState
{
    // Weighted compression: Title (primary) carries 2.4* so it absorbs most
    // of a shrink, Artists 1.3* shares the rest; tight floors below keep the
    // sum of minimums inside the viewport even with the sidebar open.
    private static readonly double[] DefaultWeights = { 2.4, 1.3, 1.5, 0.9, 0.8 };
    private sealed record SavedColumn(string Key, double Weight, bool Visible);
    private sealed record SavedState(List<SavedColumn> Columns, string SortKey, bool Descending);
    private readonly string _path;
    private readonly object _saveGate = new();
    private Timer? _saveTimer;
    private bool _descending;
    private bool _suppressLayoutNotification;
    private bool _layoutFrozen;
    private bool _pendingFrozenNotification;
    private bool _isResizing;
    private int _activeColumn = -1;
    private int _layoutVersion;
    private double _viewportWidth = double.NaN;
    private double _referenceOuterWidth = double.NaN;
    private string _flexDropSignature = "";

    public TrackTableState(string storageKey = "songs")
    {
        string safeKey = new string((storageKey ?? "songs").ToLowerInvariant()
            .Where(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
            .ToArray());
        if (string.IsNullOrWhiteSpace(safeKey)) safeKey = "songs";
        _path = Path.Combine(WinUiAppPaths.AppDataPath, $"table-{safeKey}.json");
        Columns = new ObservableCollection<TrackTableColumn>
        {
            new("Title", "Title", 2.4, 90),
            new("Artist", "Artists", 1.3, 76),
            new("Album", "Album", 1.5, 84),
            new("Genre", "Genres", 0.9, 56),
            new("Year", "Year", .8, 48),
        };
        Load();
        UpdatePrimaryFlexColumns();
        foreach (var column in Columns) column.PropertyChanged += ColumnChanged;
        Columns.CollectionChanged += (_, _) =>
        {
            NotifyLayoutChanged();
        };
    }

    public ObservableCollection<TrackTableColumn> Columns { get; }

    public int VisibleColumnCount => Columns.Count(c => c.IsVisible);

    public bool HasHiddenColumns => VisibleColumnCount < Columns.Count;
    public string SortKey { get; private set; } = "Title";
    public bool Descending => _descending;
    public int ActiveColumn => _activeColumn;
    public int LayoutVersion => _layoutVersion;
    public bool IsResizing => _isResizing;
    public event EventHandler? Changed;
    public event EventHandler? SortChanged;

    public void ToggleSort(string key)
    {
        if (!Columns.Any(c => c.Key == key)) return;
        _descending = SortKey == key && !_descending;
        SortKey = key;
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
        SortChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ToggleActiveColumn(int index)
    {
        if (index < 0 || index >= Columns.Count || !Columns[index].IsVisible) _activeColumn = -1;
        else _activeColumn = _activeColumn == index ? -1 : index;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ClearSelection()
    {
        if (_isResizing || _activeColumn < 0) return;
        _activeColumn = -1;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetLayoutFrozen(bool frozen)
    {
        if (_layoutFrozen == frozen) return;
        _layoutFrozen = frozen;
        if (!frozen && _pendingFrozenNotification)
        {
            _pendingFrozenNotification = false;
            NotifyLayoutChanged();
        }
    }

    public void BeginResize(IReadOnlyList<double>? actualWidths = null)
    {
        _isResizing = true;
        _suppressLayoutNotification = true;
        try
        {
            for (int i = 0; i < Columns.Count; i++)
            {
                var column = Columns[i];
                if (actualWidths is not null && i < actualWidths.Count && double.IsFinite(actualWidths[i]) && actualWidths[i] > 0)
                    column.SetPixelWidth(actualWidths[i]);
                column.SetResizing(true);
            }
        }
        finally { _suppressLayoutNotification = false; }
    }

    public void EndResize()
    {
        _isResizing = false;
        // Manual drag commit: the user's exact pixel widths are the new
        // delta baseline for every later sidebar toggle.
        if (double.IsFinite(_viewportWidth) && _viewportWidth > 0)
            _lastViewportWidth = _viewportWidth;
        _suppressLayoutNotification = true;
        try
        {
            var primary = Columns.FirstOrDefault(c => c.IsVisible);
            foreach (var column in Columns)
            {
                column.SetPrimaryFlex(ReferenceEquals(column, primary));
                column.SetResizing(false);
            }
        }
        finally { _suppressLayoutNotification = false; }
        NotifyLayoutChanged();
    }

    public void SetViewportWidth(double width, double? referenceOuterWidth = null, bool flexOnly = false)
    {
        if (!double.IsFinite(width) || width <= 0) return;
        _viewportWidth = width;
        // Pixel widths are always derived from the REALIZED viewport width.
        // The old +164 "reference outer width" (collapsed-sidebar equivalent)
        // let pixel widths sum past the real viewport whenever the primary
        // share was smaller than the sidebar delta, pushing Year/⋮ off-edge.
        // During a sidebar animation flexOnly keeps Album/Genres/Year frozen
        // (60 FPS); the settled sync redistributes everything once.
        bool needsInitial = double.IsNaN(_referenceOuterWidth)
            || Columns.Any(c => c.IsVisible && !c.IsPrimaryFlex && c.PixelWidth < 0);
        bool widthChanged = !double.IsNaN(_referenceOuterWidth)
            && Math.Abs(_referenceOuterWidth - width) > 1.0;
        if (!needsInitial && !widthChanged) return;
        _referenceOuterWidth = width;
        // Initial calculation always gets the full distribution. Afterwards,
        // flex-only viewport tracking runs the DELTA path: only the first
        // two visible columns shift (76% / remainder, floored with spill),
        // preserving every manual drag-resize ratio exactly.
        bool effectiveFlexOnly = flexOnly && !needsInitial;
        if (!(effectiveFlexOnly && ApplyFlexDelta(width)))
            RecalculatePixelWidths(effectiveFlexOnly);
    }

    private double _lastViewportWidth = double.NaN;

    /// <summary>Applies a viewport delta to the first two visible columns
    /// only (76% primary, remainder to secondary, floored with spillover).
    /// Returns false when no valid baseline exists or both flex columns are
    /// floored and overflow remains (caller falls back to the weighted pass).</summary>
    private bool ApplyFlexDelta(double newWidth)
    {
        if (!double.IsFinite(_lastViewportWidth)) return false;
        double delta = newWidth - _lastViewportWidth;
        if (Math.Abs(delta) < 0.5)
        {
            _lastViewportWidth = newWidth;
            return true;
        }
        var visible = Columns.Where(c => c.IsVisible).ToList();
        if (visible.Count == 0) return false;
        var primary = visible[0];
        var secondary = visible.Count > 1 ? visible[1] : null;
        if (primary.PixelWidth <= 0 || (secondary is not null && secondary.PixelWidth <= 0))
            return false; // no baseline widths yet: weighted pass initializes

        double pW = primary.PixelWidth;
        double sW = secondary?.PixelWidth ?? 0;
        double pNew = Math.Max(primary.MinWidth, pW + (secondary is null ? delta : delta * 0.76));
        double remainingDelta = delta - (pNew - pW);
        double sNew = sW;
        if (secondary is not null)
        {
            sNew = Math.Max(secondary.MinWidth, sW + remainingDelta);
            remainingDelta -= sNew - sW;
        }
        if (Math.Abs(remainingDelta) > 0.5)
            return false; // both floored: let the weighted pass drop columns

        bool changed = false;
        _suppressLayoutNotification = true;
        try
        {
            changed |= primary.SetPixelWidth(pNew);
            if (secondary is not null) changed |= secondary.SetPixelWidth(sNew);
        }
        finally { _suppressLayoutNotification = false; }
        _lastViewportWidth = newWidth;
        if (changed) NotifyLayoutChanged();
        return true;
    }

    public void SetColumnVisible(string key, bool visible)
    {
        var column = Columns.FirstOrDefault(c => c.Key == key);
        if (column is null) return;
        // Keep at least one descriptive text column visible.
        if (!visible && Columns.Count(c => c.IsVisible) <= 1) return;
        _suppressLayoutNotification = true;
        try
        {
            column.IsVisible = visible;
            UpdatePrimaryFlexColumns();
        }
        finally { _suppressLayoutNotification = false; }
        if (!visible && Columns.IndexOf(column) == _activeColumn) _activeColumn = -1;
        if (!RecalculatePixelWidths()) NotifyLayoutChanged();
    }

    public void RestoreColumns()
    {
        _suppressLayoutNotification = true;
        try
        {
            for (int i = 0; i < Columns.Count; i++)
            {
                Columns[i].Weight = DefaultWeights[i];
                Columns[i].IsVisible = true;
            }
            UpdatePrimaryFlexColumns();
        }
        finally { _suppressLayoutNotification = false; }
        if (!RecalculatePixelWidths()) NotifyLayoutChanged();
    }

    public void ResizeBoundaryFromStart(int leftColumnIndex, int rightColumnIndex, double deltaFromStart, double initialLeftWidth, double initialRightWidth)
    {
        if (leftColumnIndex < 0 || rightColumnIndex <= leftColumnIndex || rightColumnIndex >= Columns.Count) return;
        if (!double.IsFinite(_viewportWidth) || _viewportWidth <= 84) return;
        var left = Columns[leftColumnIndex];
        var right = Columns[rightColumnIndex];
        if (!left.IsVisible || !right.IsVisible) return;

        double starTotal = Columns.Where(c => c.IsVisible).Sum(c => c.Weight);
        double pairPixels = initialLeftWidth + initialRightWidth;
        var (nextLeftPixels, nextRightPixels) = GetResizedPair(left, right, deltaFromStart, initialLeftWidth, pairPixels);
        double availableWidth = _viewportWidth - 84;
        _suppressLayoutNotification = true;
        try
        {
            left.Weight = nextLeftPixels / availableWidth * starTotal;
            right.Weight = Math.Max(.1, nextRightPixels / availableWidth * starTotal);
            left.SetPixelWidth(nextLeftPixels);
            right.SetPixelWidth(nextRightPixels);
        }
        finally { _suppressLayoutNotification = false; }
        NotifyLayoutChanged();
    }

    /// <summary>Updates only the two live pixel widths; persistence/layout notifications wait for commit.</summary>
    public void PreviewResizeBoundaryFromStart(int leftColumnIndex, int rightColumnIndex, double deltaFromStart, double initialLeftWidth, double initialRightWidth)
    {
        if (leftColumnIndex < 0 || rightColumnIndex <= leftColumnIndex || rightColumnIndex >= Columns.Count) return;
        var left = Columns[leftColumnIndex];
        var right = Columns[rightColumnIndex];
        if (!left.IsVisible || !right.IsVisible) return;

        var (nextLeftPixels, nextRightPixels) = GetResizedPair(left, right, deltaFromStart, initialLeftWidth, initialLeftWidth + initialRightWidth);
        _suppressLayoutNotification = true;
        try
        {
            left.SetPixelWidth(nextLeftPixels);
            right.SetPixelWidth(nextRightPixels);
        }
        finally { _suppressLayoutNotification = false; }
    }

    private static (double Left, double Right) GetResizedPair(TrackTableColumn left, TrackTableColumn right, double delta, double initialLeft, double pairPixels)
    {
        if (pairPixels < left.MinWidth + right.MinWidth)
            return (initialLeft, pairPixels - initialLeft);
        double min = left.MinWidth;
        double max = Math.Max(min, pairPixels - right.MinWidth);
        double nextLeft = Math.Clamp(initialLeft + delta, min, max);
        return (nextLeft, pairPixels - nextLeft);
    }

    private void UpdatePrimaryFlexColumns()
    {
        var primary = Columns.FirstOrDefault(c => c.IsVisible);
        foreach (var column in Columns)
            column.SetPrimaryFlex(ReferenceEquals(column, primary));
    }

    private bool RecalculatePixelWidths(bool flexOnly = false)
    {
        if (double.IsNaN(_viewportWidth) || _viewportWidth <= 84) return false;
        var primary = Columns.FirstOrDefault(c => c.IsVisible);
        if (primary is null) return false;
        _lastViewportWidth = _viewportWidth;
        double remaining = Math.Max(0, _viewportWidth - 84); // fixed 48px artwork + 36px action cells

        if (flexOnly)
        {
            // Sidebar animation: ONLY the first two VISIBLE columns flex -
            // primary absorbs ~76% of the flex space, secondary ~24% -
            // regardless of which columns those are (Title/Artists may be
            // hidden by the user). Every later visible column keeps its
            // exact current pixel width (manual drag-resizes included);
            // frozen columns are never recalculated here.
            var visibleCols = Columns.Where(c => c.IsVisible).ToList();
            var flexCols = visibleCols.Take(2).ToList();
            var fixedCols = visibleCols.Skip(2).ToList();
            double FlexWeight(TrackTableColumn c) => ReferenceEquals(c, flexCols[0]) ? 2.4 : 0.75;
            double FrozenWidth(TrackTableColumn c) => c.PixelWidth > 0 ? c.PixelWidth : c.MinWidth;
            while (fixedCols.Sum(FrozenWidth) + flexCols.Sum(c => c.MinWidth) > remaining && fixedCols.Count > 0)
            {
                var drop = fixedCols.FirstOrDefault(c => c.Key == "Year")
                    ?? fixedCols.FirstOrDefault(c => c.Key == "Genres")
                    ?? fixedCols[0];
                fixedCols.Remove(drop);
            }
            // Overflow-threshold crossing (the dropped set changed): fall
            // through to the full redistribution below instead of keeping
            // frozen widths. This is one of only three moments full
            // recalculation is allowed (initial load, show/hide/restore via
            // their direct calls, and this threshold crossing).
            string droppedSignature = string.Join(",", Columns
                .Where(c => c.IsVisible && !flexCols.Contains(c) && !fixedCols.Contains(c))
                .Select(c => c.Key));
            if (!string.Equals(droppedSignature, _flexDropSignature, StringComparison.Ordinal))
            {
                _flexDropSignature = droppedSignature;
                goto FullRecalculate;
            }
            double fixedSum = fixedCols.Sum(FrozenWidth);
            double flexSpace = Math.Max(0, remaining - fixedSum);
            double flexFloorSum = flexCols.Sum(c => c.MinWidth);
            double flexWeightTotal = flexCols.Sum(FlexWeight);
            bool flexChanged = false;
            _suppressLayoutNotification = true;
            try
            {
                foreach (var column in Columns)
                {
                    flexChanged |= column.SetPrimaryFlex(ReferenceEquals(column, primary));
                    if (!column.IsVisible)
                    {
                        flexChanged |= column.SetPixelWidth(0);
                    }
                    else if (flexCols.Contains(column))
                    {
                        double w = flexFloorSum <= flexSpace && flexWeightTotal > 0
                            ? column.MinWidth + (flexSpace - flexFloorSum) * FlexWeight(column) / flexWeightTotal
                            : flexFloorSum > 0 ? column.MinWidth * (flexSpace / flexFloorSum) : 0;
                        flexChanged |= column.SetPixelWidth(Math.Max(0, w));
                    }
                    else if (fixedCols.Contains(column))
                    {
                        // NEVER touch a frozen column's width (manual
                        // drag-resizes are sacred); only initialize a column
                        // that was never calculated.
                        if (column.PixelWidth <= 0)
                            flexChanged |= column.SetPixelWidth(column.MinWidth);
                    }
                    else
                    {
                        flexChanged |= column.SetPixelWidth(0); // dropped this pass
                    }
                }
            }
            finally { _suppressLayoutNotification = false; }
            if (flexChanged) NotifyLayoutChanged();
            return flexChanged;
        }

        FullRecalculate:
        // Weighted compression that can NEVER overflow (mirrors WPF): every
        // visible column gets its floor first, the surplus is shared by
        // weight. If even the floors do not fit, the lowest-priority columns
        // (Year, then Genres, then Album) drop out of this pass (width 0;
        // visibility/user state untouched, they return when widened).
        var active = Columns.Where(c => c.IsVisible).ToList();
        foreach (string dropKey in new[] { "Year", "Genres", "Album" })
        {
            if (active.Sum(c => c.MinWidth) <= remaining) break;
            var drop = active.FirstOrDefault(c => c.Key == dropKey && !ReferenceEquals(c, primary));
            if (drop is not null) active.Remove(drop);
        }
        // Remember the dropped set so a later flex-only pass can detect the
        // threshold crossing and fall through to this full redistribution.
        _flexDropSignature = string.Join(",", Columns
            .Where(c => c.IsVisible && !active.Contains(c))
            .Select(c => c.Key));
        double floorSum = active.Sum(c => c.MinWidth);
        double weightTotal = active.Sum(c => c.Weight);
        if (weightTotal <= 0) return false;
        bool changed = false;
        _suppressLayoutNotification = true;
        try
        {
            foreach (var column in Columns)
            {
                changed |= column.SetPrimaryFlex(ReferenceEquals(column, primary));
                if (!column.IsVisible || !active.Contains(column))
                {
                    changed |= column.SetPixelWidth(0);
                    continue;
                }
                double width = floorSum <= remaining
                    ? column.MinWidth + (remaining - floorSum) * column.Weight / weightTotal
                    : floorSum > 0 ? column.MinWidth * (remaining / floorSum) : 0;
                changed |= column.SetPixelWidth(Math.Max(0, width));
            }
        }
        finally { _suppressLayoutNotification = false; }
        if (changed) NotifyLayoutChanged();
        return changed;
    }

    public IEnumerable<ArtworkNavigationItem> Sort(IEnumerable<ArtworkNavigationItem> rows)
    {
        Func<ArtworkNavigationItem, object?> selector = SortKey switch
        {
            "Artist" => item => item.Artist,
            "Album" => item => item.Album,
            "Genre" => item => item.Genre,
            "Year" => item => item.Track?.Year ?? 0,
            _ => item => item.Title,
        };
        return Descending
            ? rows.OrderByDescending(selector, ObjectComparer.Instance)
            : rows.OrderBy(selector, ObjectComparer.Instance);
    }

    private void ColumnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TrackTableColumn.GridWidth) or nameof(TrackTableColumn.EffectiveMinWidth) or nameof(TrackTableColumn.IsVisible) or nameof(TrackTableColumn.Weight))
        {
            if (!_suppressLayoutNotification) NotifyLayoutChanged();
        }
    }

    private void NotifyLayoutChanged()
    {
        if (_layoutFrozen)
        {
            _pendingFrozenNotification = true;
            return;
        }
        _layoutVersion++;
        ScheduleSave();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void ScheduleSave()
    {
        lock (_saveGate)
        {
            if (_saveTimer is null) _saveTimer = new Timer(_ => Save(), null, 250, Timeout.Infinite);
            else _saveTimer.Change(250, Timeout.Infinite);
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var saved = JsonSerializer.Deserialize<SavedState>(WinUiAppPaths.ReadAllTextShared(_path));
            if (saved is null) return;
            foreach (var item in saved.Columns)
            {
                var column = Columns.FirstOrDefault(c => c.Key == item.Key);
                if (column is null) continue;
                column.Weight = Math.Clamp(item.Weight, .1, 12);
                column.IsVisible = item.Visible;
            }
            if (Columns.Count(c => c.IsVisible) == 0) Columns[0].IsVisible = true;
            if (Columns.Any(c => c.Key == saved.SortKey)) SortKey = saved.SortKey;
            _descending = saved.Descending;
        }
        catch { }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var saved = new SavedState(Columns.Select(c => new SavedColumn(c.Key, c.Weight, c.IsVisible)).ToList(), SortKey, Descending);
            lock (_saveGate)
                WinUiAppPaths.AtomicWriteAllText(_path, JsonSerializer.Serialize(saved));
        }
        catch { }
    }

    private sealed class ObjectComparer : IComparer<object?>
    {
        public static readonly ObjectComparer Instance = new();
        public int Compare(object? x, object? y) =>
            x is int left && y is int right ? left.CompareTo(right) :
            StringComparer.CurrentCultureIgnoreCase.Compare(x?.ToString(), y?.ToString());
    }
}
