using System;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace MusicPlayer.Views
{
    // Real virtualizing grid panel: only materializes containers for items whose
    // rows intersect the viewport (plus a small cache). Reuses containers on scroll.
    public class VirtualizingBalancedPanel : VirtualizingPanel, IScrollInfo
    {
        internal readonly record struct VisibleRange(int VisibleRows, int FirstIndex, int LastIndex, double Offset);

        public static readonly DependencyProperty MinItemWidthProperty =
            DependencyProperty.Register("MinItemWidth", typeof(double), typeof(VirtualizingBalancedPanel),
                new FrameworkPropertyMetadata(140d, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

        public static readonly DependencyProperty MaxItemWidthProperty =
            DependencyProperty.Register("MaxItemWidth", typeof(double), typeof(VirtualizingBalancedPanel),
                new FrameworkPropertyMetadata(180d, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

        public static readonly DependencyProperty GapProperty =
            DependencyProperty.Register("Gap", typeof(double), typeof(VirtualizingBalancedPanel),
                new FrameworkPropertyMetadata(8d, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

        // Inner padding owned by the panel itself: column math runs on
        // width - Left - Right and column 0 starts at x = Padding.Left, so
        // outer gutters survive ScrollContentPresenter clipping (an outer
        // ItemsControl Margin is not honored by the virtualizing presenter).
        public static readonly DependencyProperty PaddingProperty =
            DependencyProperty.Register("Padding", typeof(Thickness), typeof(VirtualizingBalancedPanel),
                new FrameworkPropertyMetadata(new Thickness(0), FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

        public static readonly DependencyProperty CacheRowsProperty =
            DependencyProperty.Register("CacheRows", typeof(int), typeof(VirtualizingBalancedPanel),
                new FrameworkPropertyMetadata(2, FrameworkPropertyMetadataOptions.AffectsMeasure),
                value => value is int rows && rows >= 0);

        public static readonly DependencyProperty SingleColumnModeProperty =
            DependencyProperty.Register("SingleColumnMode", typeof(bool), typeof(VirtualizingBalancedPanel),
                new FrameworkPropertyMetadata(false,
                    FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

        public static readonly DependencyProperty FixedItemHeightProperty =
            DependencyProperty.Register("FixedItemHeight", typeof(double), typeof(VirtualizingBalancedPanel),
                new FrameworkPropertyMetadata(0d,
                    FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

        // Extra scrollable space after the LAST item only (0 = none). The
        // single-column track table uses 12 so the last row clears the
        // MiniPlayer by 12px at full scroll. It is added to the extent and to
        // the last child's arrange slot - never to every row - so short lists
        // keep hugging and no divider or border is drawn in the gap.
        public static readonly DependencyProperty EndSlackProperty =
            DependencyProperty.Register("EndSlack", typeof(double), typeof(VirtualizingBalancedPanel),
                new FrameworkPropertyMetadata(0d,
                    FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

        // Width currently hidden by the expanding sidebar. NOT inherited and
        // written once per toggle (never per animation frame): propagating an
        // inherited DP to every card 60x/s forced full measure passes. The
        // COLUMN COUNT is solved from a stable reference width (live width +
        // reservation = collapsed-sidebar width) while the slot width still
        // follows the live width, so cards shrink proportionally instead of
        // the grid dropping a column and growing every card.
        public static readonly DependencyProperty ReservedWidthProperty =
            DependencyProperty.RegisterAttached("ReservedWidth", typeof(double), typeof(VirtualizingBalancedPanel),
                new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));

        public static double GetReservedWidth(DependencyObject element) => (double)element.GetValue(ReservedWidthProperty);
        public static void SetReservedWidth(DependencyObject element, double value) => element.SetValue(ReservedWidthProperty, value);

        // Column count pinned for the duration of the sidebar toggle (0 =
        // auto). The page width animates every frame; without the pin the
        // count could add/drop a column mid-animation. Released on completion.
        public static readonly DependencyProperty LockedColumnCountProperty =
            DependencyProperty.RegisterAttached("LockedColumnCount", typeof(int), typeof(VirtualizingBalancedPanel),
                new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsMeasure));

        public static int GetLockedColumnCount(DependencyObject element) => (int)element.GetValue(LockedColumnCountProperty);
        public static void SetLockedColumnCount(DependencyObject element, int value) => element.SetValue(LockedColumnCountProperty, value);

        internal int CurrentColumnCount => _cols;

        internal int ComputeTargetColumnCount(double targetWidth)
        {
            if (SingleColumnMode) return 1;
            double w = Math.Max(1, IsFinitePositive(targetWidth) ? targetWidth : IsFinitePositive(MinItemWidth) ? MinItemWidth : 140);
            w = Math.Max(1, w - Math.Max(0, Padding.Left) - Math.Max(0, Padding.Right));
            double reserved = Math.Max(0, GetReservedWidth(this));
            double referenceWidth = w + reserved;
            double gap = Math.Min(GetSafeGap(Gap), w);
            double minWidth = IsFinitePositive(MinItemWidth) ? MinItemWidth : 140;
            double min = Math.Clamp(minWidth, 1d, referenceWidth);
            double denominator = min + gap;
            double numerator = referenceWidth + gap;
            double ratio = double.IsFinite(denominator) && denominator > 0 ? numerator / denominator : 1;
            int cols = !double.IsFinite(ratio) || ratio >= int.MaxValue ? int.MaxValue : (int)Math.Floor(ratio);
            int locked = GetLockedColumnCount(this);
            if (locked > 0) cols = locked;
            return Math.Max(1, cols);
        }

        private bool _isTransitionFrozen;
        private double _targetWidthOverride = double.NaN;

        internal void SetTransitionFrozen(bool frozen, double targetWidthOverride = double.NaN, bool relayout = true)
        {
            bool widthOverrideChanged = !(_targetWidthOverride.Equals(targetWidthOverride)
                || (double.IsNaN(_targetWidthOverride) && double.IsNaN(targetWidthOverride)));
            _targetWidthOverride = targetWidthOverride;
            if (_isTransitionFrozen == frozen && !widthOverrideChanged) return;
            _isTransitionFrozen = frozen;
            if (!frozen && relayout)
            {
                _arrangeDirty = true;
                InvalidateMeasure();
                InvalidateArrange();
            }
        }



        private static readonly DependencyPropertyKey ItemWidthPropertyKey =
            DependencyProperty.RegisterReadOnly("ItemWidth", typeof(double), typeof(VirtualizingBalancedPanel),
                new FrameworkPropertyMetadata(150d));

        public static readonly DependencyProperty ItemWidthProperty = ItemWidthPropertyKey.DependencyProperty;

        public double MinItemWidth { get => (double)GetValue(MinItemWidthProperty); set => SetValue(MinItemWidthProperty, value); }
        public double MaxItemWidth { get => (double)GetValue(MaxItemWidthProperty); set => SetValue(MaxItemWidthProperty, value); }
        public double Gap { get => (double)GetValue(GapProperty); set => SetValue(GapProperty, value); }
        public Thickness Padding { get => (Thickness)GetValue(PaddingProperty); set => SetValue(PaddingProperty, value); }
        public int CacheRows { get => (int)GetValue(CacheRowsProperty); set => SetValue(CacheRowsProperty, value); }
        public bool SingleColumnMode { get => (bool)GetValue(SingleColumnModeProperty); set => SetValue(SingleColumnModeProperty, value); }
        public double FixedItemHeight { get => (double)GetValue(FixedItemHeightProperty); set => SetValue(FixedItemHeightProperty, value); }
        public double EndSlack { get => (double)GetValue(EndSlackProperty); set => SetValue(EndSlackProperty, value); }
        public double ItemWidth => (double)GetValue(ItemWidthProperty);

        private double _slot;
        private double _startX;
        private double _gapH;
        private int _cols;
        private double _rowHeight = 0;
        private const double RowHeightEstimate = 200;
        private readonly TranslateTransform _scrollTranslation = new();
        // Content top (in extent coordinates) of the first realized row at the
        // last arrange. Subtracting this anchor from every child's extent-top
        // keeps arranged rows near zero, so the sub-pixel scroll delta can be
        // applied purely through _scrollTranslation (a GPU render transform)
        // without re-running measure/arrange on every scroll tick.
        private double _arrangedAnchorTop;
        private int _realizedFirstIndex = int.MaxValue;
        private int _realizedLastIndex = -1;
        private int _realizedCount;

        // Arrange-payload snapshot from the last child arrange. When nothing
        // that affects child rects changed, ArrangeOverride skips re-arranging
        // every realized child (scrolling inside the window only moves the
        // render transform). Anchor + scroll translation are still refreshed.
        private int _lastArrangedFirstIndex = int.MinValue;
        private int _lastArrangedLastIndex = int.MinValue;
        private int _lastArrangedChildCount = -1;
        private int _lastArrangedColumns = -1;
        private double _lastArrangedRowHeight = double.NaN;
        private double _lastArrangedSlot = double.NaN;
        private double _lastArrangedGap = double.NaN;
        private Thickness _lastArrangedPadding = new Thickness(double.NaN);
        private Size _lastArrangedFinalSize = new Size(double.NaN, double.NaN);
        // Set whenever realized children are added/removed/recycled or the
        // panel re-enters visibility. The index/count payload above cannot
        // distinguish NEW container instances at the same indices (second
        // detail visit after ItemsSource reset/recycling while collapsed):
        // those instances were never arranged (or had their slot cleared on
        // removal), so skipping Arrange left blank rows. In-window scrolling
        // never sets this, preserving the translate-only fast path.
        private bool _arrangeDirty = true;
        private UIElement? _lastArrangedFirstChild;
        // Last widths seen by measure/arrange. A >0.5px change (maximize,
        // restore, resize, minimize->restore) must force every realized
        // child to re-measure/re-arrange at the new width; otherwise rows
        // keep the old slot width (and stale Star/pixel columns) until a
        // scroll nudges a new layout pass at the settled width.
        private double _lastMeasuredWidth = double.NaN;
        private double _lastArrangedWidth = double.NaN;

        // Solve() only depends on the available width and the three sizing DPs.
        // It used to run twice per measure and once per arrange even when nothing
        // changed, and then InvalidateScrollInfo() fired unconditionally.
        private double _solvedWidth = double.NaN;
        private double _solvedReserved = double.NaN;
        private int _solvedLocked = -1;
        private double _solvedMin = double.NaN;
        private double _solvedMax = double.NaN;
        private double _solvedGap = double.NaN;
        private bool _solvedSingleColumn;
        private double _lastInfoOffset = double.NaN;
        // Last offset published to the ScrollViewer via InvalidateScrollInfo.
        // On the translate-only fast path that call is skipped while the
        // accumulated delta is < 1px (sub-pixel: the scrollbar thumb cannot
        // show it), so slow tails of a wheel burst stop forcing a ScrollViewer
        // arrange per tick. The render translation itself is never deferred.
        private double _lastScrollNotifyOffset = double.NaN;

        private Size _extent = new Size(0, 0);
        private Size _viewport = new Size(0, 0);
        private Point _offset = new Point(0, 0);
        private ScrollViewer? _scrollOwner;
        private ScrollViewer? _fallbackScrollViewer;
        private bool _generatorMissingLogged;
        private bool _measureDeferred;

        public VirtualizingBalancedPanel()
        {
            RenderTransform = _scrollTranslation;
            RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
            SnapsToDevicePixels = true;
            UseLayoutRounding = true;
            Loaded += (_, _) => InvalidateMeasure();
            IsVisibleChanged += (_, e) =>
            {
                if (e.NewValue is true) _arrangeDirty = true; // re-entry after Collapsed: force child arrange once
            };
        }

        public bool CanHorizontallyScroll { get; set; } = false;
        public bool CanVerticallyScroll { get; set; } = true;
        public double ExtentWidth => _extent.Width;
        public double ExtentHeight => _extent.Height;
        public double ViewportWidth => _viewport.Width;
        public double ViewportHeight => _viewport.Height;
        public double HorizontalOffset => _offset.X;
        public double VerticalOffset => _scrollOwner == null && _fallbackScrollViewer != null
            ? _fallbackScrollViewer.VerticalOffset
            : _offset.Y;

        public ScrollViewer? ScrollOwner
        {
            get => _scrollOwner;
            set
            {
                if (ReferenceEquals(_scrollOwner, value)) return;
                _scrollOwner = value;
                EnsureFallbackScrollViewer();
                // Extent may already be known from an earlier fallback measure;
                // publish it immediately so the vertical scrollbar appears.
                _scrollOwner?.InvalidateScrollInfo();
                // Re-run layout so the viewport is taken from the real content
                // viewport instead of the fallback ScrollViewer height.
                InvalidateMeasure();
            }
        }

        private ItemsControl? Owner => ItemsControl.GetItemsOwner(this);

        private static bool IsFinitePositive(double value) => double.IsFinite(value) && value > 0;

        private static bool ValuesClose(double a, double b) =>
            Math.Abs(a - b) < 0.001 || (double.IsNaN(a) && double.IsNaN(b));

        private static bool SizesClose(Size a, Size b) =>
            ValuesClose(a.Width, b.Width) && ValuesClose(a.Height, b.Height);

        private static double GetSafeGap(double gap) =>
            double.IsFinite(gap) && gap > 0 ? gap : 0;

        private double ResolveWidth(double width)
        {
            if (IsFinitePositive(width)) return width;
            if (_scrollOwner != null && IsFinitePositive(_scrollOwner.ViewportWidth)) return _scrollOwner.ViewportWidth;
            return IsFinitePositive(MinItemWidth) ? Math.Max(1, MinItemWidth) : 140;
        }

        internal static double ResolveViewportHeight(double availableHeight, double scrollViewerHeight, double verticalPadding)
        {
            if (IsFinitePositive(availableHeight)) return availableHeight;

            double actualViewportHeight = scrollViewerHeight - Math.Max(0, verticalPadding);
            if (IsFinitePositive(actualViewportHeight)) return actualViewportHeight;

            return RowHeightEstimate;
        }

        internal static double ResolveGenerationOffset(bool usesScrollInfo, double panelOffset, double scrollViewerOffset) =>
            usesScrollInfo ? panelOffset : scrollViewerOffset;

        internal static bool IsRealizedRangeCovered(
            VisibleRange range,
            int firstRealizedIndex,
            int lastRealizedIndex,
            int realizedCount)
        {
            if (range.LastIndex < range.FirstIndex)
                return true;

            return realizedCount > 0
                && firstRealizedIndex >= 0
                && lastRealizedIndex >= firstRealizedIndex
                && realizedCount == lastRealizedIndex - firstRealizedIndex + 1
                && firstRealizedIndex <= range.FirstIndex
                && lastRealizedIndex >= range.LastIndex;
        }

        internal static double GetScrollTranslation(double arrangedAnchorTop, double currentOffset) =>
            arrangedAnchorTop - currentOffset;

        private static double GetExtentHeight(int itemCount, int cols, double rowHeight, double gap)
        {
            if (itemCount <= 0 || cols <= 0) return 0;

            rowHeight = IsFinitePositive(rowHeight) ? rowHeight : RowHeightEstimate;
            gap = GetSafeGap(gap);
            int totalRows = (itemCount - 1) / cols + 1;
            double stride = rowHeight + gap;
            if (!double.IsFinite(stride)) stride = double.MaxValue;

            double extentHeight = (totalRows - 1d) * stride + rowHeight;
            return double.IsFinite(extentHeight) ? extentHeight : double.MaxValue;
        }

        private static double ClampOffset(double offset, double extentHeight, double viewportHeight)
        {
            if (!double.IsFinite(offset)) offset = 0;
            if (!double.IsFinite(extentHeight) || extentHeight < 0) extentHeight = 0;
            if (!IsFinitePositive(viewportHeight)) viewportHeight = 0;
            return Math.Clamp(offset, 0, Math.Max(0, extentHeight - viewportHeight));
        }

        internal static VisibleRange CalculateVisibleRange(
            int itemCount,
            int cols,
            double offset,
            double viewportHeight,
            double rowHeight,
            double gap,
            int cacheRows = 2)
        {
            if (itemCount <= 0 || cols <= 0)
                return new VisibleRange(0, 0, -1, 0);

            rowHeight = IsFinitePositive(rowHeight) ? rowHeight : RowHeightEstimate;
            gap = GetSafeGap(gap);
            viewportHeight = IsFinitePositive(viewportHeight) ? viewportHeight : RowHeightEstimate;
            double stride = rowHeight + gap;
            if (!double.IsFinite(stride)) stride = double.MaxValue;

            int totalRows = (itemCount - 1) / cols + 1;
            double extentHeight = GetExtentHeight(itemCount, cols, rowHeight, gap);
            offset = ClampOffset(offset, extentHeight, viewportHeight);

            double topRowValue = Math.Floor(offset / stride);
            int topRow = !double.IsFinite(topRowValue)
                ? totalRows - 1
                : (int)Math.Min(totalRows - 1d, Math.Max(0, topRowValue));

            double visibleRowsValue = Math.Ceiling(viewportHeight / stride);
            int visibleRows = !double.IsFinite(visibleRowsValue) || visibleRowsValue >= totalRows
                ? totalRows
                : Math.Max(1, (int)visibleRowsValue);

            if (cacheRows < 0) cacheRows = 0;
            int firstRow = Math.Max(0, topRow - cacheRows);
            long lastVisibleRow = Math.Min(totalRows - 1L, (long)topRow + visibleRows - 1);
            int lastRow = (int)Math.Min(totalRows - 1L, lastVisibleRow + cacheRows);
            int firstIndex = (int)Math.Min(itemCount - 1L, (long)firstRow * cols);
            int lastIndex = (int)Math.Min(itemCount - 1L, ((long)lastRow + 1) * cols - 1);

            return new VisibleRange(visibleRows, firstIndex, lastIndex, offset);
        }

        private double EffectiveRowHeight() =>
            SingleColumnMode && IsFinitePositive(FixedItemHeight)
                ? FixedItemHeight
                : IsFinitePositive(_rowHeight) ? _rowHeight : RowHeightEstimate;

        /// <summary>Content-space Y of an item's row top at the CURRENT solve
        /// (column count / row height). Used to re-anchor the scroll offset
        /// after a column-count change so the same item stays at the top of
        /// the viewport instead of the offset clamping to a new bottom.</summary>
        internal double GetContentTopForIndex(int index)
        {
            if (index < 0) return 0;
            int cols = Math.Max(1, _cols);
            int row = index / cols;
            return Math.Max(0, Padding.Top) + row * (EffectiveRowHeight() + GetSafeGap(Gap));
        }

        // Pending scroll anchor for the NEXT measure: applied inside
        // MeasureOverride after Solve(), so the realized range is computed
        // directly at the anchored offset under the NEW column count.
        // Applying it only after layout (ScrollToVerticalOffset) made the
        // first pass recycle/unload shifting cards, then re-realize them -
        // the vanish/reappear flicker on column-count changes.
        private int _pendingAnchorIndex = -1;
        private double _pendingAnchorLocalY;

        internal void SetPendingAnchorOffset(int anchorIndex, double anchorLocalY)
        {
            _pendingAnchorIndex = anchorIndex;
            _pendingAnchorLocalY = anchorLocalY;
            InvalidateMeasure();
            InvalidateArrange();
        }

        // When this panel is the ScrollViewer's IScrollInfo provider, the true
        // extent is published through ExtentHeight and the ScrollViewer already
        // knows it. The DesiredSize must stay inside the viewport in that case:
        // ItemsPresenter returns the child's DesiredSize verbatim, so returning
        // the full extent height here makes ScrollContentPresenter arrange us at
        // extent height, which would overwrite _viewport.Height with the extent,
        // collapse ScrollableHeight to zero and kill both the scrollbar and the
        // mouse wheel. In physical-scrolling mode (_scrollOwner == null, e.g. the
        // Tracks grid ScrollViewer) the ScrollViewer derives the extent from our
        // DesiredSize, so the full extent height must be returned there.
        private double DesiredLayoutHeight(double extentHeight, double viewportHeight)
        {
            if (_scrollOwner == null) return extentHeight;
            if (!IsFinitePositive(viewportHeight)) return extentHeight;
            return Math.Min(extentHeight, viewportHeight);
        }

        private void Solve(double width)
        {
            if (double.IsFinite(_targetWidthOverride) && _targetWidthOverride > 0)
                width = _targetWidthOverride;
            var w = Math.Max(1, IsFinitePositive(width) ? width : IsFinitePositive(MinItemWidth) ? MinItemWidth : 140);
            w = Math.Max(1, w - Math.Max(0, Padding.Left) - Math.Max(0, Padding.Right));

            if (SingleColumnMode)
            {
                if (_solvedSingleColumn && Math.Abs(w - _solvedWidth) < 0.01)
                    return;
                _solvedSingleColumn = true;
                _solvedWidth = w;
                _cols = 1;
                _slot = w; // one full-width row per item
                _startX = Padding.Left;
                _gapH = 0;
                if (Math.Abs(ItemWidth - _slot) > 0.01)
                    SetValue(ItemWidthPropertyKey, _slot);
                return;
            }

            double configuredMin = IsFinitePositive(MinItemWidth) ? MinItemWidth : 140;
            double configuredMax = IsFinitePositive(MaxItemWidth) ? MaxItemWidth : configuredMin;
            double configuredGap = GetSafeGap(Gap);
            double reserved = Math.Max(0, GetReservedWidth(this));
            int locked = GetLockedColumnCount(this);
            if (!_solvedSingleColumn &&
                Math.Abs(w - _solvedWidth) < 0.01 &&
                Math.Abs(reserved - _solvedReserved) < 0.01 &&
                locked == _solvedLocked &&
                Math.Abs(configuredMin - _solvedMin) < 0.01 &&
                Math.Abs(configuredMax - _solvedMax) < 0.01 &&
                Math.Abs(configuredGap - _solvedGap) < 0.01)
            {
                return;
            }
            _solvedSingleColumn = false;
            _solvedWidth = w;
            _solvedReserved = reserved;
            _solvedLocked = locked;
            _solvedMin = configuredMin;
            _solvedMax = configuredMax;
            _solvedGap = configuredGap;
            // Column count from the STABLE reference width; slot from the
            // live width so cards shrink proportionally during the toggle.
            double referenceWidth = w + reserved;
            var gap = Math.Min(GetSafeGap(Gap), w);
            var minWidth = IsFinitePositive(MinItemWidth) ? MinItemWidth : 140;
            var maxWidth = IsFinitePositive(MaxItemWidth) ? MaxItemWidth : minWidth;
            var min = Math.Clamp(minWidth, 1d, referenceWidth);
            var max = Math.Max(min, maxWidth);
            var denominator = min + gap;
            var numerator = referenceWidth + gap;
            var ratio = double.IsFinite(denominator) && denominator > 0
                ? numerator / denominator
                : 1;
            var cols = !double.IsFinite(ratio) || ratio >= int.MaxValue
                ? int.MaxValue
                : (int)Math.Floor(ratio);
            if (locked > 0) cols = locked;
            if (cols < 1) cols = 1;
            var slot = Math.Min(max, Math.Floor((w - gap * (cols - 1)) / cols));
            slot = Math.Max(1, slot);
            _slot = Math.Max(1, slot);
            // Fixed uniform gap at every column count and window size. The
            // leftover width (slot floor remainder, or the MaxItemWidth cap)
            // is NOT distributed into the gaps: doing so made the inter-card
            // spacing sawtooth with window width — inflated just below a
            // column-count threshold, crushed to the configured Gap just
            // above it. Leftover now stays as trailing space after the last
            // column (inside the right padding area).
            _gapH = gap;
            _startX = cols == 1
                ? Padding.Left + Math.Max(0, (w - _slot) / 2)
                : Padding.Left;
            _cols = Math.Max(1, cols);
            if (Math.Abs(ItemWidth - _slot) > 0.01)
                SetValue(ItemWidthPropertyKey, _slot);
        }

        public void SetVerticalOffset(double offset)
        {
            offset = ClampOffset(offset, ExtentHeight, ViewportHeight);
            if (_scrollOwner == null && _fallbackScrollViewer != null)
            {
                _fallbackScrollViewer.ScrollToVerticalOffset(offset);
                return;
            }

            // Sub-pixel guard: tiny deltas are invisible; pushing them through
            // would re-enter layout for motion nobody can perceive.
            if (Math.Abs(offset - _offset.Y) > 0.15)
            {
                _offset.Y = offset;
                bool needsMeasure = true;
                var owner = Owner;
                if (_scrollOwner != null
                    && owner != null
                    && _cols > 0
                    && IsFinitePositive(_viewport.Height))
                {
                    // Coverage is checked against the visible range expanded
                    // by CacheRows-1 rows (not the strictly visible range):
                    // re-realization then fires after 2 rows of travel instead
                    // of 3, so each measure burst recycles 2 rows of containers
                    // instead of 3 (12 cards instead of 18 at 6 columns). Total
                    // recycling work per pixel travelled is unchanged; the
                    // burst that lands in a single layout pass is one third
                    // smaller, which removes the periodic hitch at high
                    // column counts / high scroll velocity.
                    VisibleRange targetRange = CalculateVisibleRange(
                        owner.Items.Count, _cols, offset, _viewport.Height, EffectiveRowHeight(), Gap, Math.Max(0, CacheRows - 1));
                    needsMeasure = _realizedCount == 0
                        || !IsRealizedRangeCovered(
                            targetRange,
                            _realizedFirstIndex,
                            _realizedLastIndex,
                            _realizedCount);
                }

                // Between realized-range changes this is a pure GPU translate:
                // arranged rows stay fixed relative to the anchor and only the
                // render transform moves, so no measure/arrange is triggered.
                _scrollTranslation.Y = GetScrollTranslation(_arrangedAnchorTop, offset);
                if (needsMeasure)
                {
                    // Realized window changed: re-realize around the new offset
                    // and re-anchor the arrangement this one time. The measure
                    // pass that follows publishes the offset (scrollInfoChanged).
                    _lastScrollNotifyOffset = offset;
                    InvalidateMeasure();
                    InvalidateArrange();
                }
                else if (double.IsNaN(_lastScrollNotifyOffset)
                    || Math.Abs(offset - _lastScrollNotifyOffset) >= 1.0)
                {
                    // Fast path: publish only once at least 1px has accumulated
                    // since the last publish. Sub-1px ticks still move the
                    // render translation above every frame; they just skip the
                    // ScrollViewer arrange + LayoutUpdated dispatch that
                    // InvalidateScrollInfo forces.
                    _lastScrollNotifyOffset = offset;
                    _scrollOwner?.InvalidateScrollInfo();
                }
            }
        }

        public void SetHorizontalOffset(double offset)
        {
            // no horizontal scrolling
        }

        public void LineUp() => SetVerticalOffset(VerticalOffset - 16);
        public void LineDown() => SetVerticalOffset(VerticalOffset + 16);
        public void LineLeft() { }
        public void LineRight() { }
        public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
        public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
        public void PageLeft() { }
        public void PageRight() { }
        public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - 48);
        public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + 48);
        public void MouseWheelLeft() { }
        public void MouseWheelRight() { }

        public Rect MakeVisible(Visual visual, Rect rectangle)
        {
            if (Owner == null) return Rect.Empty;
            var container = visual as FrameworkElement;
            int index = (Owner != null ? Owner.ItemContainerGenerator.IndexFromContainer(container) : -1);
            if (index < 0) return Rect.Empty;
            int cols = _cols > 0 ? _cols : 1;
            int row = index / cols;
            double rowHeight = EffectiveRowHeight();
            double stride = rowHeight + GetSafeGap(Gap);
            double itemTop = Padding.Top + row * stride;
            double itemBottom = itemTop + rowHeight;
            if (itemTop < VerticalOffset)
                SetVerticalOffset(itemTop);
            else if (itemBottom > VerticalOffset + ViewportHeight)
                SetVerticalOffset(itemBottom - ViewportHeight);
            return new Rect(Padding.Left, itemTop - VerticalOffset, Math.Max(0, ViewportWidth - Padding.Left - Padding.Right), itemBottom - itemTop);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var owner = Owner;
            if (owner == null)
                return base.MeasureOverride(availableSize);
            if (_isTransitionFrozen)
                return new Size(Math.Max(0, double.IsFinite(availableSize.Width) ? availableSize.Width : _extent.Width), DesiredLayoutHeight(Math.Max(0, _extent.Height), _viewport.Height));

            EnsureFallbackScrollViewer();
            double width = double.IsFinite(_targetWidthOverride) && _targetWidthOverride > 0
                ? _targetWidthOverride
                : ResolveWidth(availableSize.Width);
            bool widthChanged = false;
            if (IsFinitePositive(width))
            {
                if (double.IsFinite(_lastMeasuredWidth) && Math.Abs(width - _lastMeasuredWidth) > 0.5)
                {
                    widthChanged = true;
                    _arrangeDirty = true;
                    if (GetLockedColumnCount(this) <= 0)
                    {
                        // Only outside the sidebar toggle: while locked, the
                        // explicit per-container Measure below already applies
                        // the new horizontal slot, and scroll info (columns,
                        // row height) is unchanged - so skip the full child
                        // invalidation walk and the scroll-info churn.
                        InvalidateRealizedChildren();
                        _viewport = new Size(width, _viewport.Height);
                        _scrollOwner?.InvalidateScrollInfo();
                    }
                }
                _lastMeasuredWidth = width;
            }
            double viewportHeight = ResolveViewportHeight(
                availableSize.Height,
                (_scrollOwner ?? _fallbackScrollViewer)?.ActualHeight ?? 0,
                (_scrollOwner ?? _fallbackScrollViewer) is ScrollViewer scrollViewer
                    ? scrollViewer.Padding.Top + scrollViewer.Padding.Bottom
                    : 0);
            Solve(width);
            double slot = _slot;
            double rowHeight = EffectiveRowHeight();
            int cols = _cols;
            int itemCount = owner.Items.Count;

            double generationOffset = ResolveGenerationOffset(
                _scrollOwner != null,
                _offset.Y,
                _fallbackScrollViewer?.VerticalOffset ?? 0);
            if (_pendingAnchorIndex >= 0)
            {
                // Apply the caller's anchor under the JUST-SOLVED column
                // count, clamped to the new extent, and consume it: the
                // visible range below is realized directly at this offset in
                // this single pass - no recycle-then-re-realize cycle.
                double extentHeight = GetExtentHeight(itemCount, cols, rowHeight, Gap)
                    + Math.Max(0, Padding.Top) + Math.Max(0, Padding.Bottom)
                    + (itemCount > 0 ? Math.Max(0, EndSlack) : 0);
                generationOffset = ClampOffset(
                    GetContentTopForIndex(_pendingAnchorIndex) - _pendingAnchorLocalY,
                    extentHeight, viewportHeight);
                _pendingAnchorIndex = -1;
            }
            VisibleRange visibleRange = CalculateVisibleRange(
                itemCount, cols, generationOffset, viewportHeight, rowHeight, Gap, CacheRows);
            if (_scrollOwner != null)
                _offset.Y = visibleRange.Offset;
            int firstIndex = visibleRange.FirstIndex;
            int lastIndex = visibleRange.LastIndex;

            IItemContainerGenerator? generator = ItemContainerGenerator;
            if (generator == null)
            {
                // The panel can be measured once while its ItemsPresenter is being
                // re-attached (for example when the songs grid is switched back on
                // after being collapsed). There is no generator to drive yet, so
                // defer one layout pass instead of dereferencing null.
                if (!_generatorMissingLogged && Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST") == "1")
                {
                    _generatorMissingLogged = true;
                    MusicPlayer.Utilities.LogHelper.LogInfo("VirtualizingBalancedPanel: generator not attached yet; deferring measure");
                }
                if (!_measureDeferred)
                {
                    _measureDeferred = true;
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,
                        new Action(() =>
                        {
                            _measureDeferred = false;
                            InvalidateMeasure();
                        }));
                }
                return new Size(width, DesiredLayoutHeight(Math.Max(0, _extent.Height), viewportHeight));
            }

            // Generate containers for visible range
            double measuredRowHeight = 0;
            if (itemCount > 0 && lastIndex >= firstIndex)
            {
                GeneratorPosition startPos = generator.GeneratorPositionFromIndex(firstIndex);
                // WPF GeneratorPosition semantics (mirrors VirtualizingStackPanel.IndexToGeneratorPositionForStart):
                // Offset == 0 means item firstIndex is already realized at realized-ordinal startPos.Index.
                // Offset != 0 means firstIndex is not realized; Index is the realized item (or fictitious
                // start = -1) preceding it, so its child ordinal is Index + 1 (0 when Index == -1).
                int childIndex = startPos.Offset == 0 ? startPos.Index : startPos.Index + 1;
                using (generator.StartAt(startPos, GeneratorDirection.Forward, true))
                {
                    for (int i = firstIndex; i <= lastIndex; i++)
                    {
                        bool newlyRealized;
                        var container = generator.GenerateNext(out newlyRealized) as UIElement;
                        if (container == null) continue;
                        // Steady state: already-realized containers sit exactly
                        // at childIndex, so the O(n) Contains scan is skipped;
                        // any mismatch falls back to the original check.
                        bool alreadyPlaced = !newlyRealized
                            && childIndex < InternalChildren.Count
                            && ReferenceEquals(InternalChildren[childIndex], container);
                        if (!alreadyPlaced && (newlyRealized || !InternalChildren.Contains(container)))
                        {
                            if (childIndex >= InternalChildren.Count)
                                AddInternalChild(container);
                            else
                                InsertInternalChild(childIndex, container);
                            generator.PrepareItemContainer(container);
                            _arrangeDirty = true; // new/recycled instance: never arranged yet
                        }
                        // Containers always draw directly (CacheMode stays
                        // null): a per-container BitmapCache surface bypasses
                        // the 1:1 artwork clips (Rectangle/Path/Ellipse) while
                        // scrolling, letting uncropped landscape art show
                        // through until the cache happens to be cleared.
                        if (container.CacheMode != null)
                            container.CacheMode = null;
                        container.Measure(new Size(slot, double.PositiveInfinity));
                        var h = container.DesiredSize.Height;
                        if (IsFinitePositive(h) && h > measuredRowHeight) measuredRowHeight = h;
                        childIndex++;
                    }
                }
                // Row height = slot-driven artwork height + caption lines, so
                // it must shrink promptly when the window narrows — but it
                // must stay STABLE during steady scrolling at constant width.
                // (The previous pass-local reset made stride/extent oscillate
                // whenever the realized window's tallest card changed, and
                // the re-invalidate below then queued a second full measure
                // pass on those bursts — scroll stutter.) Hybrid:
                //  • width changed (resize/sidebar): reset to this pass's
                //    measured height at the new slot width, and re-queue one
                //    pass so realization uses the new stride (next pass has
                //    unchanged width, so this terminates immediately);
                //  • width constant (scrolling): monotonic max as before —
                //    grows once when a taller card is first realized, then
                //    stable; ranges/arrange/fast-path all see one stride.
                if (IsFinitePositive(measuredRowHeight))
                {
                    if (widthChanged)
                    {
                        _rowHeight = measuredRowHeight;
                        if (Math.Abs(measuredRowHeight - rowHeight) > 0.5)
                            InvalidateMeasure();
                    }
                    else if (measuredRowHeight > _rowHeight)
                    {
                        _rowHeight = measuredRowHeight;
                    }
                }
            }

            // Cleanup / recycle containers outside range
            _realizedFirstIndex = int.MaxValue;
            _realizedLastIndex = -1;
            _realizedCount = 0;
            var recyclingGenerator = generator as IRecyclingItemContainerGenerator;
            bool useRecycling = recyclingGenerator != null &&
                (Owner == null || VirtualizingPanel.GetVirtualizationMode(Owner) == VirtualizationMode.Recycling);
            for (int i = InternalChildren.Count - 1; i >= 0; i--)
            {
                var container = InternalChildren[i];
                int index = (Owner != null ? Owner.ItemContainerGenerator.IndexFromContainer(container) : -1);
                if (index < firstIndex || index > lastIndex)
                {
                    // A recycled container must never carry a previous seat's
                    // FLIP transform into its new one (cards bunching at the
                    // top/bottom edges): neutralise it the moment it leaves
                    // the realized range, before it is recycled for reuse.
                    if (container is UIElement recycledUi)
                    {
                        recycledUi.RenderTransform = null;
                        recycledUi.CacheMode = null;
                    }
                    try
                    {
                        if (index >= 0)
                        {
                            var pos = generator.GeneratorPositionFromIndex(index);
                            if (useRecycling)
                                recyclingGenerator!.Recycle(pos, 1);
                            else
                                generator.Remove(pos, 1);
                        }
                        RemoveInternalChildRange(i, 1);
                        _arrangeDirty = true; // removal clears the child's slot; siblings must re-arrange
                    }
                    catch (Exception ex)
                    {
                        MusicPlayer.Utilities.LogHelper.LogError("VirtualizingBalancedPanel.Recycle", ex);
                    }
                }
                else if (index >= 0)
                {
                    _realizedFirstIndex = Math.Min(_realizedFirstIndex, index);
                    _realizedLastIndex = Math.Max(_realizedLastIndex, index);
                    _realizedCount++;
                }
            }

            // Recompute extent with updated row height. Solve() is width/keyed, so
            // row height changes never alter the column layout and must not rerun it.
            rowHeight = EffectiveRowHeight();
            double endSlack = itemCount > 0 ? Math.Max(0, EndSlack) : 0;
            var newExtent = new Size(width, GetExtentHeight(itemCount, cols, rowHeight, Gap) + Math.Max(0, Padding.Top) + Math.Max(0, Padding.Bottom) + endSlack);
            var newViewport = new Size(width, viewportHeight);
            if (_scrollOwner != null)
            {
                double clampedOffset = ClampOffset(_offset.Y, newExtent.Height, newViewport.Height);
                if (Math.Abs(clampedOffset - _offset.Y) > 0.001)
                {
                    _offset.Y = clampedOffset;
                    InvalidateMeasure();
                }
            }

            bool scrollInfoChanged = !SizesClose(_extent, newExtent)
                || !SizesClose(_viewport, newViewport)
                || !ValuesClose(_offset.Y, _lastInfoOffset);
            _extent = newExtent;
            _viewport = newViewport;
            if (scrollInfoChanged)
            {
                _lastInfoOffset = _offset.Y;
                _lastScrollNotifyOffset = _offset.Y;
                _scrollOwner?.InvalidateScrollInfo();
            }

            if (Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST") == "1" && itemCount > 0 && InternalChildren.Count < (lastIndex - firstIndex + 1))
                MusicPlayer.Utilities.LogHelper.LogInfo($"[VBP-MISMATCH] first={firstIndex} last={lastIndex} expected={lastIndex - firstIndex + 1} actualChildren={InternalChildren.Count} realized={_realizedCount} offset={_offset.Y:0.0}");

            return new Size(width, DesiredLayoutHeight(_extent.Height, viewportHeight));
        }

        private void EnsureFallbackScrollViewer()
        {
            ScrollViewer? fallback = _scrollOwner == null ? FindScrollOwner() : null;
            if (ReferenceEquals(fallback, _fallbackScrollViewer)) return;

            if (_fallbackScrollViewer != null)
                _fallbackScrollViewer.ScrollChanged -= OnFallbackScrollChanged;

            _fallbackScrollViewer = fallback;
            if (_fallbackScrollViewer != null)
                _fallbackScrollViewer.ScrollChanged += OnFallbackScrollChanged;
        }

        private void OnFallbackScrollChanged(object sender, ScrollChangedEventArgs args)
        {
            if (_scrollOwner == null && Math.Abs(args.VerticalChange) > 0.001)
                InvalidateMeasure();
        }

        private ScrollViewer? FindScrollOwner()
        {
            DependencyObject current = this;
            while (current != null)
            {
                if (current is ScrollViewer sv) return sv;
                current = VisualTreeHelper.GetParent(current);
            }
            return null;
        }

        private void InvalidateRealizedChildren()
        {
            foreach (UIElement child in InternalChildren)
            {
                child.InvalidateMeasure();
                child.InvalidateArrange();
            }
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            if (_isTransitionFrozen)
                return finalSize;
            EnsureFallbackScrollViewer();
            if (IsFinitePositive(finalSize.Width))
            {
                if (double.IsFinite(_lastArrangedWidth) && Math.Abs(finalSize.Width - _lastArrangedWidth) > 0.5)
                {
                    _arrangeDirty = true;
                    if (GetLockedColumnCount(this) <= 0)
                    {
                        // Same as MeasureOverride: the locked toggle only needs
                        // the horizontal slot re-arranged.
                        InvalidateRealizedChildren();
                        _viewport = new Size(finalSize.Width, _viewport.Height);
                        _scrollOwner?.InvalidateScrollInfo();
                    }
                }
                _lastArrangedWidth = finalSize.Width;
            }
            Solve(finalSize.Width);
            var owner = Owner;
            if (owner == null) return finalSize;

            double slot = _slot;
            double rowHeight = EffectiveRowHeight();
            int cols = _cols > 0 ? _cols : 1;
            double stride = rowHeight + GetSafeGap(Gap);

            // Anchor arrangement to the first realized row. Children are placed
            // in anchored (near-zero) coordinates; the sub-pixel scroll offset
            // is then supplied entirely by the GPU render transform, so scrolling
            // inside the realized window never invalidates measure/arrange.
            double anchorTop = 0;
            if (_scrollOwner != null && _realizedFirstIndex != int.MaxValue)
                anchorTop = (_realizedFirstIndex / cols) * stride;

            // Skip re-arranging every realized child when nothing that
            // affects child rects changed since the last child arrange.
            int childCount = InternalChildren.Count;
            UIElement? firstChild = childCount > 0 ? InternalChildren[0] : null;
            bool payloadUnchanged =
                !_arrangeDirty &&
                ReferenceEquals(firstChild, _lastArrangedFirstChild) &&
                _realizedFirstIndex == _lastArrangedFirstIndex &&
                _realizedLastIndex == _lastArrangedLastIndex &&
                childCount == _lastArrangedChildCount &&
                cols == _lastArrangedColumns &&
                ValuesClose(rowHeight, _lastArrangedRowHeight) &&
                ValuesClose(slot, _lastArrangedSlot) &&
                ValuesClose(_gapH, _lastArrangedGap) &&
                ValuesClose(Padding.Left, _lastArrangedPadding.Left) &&
                ValuesClose(Padding.Top, _lastArrangedPadding.Top) &&
                ValuesClose(Padding.Right, _lastArrangedPadding.Right) &&
                ValuesClose(Padding.Bottom, _lastArrangedPadding.Bottom) &&
                SizesClose(finalSize, _lastArrangedFinalSize);

            // Column-definition changes (header drag-resize, window resize
            // sync) invalidate the rows' internal grids without changing any
            // payload above. Skipping child.Arrange() then leaves TrackRowGrid
            // stale until scroll recycling re-arranges it — header (not under
            // this panel) updated live, rows did not. Never skip when a
            // realized child is measure/arrange-invalid. Steady in-window
            // scrolling keeps children valid, preserving the fast path.
            if (payloadUnchanged)
            {
                foreach (UIElement child in InternalChildren)
                {
                    if (!child.IsMeasureValid || !child.IsArrangeValid)
                    {
                        payloadUnchanged = false;
                        break;
                    }
                }
            }

            if (!payloadUnchanged)
            {
                double arrangeWidth = double.IsFinite(_targetWidthOverride) && _targetWidthOverride > 0
                    ? _targetWidthOverride
                    : finalSize.Width;
                foreach (UIElement child in InternalChildren)
                {
                    int index = (Owner != null ? Owner.ItemContainerGenerator.IndexFromContainer(child) : -1);
                    if (index < 0) continue;
                    int row = index / cols;
                    int col = index % cols;
                    double x = _startX + col * (_slot + _gapH);
                    if (col == cols - 1)
                    {
                        double maxX = arrangeWidth - Math.Max(0, Padding.Right) - slot;
                        if (x > maxX) x = Math.Max(Padding.Left, maxX);
                    }
                    double y = Padding.Top + row * stride - anchorTop;
                    // Strictly the fixed row height: the arrange slot never
                    // grows. EndSlack lives ONLY in the extent (MeasureOverride),
                    // as empty scrollable space BELOW the last 48px row - a
                    // taller slot made the container center its content and
                    // show the 12px ABOVE the last row instead.
                    child.Arrange(new Rect(x, y, slot, rowHeight));
                }

                _lastArrangedFirstIndex = _realizedFirstIndex;
                _lastArrangedLastIndex = _realizedLastIndex;
                _lastArrangedChildCount = childCount;
                _lastArrangedColumns = cols;
                _lastArrangedRowHeight = rowHeight;
                _lastArrangedSlot = slot;
                _lastArrangedGap = _gapH;
                _lastArrangedPadding = Padding;
                _lastArrangedFinalSize = finalSize;
                _lastArrangedFirstChild = firstChild;
                _arrangeDirty = false;
            }

            // Anchor + sub-pixel scroll translation are refreshed even when
            // child rects didn't need re-arranging.
            _arrangedAnchorTop = anchorTop;
            _scrollTranslation.Y = _scrollOwner == null ? 0 : anchorTop - _offset.Y;

            double viewportWidth = ResolveWidth(finalSize.Width);
            // Keep the viewport height established by MeasureOverride. When this
            // panel is the ScrollViewer's IScrollInfo provider, finalSize.Height is
            // the ItemsPresenter slot and must never be treated as the viewport;
            // doing so would hide the scrollbar on the very next layout pass.
            double viewportHeight = IsFinitePositive(_viewport.Height)
                ? _viewport.Height
                : ResolveViewportHeight(
                    finalSize.Height,
                    (_scrollOwner ?? _fallbackScrollViewer)?.ActualHeight ?? 0,
                    (_scrollOwner ?? _fallbackScrollViewer) is ScrollViewer scrollViewer
                        ? scrollViewer.Padding.Top + scrollViewer.Padding.Bottom
                        : 0);
            _viewport = new Size(viewportWidth, viewportHeight);
            return finalSize;
        }

        protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
        {
            base.OnItemsChanged(sender, args);
            if (args.Action is NotifyCollectionChangedAction.Remove
                or NotifyCollectionChangedAction.Replace
                or NotifyCollectionChangedAction.Reset)
                _rowHeight = 0;
            _arrangeDirty = true;
            InvalidateMeasure();
        }
    }
}
