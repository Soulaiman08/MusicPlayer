using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using MusicPlayer.Views;

namespace MusicPlayer.Views.Controls;

public partial class TrackTableView : UserControl
{
    private ScrollViewer? _scrollViewer;
    private ScrollContentPresenter? _scrollContentPresenter;
    private bool _drawerTransitionActive;
    private bool _scrollbarVisibilityLocked;
    private bool _updatingItemsPanelLayout;
    private double _lastHeaderWidth = double.NaN;
    private ScrollBarVisibility _previousScrollBarVisibility;
    private bool _columnSyncQueued;
    private bool _windowStateHooked;

    public static readonly DependencyProperty HeaderProperty =
        DependencyProperty.Register(nameof(Header), typeof(TrackTableHeader), typeof(TrackTableView),
            new FrameworkPropertyMetadata(null, OnHeaderChanged));

    public static readonly DependencyProperty ItemsSourceProperty =
        DependencyProperty.Register(nameof(ItemsSource), typeof(IEnumerable), typeof(TrackTableView));

    public static readonly DependencyProperty ItemTemplateProperty =
        DependencyProperty.Register(nameof(ItemTemplate), typeof(DataTemplate), typeof(TrackTableView));

    public TrackTableHeader? Header
    {
        get => (TrackTableHeader?)GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public DataTemplate? ItemTemplate
    {
        get => (DataTemplate?)GetValue(ItemTemplateProperty);
        set => SetValue(ItemTemplateProperty, value);
    }

    public ListBox InnerListBox => TrackList;
    public ItemCollection Items => TrackList.Items;
    public ItemContainerGenerator ItemContainerGenerator => TrackList.ItemContainerGenerator;

    public TrackTableView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            AttachScrollViewer();
            HookWindowStateChanged();
            // Live k updates (wallpaper alpha / theme switch) resize the frame
            // immediately, exactly like WinUI 3. Unsubscribed on Unloaded.
            AdaptiveTableSurface.Changed -= OnAdaptiveTableSurfaceChanged;
            AdaptiveTableSurface.Changed += OnAdaptiveTableSurfaceChanged;
            ApplyAdaptiveTableFrame();
            SynchronizeInitialColumnWidths();
            QueueColumnWidthSync();
        };
        // No view-level SizeChanged sync: the ScrollContentPresenter's own
        // SizeChanged is the single trigger for viewport width changes.
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is not true) return;
            ApplyAdaptiveTableFrame();
            // Re-entry after Collapsed (second detail visit): the template
            // ScrollViewer may have been re-created/detached and the panel may
            // hold a stale viewport. Re-attach and force realized rows to
            // re-measure/arrange instead of relying on cached layout validity.
            AttachScrollViewer();
            UpdateVirtualizingPanelLayout();
            QueueColumnWidthSync();
        };
        Unloaded += (_, _) =>
        {
            SetDrawerTransitionActive(false);
            DetachScrollViewer();
            AdaptiveTableSurface.Changed -= OnAdaptiveTableSurfaceChanged;
        };
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        // The frame lives in the APK_TrackTableView template; resolve it as
        // soon as the template is applied, not only when the view is loaded.
        ApplyAdaptiveTableFrame();
    }

    private void OnAdaptiveTableSurfaceChanged() => ApplyAdaptiveTableFrame();

    public void ScrollIntoView(object item) => TrackList.ScrollIntoView(item);

    public void SetDrawerTransitionActive(bool active)
    {
        if (_drawerTransitionActive == active) return;
        _drawerTransitionActive = active;

        if (active)
        {
            if (_scrollViewer?.ComputedVerticalScrollBarVisibility == Visibility.Visible)
            {
                _previousScrollBarVisibility = ScrollViewer.GetVerticalScrollBarVisibility(TrackList);
                _scrollbarVisibilityLocked = true;
                ScrollViewer.SetVerticalScrollBarVisibility(TrackList, ScrollBarVisibility.Visible);
            }
        }
        else
        {
            if (_scrollbarVisibilityLocked)
            {
                ScrollViewer.SetVerticalScrollBarVisibility(TrackList, _previousScrollBarVisibility);
                _scrollbarVisibilityLocked = false;
            }
            // One settled sync at animation end replaces every per-frame
            // SizeChanged sync suppressed during the transition. Flex-only:
            // the full redistribution stays reserved for initial load,
            // show/hide, drag-resize commits, and overflow-threshold
            // crossings, so frozen columns never snap at settle.
            QueueColumnWidthSync();
        }
    }

    private static void OnHeaderChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not TrackTableView view) return;

        if (e.OldValue is TrackTableHeader oldHeader)
        {
            oldHeader.Table = null;
            oldHeader.SizeChanged -= view.Header_SizeChanged;
            oldHeader.MasterColumnWidthChanged -= view.Header_MasterColumnWidthChanged;
        }

        if (e.NewValue is TrackTableHeader header)
        {
            header.Table = TrackTable.GetState(view);
            header.SizeChanged += view.Header_SizeChanged;
            header.MasterColumnWidthChanged += view.Header_MasterColumnWidthChanged;
            view.BindHeaderWidthToViewport();
        }
    }

    private void Header_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        if (Math.Abs(e.NewSize.Width - _lastHeaderWidth) <= 0.5) return; // genuine viewport change only
        _lastHeaderWidth = e.NewSize.Width;
        _updatingItemsPanelLayout = true;
        try { Header?.SyncMasterColumnWidth(); }
        finally { _updatingItemsPanelLayout = false; }
        UpdateVirtualizingPanelLayout();
        // No queued width sync here: the presenter's own SizeChanged already
        // drove the delta update synchronously in this same layout pass.
    }

    private void Header_MasterColumnWidthChanged(object? sender, EventArgs e)
        => UpdateVirtualizingPanelLayout();

    private void HookWindowStateChanged()
    {
        if (_windowStateHooked) return;
        if (Window.GetWindow(this) is not { } window) return;
        window.StateChanged += OnWindowStateChanged;
        window.Activated += OnWindowActivated;
        _windowStateHooked = true;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
        => QueueColumnWidthSync();

    // Minimize->Restore: StateChanged fires before ActualWidth settles, but
    // Activated arrives as the restored window/layout becomes final. Queue
    // the same deferred sync so rows align immediately, no scroll nudge needed.
    private void OnWindowActivated(object? sender, EventArgs e)
        => QueueColumnWidthSync();

    // Single coalesced sync for non-presenter triggers (Loaded, visibility
    // re-entry, window state/activated). Viewport width changes themselves
    // are handled synchronously by Presenter_SizeChanged. This pass runs the
    // same delta path (SetViewportWidth is delta-first whenever a baseline
    // exists) and re-arranges realized rows once at the settled width.
    private void QueueColumnWidthSync()
    {
        // During the drawer animation only the lightweight live path runs:
        // shared pixel widths track the shrinking/growing viewport per frame
        // (no forced UpdateLayout, no realized-row invalidation walk), so the
        // table stays locked inside the right edge instead of overflowing at
        // the old wider widths until settle.
        if (_drawerTransitionActive)
        {
            ApplyLiveColumnWidthsDuringDrawer();
            return;
        }
        if (_columnSyncQueued || !IsLoaded) return;
        _columnSyncQueued = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            _columnSyncQueued = false;
            if (!IsVisible || ActualWidth <= 0) return; // minimized/zero-width: Activated re-queues on restore
            if (Header?.Table is { } table)
            {
                double settledWidth = GetRowViewportWidth();
                if (settledWidth > 0) table.SetViewportWidth(settledWidth, flexOnly: true);
            }
            InvalidateRealizedRowContainers();
            UpdateVirtualizingPanelLayout();
        }));
    }

    // Cold-start alignment, synchronous: reserve the scrollbar, derive the
    // full-distribution widths (flexOnly: false) from the REAL viewport
    // width, then apply the one shared pixel snapshot to the header and
    // every already-realized row in this same call - so frame 1 already
    // matches the post-toggle layout instead of waiting for a queued pass.
    private void SynchronizeInitialColumnWidths()
    {
        if (Header?.Table is not { } table) return;
        double width = GetRowViewportWidth();
        if (!double.IsFinite(width) || width <= 0) return;
        table.SetViewportWidth(width, flexOnly: false);
        Header.SyncAllColumnWidths();
        InvalidateRealizedRowContainers();
        UpdateVirtualizingPanelLayout();
    }

    // Live-only path used while the drawer animates: recomputes the shared
    // pixel widths from the header's current arranged width (which already
    // excludes the scrollbar reserve) and notifies header + realized rows
    // through TrackTableState. No UpdateLayout, no container invalidation.
    private void ApplyLiveColumnWidthsDuringDrawer()
    {
        if (Header?.Table is not { } table) return;
        // Width comes from the ScrollContentPresenter itself - the exact
        // arranged width the rows live in - so header and rows agree by
        // construction, with no margin/reserve arithmetic at all.
        double width = GetRowViewportWidth();
        if (!double.IsFinite(width) || width <= 0) return;
        // Flex-only: Title + Artists track the animation; Album/Genres/Year
        // keep their frozen widths so their cells never re-measure per frame.
        table.SetViewportWidth(width, flexOnly: true);
    }

    private void InvalidateRealizedRowContainers()
    {
        TrackList.InvalidateMeasure();
        TrackList.InvalidateArrange();
        if (FindVisualChild<VirtualizingBalancedPanel>(TrackList) is not { } panel) return;
        panel.InvalidateMeasure();
        panel.InvalidateArrange();
        int count = VisualTreeHelper.GetChildrenCount(panel);
        for (int i = 0; i < count; i++)
        {
            if (VisualTreeHelper.GetChild(panel, i) is UIElement child)
            {
                child.InvalidateMeasure();
                child.InvalidateArrange();
                // Force the row itself (not just its ListBoxItem container) to
                // re-apply shared column widths at the new slot width. Refresh
                // invalidates TrackRowGrid -> row -> ContentPresenter ->
                // ListBoxItem, mirroring the layout pass SelectionChanged runs.
                if (FindVisualChild<TrackTableRow>(child) is { } row)
                    row.RefreshColumnWidths();
            }
        }
        // Synchronous layout so the invalidated inner grids re-measure and
        // re-arrange now, in the settled callback (not on next scroll).
        TrackList.UpdateLayout();
    }

    private void UpdateVirtualizingPanelLayout()
    {
        if (_updatingItemsPanelLayout) return;
        var balancedPanel = FindVisualChild<VirtualizingBalancedPanel>(TrackList);
        var stackPanel = balancedPanel == null ? FindVisualChild<VirtualizingStackPanel>(TrackList) : null;
        if (balancedPanel == null && stackPanel == null) return;

        _updatingItemsPanelLayout = true;
        try
        {
            if (balancedPanel != null)
            {
                // Width-only change: the panel re-solves on measure but skips
                // container churn when the realized range is unchanged.
                balancedPanel.InvalidateMeasure();
                balancedPanel.InvalidateArrange();
                balancedPanel.UpdateLayout();
            }
            else
            {
                stackPanel!.InvalidateArrange();
                stackPanel.UpdateLayout();
            }
        }
        finally { _updatingItemsPanelLayout = false; }
    }

    private void AttachScrollViewer()
    {
        DetachScrollViewer();
        TrackList.ApplyTemplate();
        _scrollViewer = TrackList.Template?.FindName("PART_ItemsHost", TrackList) as ScrollViewer;

        // TrackTableView virtualizes through the VirtualizingBalancedPanel
        // IScrollInfo implementation. Logical scrolling must be enabled on the
        // inner ScrollViewer so ScrollContentPresenter hands it a ScrollOwner and
        // reads extent/viewport from the panel (instead of physically scrolling
        // an ItemsPresenter measured at infinite height).
        if (_scrollViewer != null)
        {
            _scrollViewer.CanContentScroll = true;
            // Structural width lock: the header's Width is bound DIRECTLY to
            // the ScrollContentPresenter's arranged ActualWidth (the exact
            // column the rows live in, beside the dedicated scrollbar column
            // in the ScrollViewer template). Header.ActualWidth therefore
            // equals the row viewport width mathematically at all times -
            // cold start, window resize, and every sidebar animation frame -
            // with no margin reserve, no estimates, and no sync passes.
            _scrollViewer.ApplyTemplate();
            _scrollContentPresenter = FindVisualChild<ScrollContentPresenter>(_scrollViewer);
            BindHeaderWidthToViewport();
            // The presenter IS the rows' container: its own SizeChanged is the
            // earliest, lag-free signal that the available row width changed
            // (parent SizeChanged can trail it by a layout pass).
            if (_scrollContentPresenter is not null)
                _scrollContentPresenter.SizeChanged += Presenter_SizeChanged;
        }
    }

    private void Presenter_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || Header?.Table is not { } table) return;
        double width = _scrollContentPresenter?.ActualWidth ?? 0;
        if (!double.IsFinite(width) || width <= 0) return;
        // Synchronous in this same call stack: during the drawer this is the
        // flex-only delta path; otherwise the full weighted pass. The state
        // notification applies the fresh snapshot to header + rows inline.
        table.SetViewportWidth(width, flexOnly: _drawerTransitionActive);
    }

    private void DetachScrollViewer()
    {
        if (_scrollContentPresenter is not null)
            _scrollContentPresenter.SizeChanged -= Presenter_SizeChanged;
        _scrollViewer = null;
        _scrollContentPresenter = null;
        if (Header != null)
        {
            Header.ClearValue(FrameworkElement.WidthProperty);
            Header.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
    }

    private void BindHeaderWidthToViewport()
    {
        if (Header == null) return;
        if (_scrollContentPresenter == null)
        {
            Header.ClearValue(FrameworkElement.WidthProperty);
            Header.HorizontalAlignment = HorizontalAlignment.Stretch;
            return;
        }
        Header.HorizontalAlignment = HorizontalAlignment.Left;
        Header.SetBinding(FrameworkElement.WidthProperty, new Binding(nameof(FrameworkElement.ActualWidth))
        {
            Source = _scrollContentPresenter,
            Mode = BindingMode.OneWay,
        });
    }

    // Single source of truth for the table's available width: the exact inner
    // width where the rows live (ScrollContentPresenter), never an estimate
    // derived from the outer control minus a scrollbar guess.
    private double GetRowViewportWidth()
    {
        double presenterWidth = _scrollContentPresenter?.ActualWidth ?? 0;
        if (double.IsFinite(presenterWidth) && presenterWidth > 0) return presenterWidth;
        return Header?.ActualWidth ?? 0;
    }

    // The primary column is Star in both header and rows, so both absorb
    // (gridWidth - fixed - secondaryPixels). The row grid is arranged at the
    // ListBox viewport width (minus the vertical scrollbar), while the header
    // spans the full control width - without reserving the scrollbar width on
    // the header here, the header star is one scrollbar wider than the row
    // star and every column boundary jumps on resize release (EndResize
    // restores Star; during DragDelta all columns are pixel-sized and align).
    // The single outer frame lives in the APK_TrackTableView template and
    // wraps BOTH the header (row 0) and the list (row 1). Corners are fixed:
    // top-left always rounded (when k > 0), top-right rounded except on the
    // All Songs surface (flush against the scrollbar edge), bottom always
    // sharp with no bottom hairline and no extra bottom padding.
    private void ApplyAdaptiveTableFrame()
    {
        ApplyTemplate();
        if (Template?.FindName("TableFrame", this) is not Border frame) return;

        bool adaptive = AdaptiveTableSurface.HasAdaptiveContrast;
        bool roundTopRight = TrackTable.GetRoundTopRightCorner(this);
        // Detail pages opt out of the outer frame entirely (borderless, like
        // the standard library pages at k = 0).
        bool showFrame = TrackTable.GetShowFrame(this);
        // TableFrame keeps ONLY rounding/clipping and the background scrim:
        // it never draws hairlines, because it spans the list extent and its
        // side lines would hang below the last row whenever the list has
        // end-of-scroll slack. The side hairlines live on the header + rows.
        if (frame.BorderThickness != new Thickness(0)) frame.BorderThickness = new Thickness(0);
        var radius = adaptive && showFrame
            ? new CornerRadius(12, roundTopRight ? 12 : 0, 0, 0)
            : new CornerRadius(0);
        if (frame.CornerRadius != radius) frame.CornerRadius = radius;
        if (frame.Padding != new Thickness(0)) frame.Padding = new Thickness(0);
        // Header carries the top and side hairlines itself (bounded to its 38px),
        // with the inner radius matching the frame (11 = 12 minus the 1px line).
        if (Template?.FindName("HeaderScrim", this) is Border headerScrim)
        {
            var scrimRadius = adaptive
                ? new CornerRadius(11, roundTopRight ? 11 : 0, 0, 0)
                : new CornerRadius(0);
            if (headerScrim.CornerRadius != scrimRadius) headerScrim.CornerRadius = scrimRadius;
            var scrimThickness = adaptive && showFrame
                ? new Thickness(1, 1, 1, 0)
                : new Thickness(0);
            if (headerScrim.BorderThickness != scrimThickness) headerScrim.BorderThickness = scrimThickness;
        }
    }



    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            if (FindVisualChild<T>(child) is { } descendant) return descendant;
        }

        return null;
    }
}

public sealed class TrackTableScrollViewer : ScrollViewer
{
    public static readonly DependencyProperty HeaderProperty =
        DependencyProperty.Register(nameof(Header), typeof(TrackTableHeader), typeof(TrackTableScrollViewer));

    public TrackTableHeader? Header
    {
        get => (TrackTableHeader?)GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }
}
