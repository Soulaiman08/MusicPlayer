using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace MusicPlayer.Views.Controls;

/// <summary>
/// Column header that publishes its realized primary width to the shared track-table state.
/// </summary>
public sealed class TrackTableHeader : UserControl
{
    public static readonly DependencyProperty TableProperty =
        DependencyProperty.Register(nameof(Table), typeof(TrackTableState), typeof(TrackTableHeader),
            new PropertyMetadata(null, OnTableChanged));

    public static readonly DependencyProperty HeaderPaddingLeftProperty =
        DependencyProperty.Register(nameof(HeaderPaddingLeft), typeof(double), typeof(TrackTableHeader),
            new PropertyMetadata(12.0));

    public static readonly DependencyProperty ShowColumnRulesProperty =
        DependencyProperty.Register(nameof(ShowColumnRules), typeof(bool), typeof(TrackTableHeader),
            new PropertyMetadata(true));

    public double HeaderPaddingLeft
    {
        get => (double)GetValue(HeaderPaddingLeftProperty);
        set => SetValue(HeaderPaddingLeftProperty, value);
    }

    public bool ShowColumnRules
    {
        get => (bool)GetValue(ShowColumnRulesProperty);
        set => SetValue(ShowColumnRulesProperty, value);
    }

    public TrackTableState? Table
    {
        get => (TrackTableState?)GetValue(TableProperty);
        set => SetValue(TableProperty, value);
    }

    // Adaptive surfaces: separators, header scrim and hover fill follow the
    // single k source through DynamicResource-set references (fallback keeps
    // the native look if the key is missing).
    private static readonly Brush _hoverFallback = CreateFrozenBrush(Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF));
    private static readonly Brush _closeFill = CreateFrozenBrush(Color.FromArgb(0xC4, 0xFF, 0xFF, 0xFF));

    private readonly Grid _grid = new() { Height = 38, Margin = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch, ClipToBounds = false, SnapsToDevicePixels = true, UseLayoutRounding = true };
    private readonly List<Grid> _cells = new();
    private readonly List<Thumb> _handles = new();
    private readonly List<int> _handleColumns = new();
    private TrackTableState? _hookedTable;

    private int _dragLeft = -1;
    private int _dragRight = -1;
    private double _dragStartX;
    private double _dragInitLeft;
    private double _dragInitRight;
    // Non-clipped adorner overlay hosting the resize thumbs on the seam.
    private ResizeHandleAdorner? _handleOverlay;
    private AdornerLayer? _handleOverlayLayer;

    public Button? ColumnsButton { get; private set; }

    public event EventHandler? ColumnsMenuRequested;
    internal event EventHandler? MasterColumnWidthChanged;

    public TrackTableHeader()
    {
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        // The resize handle straddles the header's bottom edge, so the header
        // must not clip its own visual children, and the whole header must
        // render above the track list below it (sibling order alone would
        // let the list cover the handle's bottom overhang).
        ClipToBounds = false;
        Panel.SetZIndex(this, 20);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Padding = new Thickness(0);
        Content = _grid;
        Loaded += (_, _) =>
        {
            ElevateAboveTrackList();
            InitializeColumnWidths();
            EnsureHandleOverlay();
        };
        Unloaded += (_, _) => DetachHandleOverlay();
        IsVisibleChanged += (_, e) =>
        {
            if (_handleOverlay is not null)
                _handleOverlay.Canvas.Visibility = e.NewValue is true ? Visibility.Visible : Visibility.Collapsed;
        };
        SizeChanged += (_, _) =>
        {
            UpdateTableViewportWidth();
            UpdateThumbPositions();
        };
        // Width changes, not every layout pass: LayoutUpdated ran on every
        // scroll frame and could force a second panel layout.
        _grid.SizeChanged += (_, e) =>
        {
            if (e.WidthChanged) SyncMasterColumnWidth();
        };
    }

    // Panel.ZIndex only orders DIRECT children of the same Panel, so elevating
    // this header element alone cannot beat the track list in a sibling row.
    // Walk up past non-Panel decorators (Border/ContentPresenter) to the shared
    // layout Panel that contains both branches and raise THAT direct child,
    // with ClipToBounds=false along the whole chain so the resize handle's
    // bottom overhang renders and hit-tests above the first track row.
    private void ElevateAboveTrackList()
    {
        DependencyObject? node = this;
        DependencyObject? directChild = null;
        while (VisualTreeHelper.GetParent(node) is DependencyObject parent)
        {
            if (parent is FrameworkElement parentElement)
                parentElement.ClipToBounds = false;
            directChild = node;
            if (parent is Panel panel && panel.Children.Count > 1)
            {
                if (directChild is FrameworkElement childElement)
                    Panel.SetZIndex(childElement, 20);
                break;
            }
            node = parent;
        }
    }

    internal void SyncMasterColumnWidth()
    {
        if (Table is not { } table) return;
        int primaryIndex = -1;
        for (int i = 0; i < table.ColumnCount; i++)
        {
            if (!table.IsHidden(i))
            {
                primaryIndex = i;
                break;
            }
        }
        if (primaryIndex < 0 || primaryIndex + 1 >= _grid.ColumnDefinitions.Count) return;

        if (table.SetMasterPrimaryWidth(_grid.ColumnDefinitions[primaryIndex + 1].ActualWidth))
            MasterColumnWidthChanged?.Invoke(this, EventArgs.Empty);
    }

    // Reads every column's realized ActualWidth (after a forced layout so a
    // just-maximized/restored window reports final bounds) and broadcasts
    // them as the shared pixel widths rows consume. Call only outside a
    // layout pass (deferred Loaded-priority sync), never from SizeChanged.
    internal void SyncAllColumnWidths()
    {
        if (Table is not { } table) return;
        UpdateLayout();
        var widths = new double[table.ColumnCount];
        for (int i = 0; i < table.ColumnCount; i++)
        {
            double actual = i + 1 < _grid.ColumnDefinitions.Count
                ? _grid.ColumnDefinitions[i + 1].ActualWidth
                : 0;
            // Not-yet-arranged columns read 0 during state transitions; keep
            // the existing pixel width instead of broadcasting 0 into rows.
            widths[i] = actual > 0 ? actual : table.Columns[i].PixelWidth;
        }
        if (table.SetColumnPixelWidths(widths))
            MasterColumnWidthChanged?.Invoke(this, EventArgs.Empty);
    }

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static void OnTableChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var header = (TrackTableHeader)d;
        TrackTable.SetState(header, header.Table);
        header.Build();
        if (header.IsLoaded)
            header.InitializeColumnWidths();
    }

    private void InitializeColumnWidths()
    {
        if (Table is not { } table || !double.IsFinite(_grid.ActualWidth) || _grid.ActualWidth <= 0)
            return;
        table.InitializeColumnWidths(_grid.ActualWidth);
    }

    internal void UpdateTableViewportWidth()
    {
        if (Table is { } table && double.IsFinite(_grid.ActualWidth) && _grid.ActualWidth > 0)
        {
            // Store the viewport and, if this table was first shown collapsed
            // (secondary widths still 0), calculate concrete pixel widths now
            // instead of leaving Title as an unconstrained star.
            table.EnsureColumnWidthsCalculated(_grid.ActualWidth);
            UpdateLayout();
        }
    }

    private void Build()
    {
        if (_hookedTable is not null)
        {
            _hookedTable.Changed -= OnTableStateChanged;
        }
        _hookedTable = null;

        _grid.Children.Clear();
        _grid.ColumnDefinitions.Clear();
        _handleOverlay?.Canvas.Children.Clear();
        _cells.Clear();
        _handles.Clear();
        _handleColumns.Clear();

        var table = Table;
        if (table is null) return;

        _hookedTable = table;
        table.Changed += OnTableStateChanged;

        int text = table.ColumnCount;
        _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48), MinWidth = 0 });
        for (int i = 0; i < text; i++)
            _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = table.Columns[i].GridWidth, MinWidth = 0 });
        _grid.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(40, GridUnitType.Pixel),
            MinWidth = 0,
        });

        // Transparent: the header scrim + bottom hairline live in the
        // APK_TrackTableView template, spanning the FULL frame width. Drawing
        // them here (inside this grid, which is right-margin-reserved for the
        // scrollbar) left an empty rounded gap above the scrollbar track.
        _grid.Background = Brushes.Transparent;
        AddArt();
        for (int i = 0; i < text; i++)
            AddTextColumn(table, i);
        AddOptionsCell(table, text);
        for (int i = 1; i < text; i++)
            AddHandle(table, i, i + 1);

        ApplyWidths();
        ApplyState();
    }

    private void AddArt()
    {
        var art = new Path
        {
            Data = Application.Current?.TryFindResource("Icon.Album") as Geometry,
            Stretch = Stretch.Uniform,
            Width = 15,
            Height = 15,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        art.SetResourceReference(Shape.FillProperty, AdaptiveTableSurface.HeaderArtworkMarkKey);
        Grid.SetColumn(art, 0);
        _grid.Children.Add(art);
    }

    private void AddSeparator(int column)
    {
        if (!ShowColumnRules) return;
        var separator = new Rectangle
        {
            Width = 1,
            Height = double.NaN,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0),
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
            IsHitTestVisible = false,
        };
        separator.SetResourceReference(Shape.FillProperty, AdaptiveTableSurface.HeaderColumnRuleKey);
        RenderOptions.SetEdgeMode(separator, EdgeMode.Aliased);
        Grid.SetColumn(separator, column);
        _grid.Children.Add(separator);
    }

    private void AddTextColumn(TrackTableState table, int index)
    {
        AddSeparator(index + 1);

        // The grid no longer clips (the resize grip must escape it), so cell
        // bounds stay exactly inside the 38px header. The old negative vertical
        // margins only ever produced clipped-overflow hover fills.
        var cell = new Grid { Tag = index, Cursor = Cursors.Hand, Margin = new Thickness(0), ClipToBounds = true };
        cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 0 });
        cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46, GridUnitType.Pixel), MinWidth = 0 });
        Grid.SetColumn(cell, index + 1);
        cell.MouseLeftButtonUp += OnCellClick;
        cell.MouseEnter += OnCellEnter;
        cell.MouseLeave += OnCellLeave;

        var label = new TextBlock
        {
            Text = table.Labels[index],
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(HeaderPaddingLeft, 0, 8, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            ClipToBounds = true,
            ToolTip = "Click to resize this column",
        };
        Grid.SetColumn(label, 0);
        cell.Children.Add(label);

        var hide = CreateHideButton(table, index);
        Grid.SetColumn(hide, 1);
        hide.Click += (_, _) =>
        {
            UpdateTableViewportWidth();
            table.HideColumn(index);
        };
        cell.Children.Add(hide);

        _grid.Children.Add(cell);
        _cells.Add(cell);
    }

    private Button CreateHideButton(TrackTableState table, int index)
    {
        // Single-layer glyph: the template's circular halo is the only circle;
        // the x itself is a crisp stroke path tinted by the button Foreground.
        var glyph = new Path
        {
            // Exact symmetric diagonals inset 1.5px inside a 10x10 box: crossing
            // at (5,5) = circle center (12,12); (24-10)/2 = 7px exact per side.
            Data = Geometry.Parse("M 1.5,1.5 L 8.5,8.5 M 8.5,1.5 L 1.5,8.5"),
            StrokeThickness = 1.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Stretch = Stretch.None,
            Width = 10,
            Height = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0),
        };
        glyph.SetBinding(Path.StrokeProperty, new Binding(nameof(Button.Foreground))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1),
        });

        var button = new Button
        {
            ToolTip = $"Hide the {table.Labels[index]} column",
            Width = 24,
            Height = 24,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 14, 0),
            Content = glyph,
            Cursor = Cursors.Hand,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = CreateFrozenBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)),
            Template = BuildHideButtonTemplate(),
        };
        button.SetBinding(UIElement.VisibilityProperty, TrackBinding.Active(table, index));
        return button;
    }

    // Custom circular template for the column-hide (x) button: overrides WPF's
    // default Button template entirely (no pale-blue #BEE6FD hover square).
    private static ControlTemplate BuildHideButtonTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var root = new FrameworkElementFactory(typeof(Grid));
        root.SetValue(Panel.BackgroundProperty, Brushes.Transparent);

        var halo = new FrameworkElementFactory(typeof(Border), "Bd");
        halo.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        halo.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
        halo.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        halo.SetValue(Border.CornerRadiusProperty, new CornerRadius(12));
        halo.SetValue(FrameworkElement.WidthProperty, 24.0);
        halo.SetValue(FrameworkElement.HeightProperty, 24.0);
        halo.SetValue(FrameworkElement.SnapsToDevicePixelsProperty, true);
        halo.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        halo.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
        root.AppendChild(halo);

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        presenter.SetValue(FrameworkElement.MarginProperty, new Thickness(0));
        root.AppendChild(presenter);

        template.VisualTree = root;

        var hover = new Trigger { Property = FrameworkElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, CreateFrozenBrush(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF)), "Bd"));
        hover.Setters.Add(new Setter(Border.BorderBrushProperty, CreateFrozenBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)), "Bd"));
        hover.Setters.Add(new Setter(Control.ForegroundProperty, Brushes.White));
        template.Triggers.Add(hover);

        var pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(Border.BackgroundProperty, CreateFrozenBrush(Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF)), "Bd"));
        pressed.Setters.Add(new Setter(Border.BorderBrushProperty, CreateFrozenBrush(Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF)), "Bd"));
        pressed.Setters.Add(new Setter(Control.ForegroundProperty, Brushes.White));
        template.Triggers.Add(pressed);

        template.Seal();
        return template;
    }

    private static Style BuildBadgeStyle()
    {
        var style = new Style(typeof(Border));
        style.Setters.Add(new Setter(Border.BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(Border.BorderBrushProperty, Brushes.Transparent));

        var hover = new Trigger { Property = FrameworkElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF))));
        hover.Setters.Add(new Setter(Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF))));
        style.Triggers.Add(hover);
        style.Seal();
        return style;
    }

    private static ControlTemplate BuildColumnsButtonTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border), "Bd");
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        // Square halo: it fills the full header cell edge-to-edge, so a
        // rounded corner would visually detach it from the table edges.
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(0));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        template.VisualTree = border;

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)), "Bd"));
        template.Triggers.Add(hover);
        var pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)), "Bd"));
        template.Triggers.Add(pressed);
        template.Seal();
        return template;
    }

    private void AddOptionsCell(TrackTableState table, int optionsColumn)
    {
        AddSeparator(optionsColumn + 1);

        var button = new Button
        {
            ToolTip = "Show or hide columns",
            // Fill the whole 40px cell edge-to-edge: the hover halo is the
            // template's root Border, so a 30px button left a small inner box
            // and could clip at the header's right edge.
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            MinWidth = 0,
            MinHeight = 0,
            Margin = new Thickness(0),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Template = BuildColumnsButtonTemplate(),
            Content = new Path
            {
                Data = Geometry.Parse("M5,5 L5,19 M12,5 L12,19 M19,5 L19,19"),
                Stroke = new SolidColorBrush(Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF)),
                StrokeThickness = 1.5,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Fill = null,
                Stretch = Stretch.Uniform,
                Width = 15,
                Height = 15,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
            Visibility = table.HasHiddenColumns ? Visibility.Visible : Visibility.Collapsed,
        };
        button.Click += (_, _) => ColumnsMenuRequested?.Invoke(this, EventArgs.Empty);
        ColumnsButton = button;
        Grid.SetColumn(button, optionsColumn + 1);
        _grid.Children.Add(button);
    }

    private void AddHandle(TrackTableState table, int index, int column)
    {
        var thumb = new Thumb
        {
            Width = 24,
            Height = 22,
            Opacity = 1.0,
            Cursor = Cursors.SizeWE,
            Focusable = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            // Exact straddle: the thumb is centered on the seam (half in the
            // header, half over row 0) by the adorner overlay, which is not
            // clipped by the header chain. Margin is set by AddHandleVisual.
            VerticalAlignment = VerticalAlignment.Bottom,
            ToolTip = "Drag to resize",
            Template = BuildHandleTemplate(),
        };
        Panel.SetZIndex(thumb, 90);
        Grid.SetColumn(thumb, column);
        thumb.DragStarted += (_, _) => OnHandleDragStarted(table, index);
        thumb.DragDelta += (_, _) => OnHandleDragDelta(table);
        thumb.DragCompleted += (_, _) => OnHandleDragCompleted(table);
        AddHandleVisual(thumb);
        _handles.Add(thumb);
        _handleColumns.Add(index);
    }

    // The handle renders in the adorner overlay when available (no clipping,
    // true half-on-each-side straddle); otherwise it stays inside the header
    // with an in-bounds margin so it is never cut off.
    private void AddHandleVisual(Thumb thumb)
    {
        if (_handleOverlay is not null && IsLoaded)
        {
            thumb.Margin = new Thickness(0);
            _handleOverlay.Canvas.Children.Add(thumb);
        }
        else
        {
            thumb.Margin = new Thickness(-12, 0, 0, 0);
            _grid.Children.Add(thumb);
        }
    }

    private void EnsureHandleOverlay()
    {
        if (!IsLoaded) return;
        var layer = AdornerLayer.GetAdornerLayer(this);
        if (layer is null) return; // fallback: in-bounds thumbs stay in the grid
        _handleOverlay ??= new ResizeHandleAdorner(this);
        if (!ReferenceEquals(_handleOverlay.Parent, layer))
        {
            _handleOverlayLayer?.Remove(_handleOverlay);
            layer.Add(_handleOverlay);
            _handleOverlayLayer = layer;
        }
        _handleOverlay.Canvas.Visibility = IsVisible ? Visibility.Visible : Visibility.Collapsed;
        foreach (var thumb in _handles.ToArray())
        {
            if (ReferenceEquals(thumb.Parent, _handleOverlay.Canvas)) continue;
            (thumb.Parent as Panel)?.Children.Remove(thumb);
            thumb.Margin = new Thickness(0);
            _handleOverlay.Canvas.Children.Add(thumb);
        }
        _handleOverlay.InvalidateMeasure();
        _handleOverlay.InvalidateArrange();
    }

    private void DetachHandleOverlay()
    {
        if (_handleOverlay is not { } overlay) return;
        foreach (var thumb in _handles.ToArray())
        {
            if (!ReferenceEquals(thumb.Parent, overlay.Canvas)) continue;
            overlay.Canvas.Children.Remove(thumb);
            thumb.Margin = new Thickness(-12, 0, 0, 0);
            _grid.Children.Add(thumb);
        }
        _handleOverlayLayer?.Remove(overlay);
        _handleOverlay = null;
        _handleOverlayLayer = null;
    }



    private void OnHandleDragStarted(TrackTableState table, int index)
    {
        int right = index;
        while (right < table.ColumnCount && table.IsHidden(right)) right++;
        int left = right - 1;
        while (left >= 0 && table.IsHidden(left)) left--;
        if (left < 0 || right >= table.ColumnCount) { _dragLeft = _dragRight = -1; return; }

        _dragLeft = left;
        _dragRight = right;
        _dragStartX = Mouse.GetPosition(_grid).X;
        _dragInitLeft = _grid.ColumnDefinitions[left + 1].ActualWidth;
        _dragInitRight = _grid.ColumnDefinitions[right + 1].ActualWidth;

        UpdateTableViewportWidth();
        var actuals = new double[table.ColumnCount];
        for (int i = 0; i < table.ColumnCount && i + 1 < _grid.ColumnDefinitions.Count; i++)
            actuals[i] = _grid.ColumnDefinitions[i + 1].ActualWidth;
        table.BeginResize(actuals);
    }

    private void OnHandleDragDelta(TrackTableState table)
    {
        if (_dragLeft < 0 || _dragRight < 0) return;
        double delta = Mouse.GetPosition(_grid).X - _dragStartX;
        table.PreviewResizeBoundaryFromStart(_dragLeft, _dragRight, delta, _dragInitLeft, _dragInitRight);
    }

    private void OnHandleDragCompleted(TrackTableState table)
    {
        if (_dragLeft >= 0 && _dragRight >= 0)
        {
            double delta = Mouse.GetPosition(_grid).X - _dragStartX;
            table.ResizeBoundaryFromStart(_dragLeft, _dragRight, delta, _dragInitLeft, _dragInitRight);
        }
        _dragLeft = -1;
        _dragRight = -1;
        table.EndResize();
    }

    private static ControlTemplate BuildHandleTemplate()
    {
        var template = new ControlTemplate(typeof(Thumb));
        var root = new FrameworkElementFactory(typeof(Border));
        root.SetValue(Border.BackgroundProperty, Brushes.Transparent);

        var bubble = new FrameworkElementFactory(typeof(Border), "bubble");
        bubble.SetValue(Border.WidthProperty, 24.0);
        bubble.SetValue(Border.HeightProperty, 22.0);
        bubble.SetValue(Border.CornerRadiusProperty, new CornerRadius(11));
        // Fully opaque elevated surface: the handle must never look washed out
        // while it overlaps the header and the first row.
        bubble.SetValue(Border.BackgroundProperty, CreateFrozenBrush(Color.FromArgb(0xFF, 0x26, 0x2A, 0x34)));
        bubble.SetValue(FrameworkElement.OpacityProperty, 1.0);
        bubble.SetValue(Border.BorderBrushProperty, CreateFrozenBrush(Color.FromArgb(0xFF, 0x5A, 0x62, 0x75)));
        bubble.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        bubble.SetValue(Border.EffectProperty, new System.Windows.Media.Effects.DropShadowEffect
        {
            BlurRadius = 6,
            ShadowDepth = 1,
            Opacity = 0.45,
            Color = Colors.Black,
        });
        bubble.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        bubble.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bubble.SetValue(FrameworkElement.SnapsToDevicePixelsProperty, true);
        bubble.SetValue(FrameworkElement.UseLayoutRoundingProperty, true);

        // Connected double-headed resize glyph: arrowheads joined by a crisp bar.
        var arrows = new FrameworkElementFactory(typeof(Path));
        arrows.SetValue(Path.DataProperty, Geometry.Parse("M0,5 L5,0 L5,10 Z M5,4.25 L9,4.25 L9,5.75 L5,5.75 Z M14,5 L9,0 L9,10 Z"));
        arrows.SetValue(Path.WidthProperty, 14.0);
        arrows.SetValue(Path.HeightProperty, 10.0);
        arrows.SetValue(Path.FillProperty, CreateFrozenBrush(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)));
        arrows.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        arrows.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        arrows.SetValue(FrameworkElement.UseLayoutRoundingProperty, true);

        bubble.AppendChild(arrows);
        root.AppendChild(bubble);
        template.VisualTree = root;

        var hover = new Trigger { Property = FrameworkElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, CreateFrozenBrush(Color.FromArgb(0xFF, 0x32, 0x38, 0x46)), "bubble"));
        hover.Setters.Add(new Setter(Border.BorderBrushProperty, CreateFrozenBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)), "bubble"));
        template.Triggers.Add(hover);

        var dragging = new Trigger { Property = Thumb.IsDraggingProperty, Value = true };
        dragging.Setters.Add(new Setter(Border.BackgroundProperty, CreateFrozenBrush(Color.FromArgb(0xFF, 0x3B, 0x42, 0x52)), "bubble"));
        template.Triggers.Add(dragging);
        template.Seal();
        return template;
    }

    private void OnCellClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: int index })
        {
            Table?.ToggleActive(index);
        }
        e.Handled = true;
    }

    private void OnCellEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { Tag: int index })
        {
            if (Table is not null) Table.Hover = index;
        }
    }

    private void OnCellLeave(object sender, MouseEventArgs e)
    {
        if (Table is not null) Table.Hover = -1;
    }

    private void OnTableStateChanged(object? sender, EventArgs e)
    {
        ApplyWidths();
        ApplyState();
    }

    private void ApplyWidths()
    {
        var table = Table;
        if (table is null) return;
        table.ApplyColumnWidths(_grid.ColumnDefinitions);
        // Direct positioning, never InvalidateArrange: this runs on every
        // DragDelta frame, and an adorner-layer invalidation would force a
        // full layout pass (lag + one-frame drift behind the divider).
        UpdateThumbPositions();
    }

    /// <summary>Places every overlaid resize thumb centered on its column
    /// boundary and the header/row seam using the exact rounded pixel widths
    /// from <see cref="TrackTableState.GetColumnBoundaryOffset"/>.</summary>
    internal void UpdateThumbPositions()
    {
        if (_handleOverlay is null) return;
        double seam = _grid.ActualHeight;
        for (int k = 0; k < _handles.Count; k++)
        {
            var thumb = _handles[k];
            if (!ReferenceEquals(thumb.Parent, _handleOverlay.Canvas)) continue; // fallback mode
            double x = Table?.GetColumnBoundaryOffset(_handleColumns[k]) ?? 0;
            Canvas.SetLeft(thumb, x - thumb.Width / 2);
            Canvas.SetTop(thumb, seam - thumb.Height / 2);
        }
    }

    private void ApplyState()
    {
        var table = Table;
        if (table is null) return;

        for (int k = 0; k < _handles.Count; k++)
        {
            int handle = _handleColumns[k];
            bool visible = false;
            if (table.Active >= 0 && !table.IsHidden(handle))
            {
                if (handle == table.Active)
                    visible = true;
                else
                {
                    for (int i = table.Active + 1; i < table.ColumnCount; i++)
                    {
                        if (table.IsHidden(i)) continue;
                        visible = handle == i;
                        break;
                    }
                }
            }
            _handles[k].Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        var hoverFill = Application.Current?.TryFindResource(AdaptiveTableSurface.HeaderCellHoverKey) as Brush
            ?? _hoverFallback;
        for (int i = 0; i < _cells.Count; i++)
            _cells[i].Background = table.Hover == i ? hoverFill : Brushes.Transparent;

        if (ColumnsButton != null)
            ColumnsButton.Visibility = table.HasHiddenColumns ? Visibility.Visible : Visibility.Collapsed;

        bool onlyOneVisible = table.VisibleColumnCount <= 1;
        for (int i = 0; i < _cells.Count && i < table.ColumnCount; i++)
        {
            var hideButton = _cells[i].Children.OfType<Button>().FirstOrDefault();
            if (hideButton == null) continue;
            bool lastVisible = onlyOneVisible && !table.IsHidden(i);
            hideButton.IsEnabled = !lastVisible;
            hideButton.Opacity = lastVisible ? 0.45 : 1.0;
            hideButton.ToolTip = lastVisible
                ? "At least one column must remain visible"
                : $"Hide the {table.Labels[i]} column";
        }
        // Visibility changes alter the cumulative boundary math (hidden = 0px).
        UpdateThumbPositions();
    }

}

/// <summary>
/// Non-clipped overlay for the column resize handles. Lives in the window's
/// AdornerLayer (above all content, outside the header's arrange/clip chain)
/// and places each thumb centered on the header/row seam at its column
/// boundary, so the bubble is half in the header and half over row 0.
/// </summary>
internal sealed class ResizeHandleAdorner : Adorner
{
    private readonly TrackTableHeader _header;
    private readonly Canvas _canvas = new() { Background = null, IsHitTestVisible = true };

    public Canvas Canvas => _canvas;

    public ResizeHandleAdorner(TrackTableHeader header) : base(header)
    {
        _header = header;
        AddVisualChild(_canvas);
        AddLogicalChild(_canvas);
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => _canvas;

    protected override Size MeasureOverride(Size constraint)
    {
        _canvas.Measure(constraint);
        return AdornedElement.RenderSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // Lightweight: no per-thumb math here beyond the shared helper, and
        // nothing in the drag path ever re-enters this arrange.
        _header.UpdateThumbPositions();
        // The canvas is arranged at the header's size; children positioned
        // below it (half over row 0) still render: Canvas never clips.
        _canvas.Arrange(new Rect(new Point(0, 0), finalSize));
        return finalSize;
    }
}

internal static class TrackBinding
{
    public static Binding Active(TrackTableState table, int index)
        => new(nameof(TrackTableState.Active))
        {
            Source = table,
            Converter = ActiveColumnToVisibility.Instance,
            ConverterParameter = index.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

}

internal sealed class ActiveColumnToVisibility : IValueConverter
{
    public static readonly ActiveColumnToVisibility Instance = new();

    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        bool match = parameter is not null
            && value is int active
            && int.TryParse(parameter.ToString(), out int wanted)
            && active == wanted;
        return match ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}
