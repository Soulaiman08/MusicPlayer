using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;

namespace MusicPlayer.Views.Controls;

/// <summary>Single column descriptor inside a unified <see cref="TrackTableState"/>.</summary>
public sealed class TrackTableColumn : INotifyPropertyChanged
{
    private double _weight;
    private double _pixelWidth;
    private bool _isVisible = true;
    private bool _isResizing;
    private bool _isPrimaryFlex;

    internal TrackTableColumn(string key, string title, double weight, double minWidth)
    {
        Key = key;
        Title = title;
        MinWidth = minWidth;
        _weight = Math.Max(0.1, weight);
    }

    public string Key { get; }
    public string Title { get; }
    public double MinWidth { get; }

    public double Weight
    {
        get => _weight;
        set
        {
            double next = Math.Max(0.1, value);
            if (Math.Abs(_weight - next) < 0.001) return;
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
        }
    }

    public double PixelWidth => _pixelWidth;
    internal bool IsPrimaryFlex => _isPrimaryFlex;
    internal bool IsResizing => _isResizing;

    public GridLength GridWidth => !IsVisible
        ? new GridLength(0, GridUnitType.Pixel)
        : (_isPrimaryFlex && !_isResizing)
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(Math.Max(0, _pixelWidth), GridUnitType.Pixel);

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
        if (_pixelWidth.Equals(width)) return false;
        _pixelWidth = width;
        OnPropertyChanged(nameof(PixelWidth));
        OnPropertyChanged(nameof(GridWidth));
        return true;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>
/// Unified column layout, resize, and active-track state shared synchronously by
/// <see cref="TrackTableHeader"/> and every realized <see cref="TrackTableRow"/>.
/// </summary>
public sealed class TrackTableState : INotifyPropertyChanged
{
    private const double FixedCellsWidth = 88.0; // 48px art + 40px options
    private readonly double[] _defaultWeights;
    private int _active = -1;
    private int _hover = -1;
    private int _currentPlayingTrackId = -1;
    private bool _suppressLayoutNotification;
    private bool _isResizing;
    private double _viewportWidth = double.NaN;
    private double _lastCalculatedViewportWidth = double.NaN;

    public TrackTableState(string key, string[] labels, double[] weights, double[] minimums, string[]? columnKeys = null)
    {
        if (labels.Length != weights.Length || labels.Length != minimums.Length)
            throw new ArgumentException("labels, weights and minimums must line up");

        Key = key;
        Labels = labels;
        Weights = weights;
        _defaultWeights = (double[])weights.Clone();

        var cols = new List<TrackTableColumn>(labels.Length);
        for (int i = 0; i < labels.Length; i++)
        {
            string colKey = columnKeys != null && i < columnKeys.Length ? columnKeys[i] : InferKey(labels[i]);
            cols.Add(new TrackTableColumn(colKey, labels[i], weights[i], minimums[i]));
        }
        Columns = cols;
        Hidden = new ObservableCollection<string>();

        UpdatePrimaryFlexColumns();
        foreach (var col in Columns)
            col.PropertyChanged += Column_PropertyChanged;
    }

    private static string InferKey(string label) => label.Trim().ToLowerInvariant() switch
    {
        "title" => "Title",
        "artists" or "artist" => "Artist",
        "album" => "Album",
        "genres" or "genre" => "Genre",
        "year" => "Year",
        "time" or "duration" => "Time",
        _ => label
    };

    public string Key { get; }
    public string[] Labels { get; }
    public double[] Weights { get; }
    public IReadOnlyList<TrackTableColumn> Columns { get; }
    public ObservableCollection<string> Hidden { get; }

    public int ColumnCount => Columns.Count;

    public int VisibleColumnCount => Columns.Count(c => c.IsVisible);

    public bool HasHiddenColumns => VisibleColumnCount < Columns.Count;
    public int CurrentPlayingTrackId => _currentPlayingTrackId;

    public string ColumnKey(int index) => Key + "Col" + (index + 1);
    public bool IsHidden(int index) => index < 0 || index >= Columns.Count || !Columns[index].IsVisible;

    public event EventHandler? Changed;
    public event EventHandler? ColumnWidthsChanged;
    public event EventHandler? PlayingTrackChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    public int Active
    {
        get => _active;
        set
        {
            if (_active == value) return;
            _active = value;
            Raise(nameof(Active));
            Raise(nameof(ActiveColumnKey));
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public string ActiveColumnKey => _active >= 0 ? ColumnKey(_active) : string.Empty;

    public int Hover
    {
        get => _hover;
        set
        {
            if (_hover == value) return;
            _hover = value;
            Raise(nameof(Hover));
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SetPlayingTrackId(int trackId)
    {
        if (_currentPlayingTrackId == trackId) return;
        _currentPlayingTrackId = trackId;
        PlayingTrackChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ToggleActive(int index)
    {
        if (IsHidden(index)) { Active = -1; return; }
        Active = _active == index ? -1 : index;
    }

    public void ClearSelection()
    {
        if (_isResizing || _active < 0) return;
        Active = -1;
    }

    public void SetViewportWidth(double width, bool flexOnly = false)
    {
        if (!double.IsFinite(width) || width <= 0) return;
        if (Math.Abs(_viewportWidth - width) <= 0.5) return; // ignore subpixel/sidebar animation noise
        _viewportWidth = width;
        _widthSnapshot = null; // primary remainder depends on the viewport
        // Width genuinely changed (window resize, scrollbar appear/disappear,
        // sidebar settle). Header and rows now consume integer pixel widths
        // with no star to absorb the delta, so the shared widths must be
        // re-derived from the new viewport or the table stops filling its
        // width. The >1px gate keeps sub-pixel noise out; callers are already
        // coalesced (one sync per settled layout pass). During a sidebar
        // animation flexOnly keeps Album/Genres/Year frozen (60 FPS).
        if (double.IsNaN(_lastCalculatedViewportWidth)
            || Math.Abs(_lastCalculatedViewportWidth - width) > 1.0)
        {
            // Delta is the ONLY viewport-change path whenever a baseline
            // exists (window resize AND sidebar toggle alike): flex columns
            // shift by their shares of the delta and every manual resize -
            // on any column - survives untouched. The weighted pass runs
            // only when there is no baseline yet (cold start) or both flex
            // columns floor out (overflow fallback in ApplyFlexDelta).
            if (!ApplyFlexDelta(width))
                RecalculatePixelWidths(flexOnly);
        }
    }

    private double _lastViewportWidth = double.NaN;

    /// <summary>Applies a viewport width delta to the first two visible
    /// columns only (76% primary, remainder to secondary, floored with
    /// spillover to the other). Returns false when no valid baseline exists
    /// or both flex columns are floored and overflow remains.</summary>
    private bool ApplyFlexDelta(double newWidth)
    {
        if (!double.IsFinite(_lastViewportWidth)) return false;
        double delta = newWidth - _lastViewportWidth;
        if (Math.Abs(delta) < 1.0)
        {
            // Sub-pixel settle noise: zero work, no width mutation (avoids
            // the post-collapse twitch from a final <1px redistribution).
            _lastViewportWidth = newWidth;
            _lastCalculatedViewportWidth = newWidth;
            return true;
        }
        var visible = Columns.Where(c => c.IsVisible).ToList();
        if (visible.Count == 0) return false;
        var primary = visible[0];
        var secondary = visible.Count > 1 ? visible[1] : null;
        if (primary.PixelWidth <= 0 || (secondary is not null && secondary.PixelWidth <= 0))
            return false; // no baseline widths yet: weighted pass initializes
        if (visible.Any(c => c.PixelWidth <= 0))
            return false; // a dropped/uninitialized column exists: weighted pass restores it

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
        _lastCalculatedViewportWidth = newWidth;
        if (changed) NotifyColumnWidthsChanged();
        return true;
    }

    public bool SetMasterPrimaryWidth(double width)
    {
        if (!double.IsFinite(width) || width < 0) return false;
        var primary = Columns.FirstOrDefault(c => c.IsVisible);
        if (primary is null) return false;

        _suppressLayoutNotification = true;
        bool changed;
        try { changed = primary.SetPixelWidth(width); }
        finally { _suppressLayoutNotification = false; }

        if (changed) NotifyColumnWidthsChanged();
        return changed;
    }

    // Broadcast realized header ActualWidths into the shared pixel widths so
    // every row column boundary matches the header exactly, even if a
    // viewport recalculation lagged one layout pass behind a maximize. One
    // notification fans out to header (ApplyWidths) and all realized rows.
    public bool SetColumnPixelWidths(IReadOnlyList<double> widths)
    {
        if (widths is null) return false;
        _suppressLayoutNotification = true;
        bool changed = false;
        try
        {
            int count = Math.Min(Columns.Count, widths.Count);
            for (int i = 0; i < count; i++)
            {
                double width = widths[i];
                if (!double.IsFinite(width) || width < 0) continue;
                // Never persist a 0 width for a visible column: during
                // minimize/maximize transitions header ActualWidths can read
                // 0 before layout; broadcasting that blanked every secondary
                // row column until user interaction forced a re-layout.
                if (width <= 0 && Columns[i].IsVisible) continue;
                changed |= Columns[i].SetPixelWidth(width);
            }
        }
        finally { _suppressLayoutNotification = false; }

        if (changed) NotifyColumnWidthsChanged();
        return changed;
    }

    public void InitializeColumnWidths(double width)
    {
        SetViewportWidth(width);
        if (double.IsNaN(_lastCalculatedViewportWidth))
            RecalculatePixelWidths();
    }

    /// <summary>Guarantees concrete proportional pixel widths for every
    /// visible column. Tables first shown while collapsed (Folders root /
    /// Folder Details) can miss their initial calculation: secondary columns
    /// stay at 0px and the star Title column absorbs the whole row. This
    /// recalculates only while some visible column still has no width, so
    /// user-resized widths are preserved afterwards.</summary>
    public bool EnsureColumnWidthsCalculated(double width, bool flexOnly = false)
    {
        if (!double.IsFinite(width) || width <= FixedCellsWidth) return false;
        SetViewportWidth(width, flexOnly);
        bool needsCalculation = Columns.Any(column => column.IsVisible && column.PixelWidth <= 0);
        return needsCalculation && RecalculatePixelWidths(flexOnly);
    }

    public void ShowColumn(int index)
    {
        if (index < 0 || index >= Columns.Count) return;
        if (Columns[index].IsVisible) return;
        _suppressLayoutNotification = true;
        try
        {
            Columns[index].IsVisible = true;
            Hidden.Remove(ColumnKey(index));
            UpdatePrimaryFlexColumns();
            Raise(nameof(VisibleColumnCount));
            Raise(nameof(HasHiddenColumns));
        }
        finally { _suppressLayoutNotification = false; }
        if (!RecalculatePixelWidths()) NotifyColumnWidthsChanged();
    }

    public void HideColumn(int index)
    {
        if (index < 0 || index >= Columns.Count) return;
        if (!Columns[index].IsVisible) return;
        if (Columns.Count(c => c.IsVisible) <= 1) return;
        _suppressLayoutNotification = true;
        try
        {
            Columns[index].IsVisible = false;
            Raise(nameof(VisibleColumnCount));
            Raise(nameof(HasHiddenColumns));
            string key = ColumnKey(index);
            if (!Hidden.Contains(key)) Hidden.Add(key);
            UpdatePrimaryFlexColumns();
        }
        finally { _suppressLayoutNotification = false; }
        if (Active == index) Active = -1;
        if (!RecalculatePixelWidths()) NotifyColumnWidthsChanged();
    }

    public void RestoreAll()
    {
        _suppressLayoutNotification = true;
        try
        {
            for (int i = 0; i < Columns.Count; i++)
            {
                Weights[i] = _defaultWeights[i];
                Columns[i].Weight = _defaultWeights[i];
                Columns[i].IsVisible = true;
            }
            Hidden.Clear();
            UpdatePrimaryFlexColumns();
            Raise(nameof(VisibleColumnCount));
            Raise(nameof(HasHiddenColumns));
        }
        finally { _suppressLayoutNotification = false; }
        Active = -1;
        if (!RecalculatePixelWidths()) NotifyColumnWidthsChanged();
    }

    public void BeginResize(IReadOnlyList<double>? actualWidths = null)
    {
        _isResizing = true;
        _suppressLayoutNotification = true;
        try
        {
            for (int i = 0; i < Columns.Count; i++)
            {
                var col = Columns[i];
                if (actualWidths is not null && i < actualWidths.Count && double.IsFinite(actualWidths[i]) && actualWidths[i] > 0)
                    col.SetPixelWidth(actualWidths[i]);
                col.SetResizing(true);
            }
        }
        finally { _suppressLayoutNotification = false; }
        NotifyColumnWidthsChanged();
    }

    public void PreviewResizeBoundaryFromStart(int leftColIndex, int rightColIndex, double deltaFromStart, double initialLeftWidth, double initialRightWidth)
    {
        if (leftColIndex < 0 || rightColIndex <= leftColIndex || rightColIndex >= Columns.Count) return;
        var left = Columns[leftColIndex];
        var right = Columns[rightColIndex];
        if (!left.IsVisible || !right.IsVisible) return;

        var (nextLeft, nextRight) = GetResizedPair(left, right, deltaFromStart, initialLeftWidth, initialLeftWidth + initialRightWidth);
        _suppressLayoutNotification = true;
        try
        {
            left.SetPixelWidth(nextLeft);
            right.SetPixelWidth(nextRight);
        }
        finally { _suppressLayoutNotification = false; }
        NotifyColumnWidthsChanged();
    }

    public void ResizeBoundaryFromStart(int leftColIndex, int rightColIndex, double deltaFromStart, double initialLeftWidth, double initialRightWidth)
    {
        if (leftColIndex < 0 || rightColIndex <= leftColIndex || rightColIndex >= Columns.Count) return;
        if (!double.IsFinite(_viewportWidth) || _viewportWidth <= FixedCellsWidth) return;
        var left = Columns[leftColIndex];
        var right = Columns[rightColIndex];
        if (!left.IsVisible || !right.IsVisible) return;

        double starTotal = Columns.Where(c => c.IsVisible).Sum(c => c.Weight);
        var (nextLeft, nextRight) = GetResizedPair(left, right, deltaFromStart, initialLeftWidth, initialLeftWidth + initialRightWidth);
        double available = _viewportWidth - FixedCellsWidth;
        _suppressLayoutNotification = true;
        try
        {
            left.Weight = nextLeft / available * starTotal;
            right.Weight = Math.Max(0.1, nextRight / available * starTotal);
            Weights[leftColIndex] = left.Weight;
            Weights[rightColIndex] = right.Weight;
            left.SetPixelWidth(nextLeft);
            right.SetPixelWidth(nextRight);
        }
        finally { _suppressLayoutNotification = false; }
        NotifyColumnWidthsChanged();
    }

    public void EndResize()
    {
        _isResizing = false;
        if (double.IsFinite(_viewportWidth) && _viewportWidth > 0)
        {
            _lastCalculatedViewportWidth = _viewportWidth;
            // Manual drag commit: the user's exact pixel widths are the new
            // delta baseline for every later sidebar toggle.
            _lastViewportWidth = _viewportWidth;
        }
        _suppressLayoutNotification = true;
        try
        {
            var primary = Columns.FirstOrDefault(c => c.IsVisible);
            foreach (var col in Columns)
            {
                col.SetPrimaryFlex(ReferenceEquals(col, primary));
                col.SetResizing(false);
            }
        }
        finally { _suppressLayoutNotification = false; }
        NotifyColumnWidthsChanged();
    }

    /// <summary>
    /// Applies the shared column layout to a header or row grid. The exact
    /// same integer pixel GridLengths are produced for both grids: no grid
    /// ever evaluates a star independently, so a sub-pixel width difference
    /// can no longer shift the resizable boundaries. The primary column gets
    /// the floored remainder so the table never overflows its viewport.
    /// </summary>
    /// <summary>Exact integer pixel width per column (0 when hidden). The
    /// primary gets the floored remainder so the table never overflows.
    /// A value &lt;= 0 means "not calculated yet".</summary>
    private double[] ResolveColumnWidths()
    {
        var widths = new double[Columns.Count];
        var primary = Columns.FirstOrDefault(c => c.IsVisible);
        double roundedSecondary = 0;
        for (int i = 0; i < Columns.Count; i++)
        {
            var column = Columns[i];
            if (!column.IsVisible) { widths[i] = 0; continue; }
            if (ReferenceEquals(column, primary)) continue; // remainder below
            if (column.PixelWidth > 0)
            {
                // ONE rounding point shared by header, rows and the overlay.
                widths[i] = Math.Round(column.PixelWidth);
                roundedSecondary += widths[i];
            }
            else
            {
                widths[i] = 0; // not calculated yet
            }
        }
        if (primary is not null)
        {
            int primaryIndex = -1;
            for (int i = 0; i < Columns.Count; i++)
                if (ReferenceEquals(Columns[i], primary)) { primaryIndex = i; break; }
            if (primaryIndex >= 0)
                // -1 reserves the rightmost border pixel inside the clip.
                widths[primaryIndex] = double.IsFinite(_viewportWidth) && _viewportWidth > FixedCellsWidth
                    ? Math.Max(0, Math.Floor(_viewportWidth - FixedCellsWidth - roundedSecondary) - 1)
                    : Math.Round(primary.PixelWidth);
        }

        // Hard guarantee: the rounded sum NEVER exceeds the floored row
        // viewport budget. If floored flex columns + frozen secondaries
        // still overflow (window shrink), drop Year -> Genres -> Album in
        // this same pass, then scale as a last resort - so Year/⋮ can never
        // be pushed past the right edge.
        if (double.IsFinite(_viewportWidth) && _viewportWidth > FixedCellsWidth)
        {
            double budget = Math.Max(0, Math.Floor(_viewportWidth - FixedCellsWidth) - 1);
            double total = widths.Sum();
            if (total > budget)
            {
                foreach (string dropKey in new[] { "Year", "Genres", "Album" })
                {
                    if (total <= budget) break;
                    for (int i = 0; i < Columns.Count; i++)
                    {
                        if (Columns[i].Key != dropKey || ReferenceEquals(Columns[i], primary)) continue;
                        total -= widths[i];
                        widths[i] = 0;
                        break;
                    }
                }
                if (total > budget && total > 0)
                {
                    double scale = budget / total;
                    for (int i = 0; i < widths.Length; i++)
                        widths[i] = Math.Floor(widths[i] * scale);
                }
            }
        }
        return widths;
    }

    // Single atomic integer snapshot shared by header AND rows: computed
    // once per state change and consumed verbatim by both grids, so they can
    // never read slightly different widths from separate layout passes.
    private int[]? _widthSnapshot;

    internal int[] GetPixelWidthSnapshot()
    {
        if (_widthSnapshot is not null) return _widthSnapshot;
        var widths = ResolveColumnWidths();
        var snapshot = new int[widths.Length];
        for (int i = 0; i < widths.Length; i++)
            snapshot[i] = widths[i] > 0 ? (int)Math.Round(widths[i]) : 0;
        _widthSnapshot = snapshot;
        return snapshot;
    }

    /// <summary>Exact X of the boundary at the left edge of
    /// <paramref name="leftColumnIndex"/>, from the same rounded pixel widths
    /// the header and rows consume (48px fixed artwork column first). Used by
    /// the resize-handle overlay so thumbs sit exactly on the divider.</summary>
    public double GetColumnBoundaryOffset(int leftColumnIndex)
    {
        var widths = GetPixelWidthSnapshot();
        double x = 48; // fixed artwork column
        for (int i = 0; i < leftColumnIndex && i < widths.Length; i++)
            x += widths[i];
        return x;
    }

    public void ApplyColumnWidths(ColumnDefinitionCollection definitions)
    {
        for (int i = 0; i < definitions.Count; i++)
        {
            if (definitions[i].MinWidth != 0)
                definitions[i].MinWidth = 0;
        }

        int count = Columns.Count;
        var snapshot = GetPixelWidthSnapshot();
        for (int i = 0; i < count && i + 1 < definitions.Count; i++)
        {
            var column = Columns[i];
            // Star fallback only until the first width calculation.
            int width = i < snapshot.Length ? snapshot[i] : 0;
            var target = width > 0
                ? new GridLength(width, GridUnitType.Pixel)
                : column.IsVisible ? column.GridWidth : new GridLength(0, GridUnitType.Pixel);
            var def = definitions[i + 1];
            if (!def.Width.Equals(target))
                def.Width = target;
        }
        // Collapse unused 5th slot on 4-column tables (6-column grid layout with 5 text slots).
        if (count == 4 && definitions.Count >= 7)
        {
            var zero = new GridLength(0, GridUnitType.Pixel);
            if (!definitions[5].Width.Equals(zero))
                definitions[5].Width = zero;
        }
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
        foreach (var col in Columns)
            col.SetPrimaryFlex(ReferenceEquals(col, primary));
    }

    private bool RecalculatePixelWidths(bool flexOnly = false)
    {
        if (!double.IsFinite(_viewportWidth) || _viewportWidth <= FixedCellsWidth) return false;
        var primary = Columns.FirstOrDefault(c => c.IsVisible);
        if (primary is null) return false;
        _lastCalculatedViewportWidth = _viewportWidth;
        _lastViewportWidth = _viewportWidth;
        double remaining = Math.Max(0, _viewportWidth - FixedCellsWidth);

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
            double fixedSum = fixedCols.Sum(FrozenWidth);
            double flexSpace = Math.Max(0, remaining - fixedSum);
            double flexFloorSum = flexCols.Sum(c => c.MinWidth);
            double flexWeightTotal = flexCols.Sum(FlexWeight);
            bool flexChanged = false;
            _suppressLayoutNotification = true;
            try
            {
                foreach (var col in Columns)
                {
                    flexChanged |= col.SetPrimaryFlex(ReferenceEquals(col, primary));
                    if (!col.IsVisible)
                    {
                        flexChanged |= col.SetPixelWidth(0);
                    }
                    else if (flexCols.Contains(col))
                    {
                        double w = flexFloorSum <= flexSpace && flexWeightTotal > 0
                            ? col.MinWidth + (flexSpace - flexFloorSum) * FlexWeight(col) / flexWeightTotal
                            : flexFloorSum > 0 ? col.MinWidth * (flexSpace / flexFloorSum) : 0;
                        flexChanged |= col.SetPixelWidth(Math.Max(0, w));
                    }
                    else if (fixedCols.Contains(col))
                    {
                        // NEVER touch a frozen column's width (manual
                        // drag-resizes are sacred); only initialize a column
                        // that was never calculated.
                        if (col.PixelWidth <= 0)
                            flexChanged |= col.SetPixelWidth(col.MinWidth);
                    }
                    else
                    {
                        flexChanged |= col.SetPixelWidth(0); // dropped this pass
                    }
                }
            }
            finally { _suppressLayoutNotification = false; }
            if (flexChanged) NotifyColumnWidthsChanged();
            return flexChanged;
        }

        // Weighted compression that can NEVER overflow: every visible column
        // gets its floor first, the surplus is shared by weight (Title, the
        // primary, carries the largest weight so it absorbs most of a shrink;
        // Artists shares the rest). The old Max(MinWidth, proportional) let
        // clamped floors sum past the viewport and pushed Year/⋮ off-edge.
        // If even the floors do not fit, the lowest-priority columns (Year,
        // then Genres, then Album) drop out of THIS pass (width 0; their
        // visibility/user state is untouched and they return when widened).
        var active = Columns.Where(c => c.IsVisible).ToList();
        foreach (string dropKey in new[] { "Year", "Genres", "Album" })
        {
            if (active.Sum(c => c.MinWidth) <= remaining) break;
            var drop = active.FirstOrDefault(c => c.Key == dropKey && !ReferenceEquals(c, primary));
            if (drop is not null) active.Remove(drop);
        }
        double floorSum = active.Sum(c => c.MinWidth);
        double weightTotal = active.Sum(c => c.Weight);
        if (weightTotal <= 0) return false;

        bool changed = false;
        _suppressLayoutNotification = true;
        try
        {
            foreach (var col in Columns)
            {
                changed |= col.SetPrimaryFlex(ReferenceEquals(col, primary));
                if (!col.IsVisible || !active.Contains(col))
                {
                    changed |= col.SetPixelWidth(0);
                    continue;
                }
                double width = floorSum <= remaining
                    ? col.MinWidth + (remaining - floorSum) * col.Weight / weightTotal
                    : floorSum > 0 ? col.MinWidth * (remaining / floorSum) : 0;
                changed |= col.SetPixelWidth(Math.Max(0, width));
            }
        }
        finally { _suppressLayoutNotification = false; }
        if (changed) NotifyColumnWidthsChanged();
        return changed;
    }

    private void Column_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TrackTableColumn.GridWidth) or nameof(TrackTableColumn.IsVisible) or nameof(TrackTableColumn.Weight))
        {
            if (!_suppressLayoutNotification) NotifyColumnWidthsChanged();
        }
    }

    private void NotifyColumnWidthsChanged()
    {
        // Invalidate BEFORE notifying: header and rows rebuild from the one
        // fresh snapshot inside this same synchronous call stack.
        _widthSnapshot = null;
        Changed?.Invoke(this, EventArgs.Empty);
        ColumnWidthsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Attached property handing a page's <see cref="TrackTableState"/> to its list and rows.</summary>
public static class TrackTable
{
    /// <summary>Outer adaptive frame visibility: false on detail pages so
    /// their tables stay borderless like the standard library pages.
    /// Inherited: rows under the same table see it and never draw a side
    /// hairline that the header above them hides.</summary>
    public static readonly DependencyProperty ShowFrameProperty =
        DependencyProperty.RegisterAttached("ShowFrame", typeof(bool), typeof(TrackTable),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits));

    public static void SetShowFrame(DependencyObject target, bool value)
        => target.SetValue(ShowFrameProperty, value);

    public static bool GetShowFrame(DependencyObject target)
        => (bool)target.GetValue(ShowFrameProperty);

    /// <summary>Deterministic top-right corner mask for the table frame and
    /// header scrim: false on the All Songs surface (table sits flush on the
    /// scrollbar edge), true everywhere else. Inherited so header and frame
    /// always agree.</summary>
    public static readonly DependencyProperty RoundTopRightCornerProperty =
        DependencyProperty.RegisterAttached("RoundTopRightCorner", typeof(bool), typeof(TrackTable),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits));

    public static void SetRoundTopRightCorner(DependencyObject target, bool value)
        => target.SetValue(RoundTopRightCornerProperty, value);

    public static bool GetRoundTopRightCorner(DependencyObject target)
        => (bool)target.GetValue(RoundTopRightCornerProperty);

    public static readonly DependencyProperty StateProperty =
        DependencyProperty.RegisterAttached("State", typeof(TrackTableState), typeof(TrackTable),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits, OnStateChanged));

    public static void SetState(DependencyObject target, TrackTableState? value) => target.SetValue(StateProperty, value);
    public static TrackTableState? GetState(DependencyObject target) => (TrackTableState?)target.GetValue(StateProperty);

    private static void OnStateChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is TrackTableView view && view.Header is { } header)
            header.Table = e.NewValue as TrackTableState;
    }
}
