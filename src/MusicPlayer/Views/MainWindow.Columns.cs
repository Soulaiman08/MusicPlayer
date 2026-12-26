using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MusicPlayer.Diagnostics;
using MusicPlayer.Library;
using MusicPlayer.Views.Controls;

namespace MusicPlayer.Views
{
    /// <summary>Unified Folder Details grid: folder cards for FolderItems,
    /// track cards for MusicTracks, in one panel (folders first).</summary>
    public sealed class FolderTrackGridTemplateSelector : DataTemplateSelector
    {
        public DataTemplate? FolderTemplate { get; set; }
        public DataTemplate? TrackTemplate { get; set; }

        public override DataTemplate? SelectTemplate(object item, DependencyObject container) =>
            item is MusicPlayer.Models.FolderItem ? FolderTemplate : TrackTemplate;
    }

    public partial class MainWindow
    {
        public static readonly DependencyProperty IsSongsGridViewProperty =
            DependencyProperty.Register(nameof(IsSongsGridView), typeof(bool), typeof(MainWindow),
                new PropertyMetadata(false));

        /// <summary>False shows the tracks table, true shows the album-art card grid.</summary>
        public bool IsSongsGridView
        {
            get => (bool)GetValue(IsSongsGridViewProperty);
            set => SetValue(IsSongsGridViewProperty, value);
        }

        /// <summary>Switches the tracks view between the column table and the card grid.</summary>
        private void ToggleSongsLayout_Click(object sender, RoutedEventArgs e)
        {
            bool showGrid = !IsSongsGridView;
            string mode = showGrid ? "grid" : "list";
            // Tracks-surface probes/selection clearing only belong to the
            // Songs tab itself: on the Folders tab (root or drilled) the
            // toggle is a pure IsSongsGridView visibility swap, exactly
            // like the standalone Folders page — no probing of the hidden
            // Tracks panel.
            bool onSongsTab = ViewModel?.CurrentTab == "songs";
            AlbumArtUiProbe? imageProbe = showGrid && onSongsTab
                ? BeginTracksImageProbe("mode-toggle", mode)
                : null;

            IsSongsGridView = showGrid;
            // Folder views share the toggle purely through visibility: the
            // grid ItemsControl (same panel/template as Folder Details) and
            // the unified table swap in XAML, so no panel swapping is needed.
            if (onSongsTab)
            {
                SongsTable.ClearSelection();
                BeginTracksSurfaceProbe("mode-toggle", mode, imageProbe);
            }
        }

        // Weighted compression: Title (primary) carries 2.4* so it absorbs
        // most of a shrink, Artists 1.3* shares the rest, the remaining
        // columns stay compact. Tight floors guarantee the sum of minimums
        // never exceeds the viewport with the sidebar open.
        private static readonly string[] StandardColumns = { "Title", "Artists", "Album", "Genres" };
        private static readonly double[] StandardWeights = { 2.4, 1.3, 1.5, 0.9 };
        private static readonly double[] StandardMinimums = { 90, 76, 84, 56 };

        public TrackTableState SongsTable { get; } =
            new("Songs", new[] { "Title", "Artists", "Album", "Genres", "Year" },
                new[] { 2.4, 1.3, 1.5, 0.9, 0.8 }, new double[] { 90, 76, 84, 56, 48 });

        public TrackTableState AlbumTable { get; } =
            new("Album", new[] { "Title", "Artists", "Genres", "Year" },
                new[] { 2.4, 1.3, 0.9, 0.8 }, new double[] { 90, 76, 56, 48 });

        public TrackTableState RecentPlayTable { get; } =
            new("RecentPlay", StandardColumns, StandardWeights, StandardMinimums);
        public TrackTableState RecentAddTable { get; } =
            new("RecentAdd", StandardColumns, StandardWeights, StandardMinimums);
        public TrackTableState MostPlayedTable { get; } =
            new("MostPlayed", StandardColumns, StandardWeights, StandardMinimums);
        public TrackTableState FavoritesTable { get; } =
            new("Favorites", StandardColumns, StandardWeights, StandardMinimums);
        public TrackTableState ArtistDetailTable { get; } =
            new("ArtistDetail", StandardColumns, StandardWeights, StandardMinimums);
        public TrackTableState FolderDetailTable { get; } =
            new("FolderDetail", new[] { "Title", "Artists", "Album", "Genres", "Year" },
                new[] { 2.4, 1.3, 1.5, 0.9, 0.8 }, new double[] { 90, 76, 84, 56, 48 });
        public TrackTableState FoldersRootTable { get; } =
            new("FoldersRoot", new[] { "Title", "Artists", "Album", "Genres", "Year" },
                new[] { 2.4, 1.3, 1.5, 0.9, 0.8 }, new double[] { 90, 76, 84, 56, 48 });
        // Separate state for the All Songs tab instance: sharing one state
        // between two (alternately collapsed) headers let the invisible
        // header publish zero pixel widths, collapsing every column except
        // the star Title column.
        public TrackTableState FoldersRootTabTable { get; } =
            new("FoldersRootTab", new[] { "Title", "Artists", "Album", "Genres", "Year" },
                new[] { 2.4, 1.3, 1.5, 0.9, 0.8 }, new double[] { 90, 76, 84, 56, 48 });
        public TrackTableState AlbumMusicTable { get; } =
            new("AlbumMusic", StandardColumns, StandardWeights, StandardMinimums);
        public TrackTableState PlaylistDetailTable { get; } =
            new("PlaylistDetail", new[] { "Title", "Artists", "Album", "Genres", "Time" },
                new[] { 2.5, 2.2, 1.7, 1.1, 1.1 }, new double[] { 130, 110, 110, 90, 96 });
        public TrackTableState GenreDetailTable { get; } =
            new("GenreDetail", StandardColumns, StandardWeights, StandardMinimums);

        private TrackTableState[]? _trackTables;

        public IEnumerable<TrackTableState> TrackTables => _trackTables ??= new[]
        {
            SongsTable, AlbumTable, RecentPlayTable, RecentAddTable, MostPlayedTable,
            FavoritesTable, ArtistDetailTable, FolderDetailTable, FoldersRootTable, FoldersRootTabTable, AlbumMusicTable,
            PlaylistDetailTable, GenreDetailTable,
        };

        private void UpdateTrackTablesPlayingTrackId(int trackId)
        {
            foreach (var table in TrackTables)
                table.SetPlayingTrackId(trackId);
        }

        /// <summary>Animatable proxy for the sidebar's vertical offset: the
        /// animation writes here, and the callback scrolls the real
        /// ScrollViewer (whose VerticalOffset is read-only).</summary>
        public static readonly DependencyProperty SidebarScrollOffsetProperty = DependencyProperty.Register(
            nameof(SidebarScrollOffset), typeof(double), typeof(MainWindow),
            new PropertyMetadata(0d, (d, e) => ((MainWindow)d).OnSidebarScrollOffsetChanged((double)e.NewValue)));

        public double SidebarScrollOffset
        {
            get => (double)GetValue(SidebarScrollOffsetProperty);
            set => SetValue(SidebarScrollOffsetProperty, value);
        }

        private void OnSidebarScrollOffsetChanged(double value)
        {
            if (!_sidebarAutoScrollInProgress || SidebarNavScrollViewer is null) return;
            SidebarNavScrollViewer.ScrollToVerticalOffset(value);
        }

        internal void ClearColumnSelection()
        {
            foreach (var table in TrackTables)
                table.ClearSelection();
        }

        private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                if (VisualTreeHelper.GetChild(parent, i) is T typed) return typed;
                if (FindVisualChild<T>(VisualTreeHelper.GetChild(parent, i)) is T nested) return nested;
            }
            return null;
        }

        private static bool IsInsideColumnHeader(object? source)
        {
            for (DependencyObject? node = source as DependencyObject; node is not null;)
            {
                if (node is Thumb || node is TrackTableHeader) return true;
                node = VisualTreeHelper.GetParent(node) ?? (node as FrameworkElement)?.Parent;
            }
            return false;
        }

        private static bool IsInsideElement(object? source, DependencyObject? root)
        {
            if (root == null) return false;
            for (DependencyObject? node = source as DependencyObject; node is not null;)
            {
                if (ReferenceEquals(node, root)) return true;
                node = VisualTreeHelper.GetParent(node) ?? (node as FrameworkElement)?.Parent;
            }
            return false;
        }

        private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            // Stale-flag hygiene: a fresh press clears any unconsumed dismiss
            // flag from a previous cycle (Closed handlers re-set it later in
            // this same press sequence when applicable). The flyout toggle
            // itself is handled by ActionFlyout_PreviewMouseLeftButtonDown.
            if (e.ChangedButton == MouseButton.Left)
                _suppressContextMenuReopen = null;
            if (AddToPlaylistPopup.IsOpen && !_isClosingPlaylistPopup
                && !IsInsideElement(e.OriginalSource, AddToPlaylistPopupCard)
                && !IsInsideElement(e.OriginalSource, AddToPlaylistSelector))
                BeginClosePlaylistPopup();
            if (_columnsMenu is { IsOpen: true } && !_isClosingColumnsPopup
                && !IsInsideElement(e.OriginalSource, _columnsMenuCard)
                && !IsInsideElement(e.OriginalSource, _columnsMenuHeader?.ColumnsButton))
                BeginCloseColumnsPopup();
            if (!IsInsideColumnHeader(e.OriginalSource)) ClearColumnSelection();
        }

        private Popup? _columnsMenu;
        private Border? _columnsMenuCard;
        private bool _isClosingColumnsPopup;
        private DateTime _columnsMenuLastClosedUtc = DateTime.MinValue;
        private TrackTableState? _columnsMenuTable;
        private TrackTableHeader? _columnsMenuHeader;

        private void TableHeader_ColumnsMenuRequested(object? sender, EventArgs e)
        {
            if (sender is not TrackTableHeader header || header.Table is not { } table) return;

            var anchorButton = (FrameworkElement?)header.ColumnsButton ?? header;
            if (ReferenceEquals(anchorButton, _suppressContextMenuReopen))
            {
                _suppressContextMenuReopen = null;
                return;
            }
            _suppressContextMenuReopen = null; // different/stale trigger: never block its first click

            if (_columnsMenu is null)
            {
                _columnsMenu = new Popup
                {
                    Placement = PlacementMode.Bottom,
                    StaysOpen = true,
                    AllowsTransparency = true,
                    PopupAnimation = PopupAnimation.None,
                };
                _columnsMenu.Closed += (_, _) =>
                {
                    _columnsMenuLastClosedUtc = DateTime.UtcNow;
                    NoteMenuClosedOnAnchor(_columnsMenu.PlacementTarget as FrameworkElement);
                    _columnsMenuTable = null;
                    _columnsMenuHeader = null;
                };
            }

            if (_isClosingColumnsPopup) return;
            if (_columnsMenu.IsOpen)
            {
                BeginCloseColumnsPopup();
                return;
            }
            if ((DateTime.UtcNow - _columnsMenuLastClosedUtc).TotalMilliseconds < 180)
                return;

            _columnsMenuTable = table;
            _columnsMenuHeader = header;
            _columnsMenu.PlacementTarget = (FrameworkElement?)header.ColumnsButton ?? header;
            _columnsMenu.Child = BuildColumnsMenuContent(table);
            _columnsMenuCard = _columnsMenu.Child as Border;
            _columnsMenu.IsOpen = true;
            PlayColumnsPopupOpenAnimation();
        }


        private TransformGroup EnsureColumnsPopupTransform(Border card)
        {
            if (card.RenderTransform is TransformGroup existing) return existing;
            var group = new TransformGroup();
            group.Children.Add(new ScaleTransform(1, 1));
            group.Children.Add(new TranslateTransform(0, 0));
            card.RenderTransform = group;
            card.RenderTransformOrigin = new Point(0.5, 0);
            return group;
        }

        private void PlayColumnsPopupOpenAnimation()
        {
            if (_columnsMenuCard is not { } card) return;
            try
            {
                var group = EnsureColumnsPopupTransform(card);
                var scale = (ScaleTransform)group.Children[0];
                var translate = (TranslateTransform)group.Children[1];
                card.BeginAnimation(UIElement.OpacityProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                translate.BeginAnimation(TranslateTransform.YProperty, null);
                card.Opacity = 0;
                scale.ScaleY = 0.96;
                translate.Y = -6;
                var duration = TimeSpan.FromMilliseconds(130);
                var fade = MotionTokens.SplineAnimation(0.0, 1.0, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
                var slide = MotionTokens.SplineAnimation(-6, 0, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
                var grow = MotionTokens.SplineAnimation(0.96, 1.0, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
                Timeline.SetDesiredFrameRate(fade, 120);
                Timeline.SetDesiredFrameRate(slide, 120);
                Timeline.SetDesiredFrameRate(grow, 120);
                fade.Completed += (_, _) =>
                {
                    card.BeginAnimation(UIElement.OpacityProperty, null);
                    card.Opacity = 1;
                    scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    scale.ScaleY = 1;
                    translate.BeginAnimation(TranslateTransform.YProperty, null);
                    translate.Y = 0;
                };
                card.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
                translate.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow, HandoffBehavior.SnapshotAndReplace);
            }
            catch { }
        }

        private void BeginCloseColumnsPopup()
        {
            if (_columnsMenu is not { IsOpen: true } || _isClosingColumnsPopup) return;
            if (_columnsMenuCard is not { } card) { _columnsMenu.IsOpen = false; return; }
            _isClosingColumnsPopup = true;
            try
            {
                var group = EnsureColumnsPopupTransform(card);
                var scale = (ScaleTransform)group.Children[0];
                var translate = (TranslateTransform)group.Children[1];
                var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
                var duration = TimeSpan.FromMilliseconds(130);
                var fade = new DoubleAnimation(card.Opacity, 0.0, duration) { EasingFunction = easeIn };
                var slide = new DoubleAnimation(translate.Y, -6, duration) { EasingFunction = easeIn };
                var shrink = new DoubleAnimation(scale.ScaleY, 0.96, duration) { EasingFunction = easeIn };
                Timeline.SetDesiredFrameRate(fade, 120);
                fade.Completed += (_, _) =>
                {
                    _columnsMenu.IsOpen = false;
                    _isClosingColumnsPopup = false;
                    _columnsMenuLastClosedUtc = DateTime.UtcNow;
                    card.BeginAnimation(UIElement.OpacityProperty, null);
                    card.Opacity = 1;
                    scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    scale.ScaleY = 1;
                    translate.BeginAnimation(TranslateTransform.YProperty, null);
                    translate.Y = 0;
                };
                card.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
                translate.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink, HandoffBehavior.SnapshotAndReplace);
            }
            catch
            {
                _columnsMenu.IsOpen = false;
                _isClosingColumnsPopup = false;
                _columnsMenuLastClosedUtc = DateTime.UtcNow;
            }
        }

        private Border BuildColumnsMenuContent(TrackTableState table)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock
            {
                Text = "Columns",
                Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(10, 2, 0, 8),
            });

            for (int i = 0; i < table.ColumnCount; i++)
            {
                int index = i;
                var box = new CheckBox
                {
                    Content = table.Labels[i],
                    Foreground = new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)),
                    FontSize = 13,
                    Height = 36,
                    Cursor = Cursors.Hand,
                    IsChecked = !table.IsHidden(i),
                    Margin = new Thickness(0),
                    Padding = new Thickness(0),
                    Template = BuildColumnsCheckBoxTemplate(),
                };
                box.Checked += (_, _) =>
                {
                    _columnsMenuHeader?.UpdateTableViewportWidth();
                    table.ShowColumn(index);
                    SyncColumnsMenuChecks(table);
                    if (!table.HasHiddenColumns) BeginCloseColumnsPopup();
                };
                box.Unchecked += (_, _) =>
                {
                    _columnsMenuHeader?.UpdateTableViewportWidth();
                    table.HideColumn(index);
                    SyncColumnsMenuChecks(table);
                };
                panel.Children.Add(box);
            }

            panel.Children.Add(new System.Windows.Shapes.Rectangle
            {
                Height = 1,
                Margin = new Thickness(6, 8, 6, 6),
                Fill = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)),
            });

            var restore = new Button
            {
                Content = "Restore all",
                Foreground = new SolidColorBrush(Color.FromArgb(0xB4, 0xFF, 0xFF, 0xFF)),
                FontSize = 12,
                Height = 28,
                Margin = new Thickness(6, 6, 6, 2),
                Cursor = Cursors.Hand,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Template = BuildRestoreButtonTemplate(),
            };
            restore.Click += (_, _) =>
            {
                _columnsMenuHeader?.UpdateTableViewportWidth();
                table.RestoreAll();
                SyncColumnsMenuChecks(table);
                if (!table.HasHiddenColumns) BeginCloseColumnsPopup();
            };
            panel.Children.Add(restore);

            RefreshColumnsMenuDisabledState(panel, table);

            return new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xFF, 0x1E, 0x22, 0x2B)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(6, 8, 6, 8),
                MinWidth = 184,
                Child = panel,
            };
        }

        private void SyncColumnsMenuChecks(TrackTableState table)
        {
            if (_columnsMenu?.Child is not Border { Child: StackPanel panel }) return;
            int child = 1;
            for (int i = 0; i < table.ColumnCount && child < panel.Children.Count; i++, child++)
                if (panel.Children[child] is CheckBox box)
                    box.IsChecked = !table.IsHidden(i);
            RefreshColumnsMenuDisabledState(panel, table);
        }

        private static void RefreshColumnsMenuDisabledState(StackPanel panel, TrackTableState table)
        {
            bool onlyOneVisible = table.VisibleColumnCount <= 1;
            int index = 0;
            foreach (var child in panel.Children.OfType<CheckBox>())
            {
                bool lastVisible = onlyOneVisible && index < table.ColumnCount && !table.IsHidden(index);
                child.IsEnabled = !lastVisible;
                child.Opacity = lastVisible ? 0.55 : 1.0;
                ToolTipService.SetToolTip(child, lastVisible ? "At least one column must remain visible" : null);
                index++;
            }
        }

        private static ControlTemplate BuildColumnsCheckBoxTemplate()
        {
            var template = new ControlTemplate(typeof(CheckBox));

            var row = new FrameworkElementFactory(typeof(Border), "Row");
            row.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            row.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            row.SetValue(Border.PaddingProperty, new Thickness(8, 0, 8, 0));

            var grid = new FrameworkElementFactory(typeof(Grid));
            var col0 = new FrameworkElementFactory(typeof(ColumnDefinition));
            col0.SetValue(ColumnDefinition.WidthProperty, new GridLength(26));
            var col1 = new FrameworkElementFactory(typeof(ColumnDefinition));
            col1.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
            grid.AppendChild(col0);
            grid.AppendChild(col1);

            var box = new FrameworkElementFactory(typeof(Border), "Box");
            box.SetValue(Border.WidthProperty, 16.0);
            box.SetValue(Border.HeightProperty, 16.0);
            box.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
            box.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            box.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)));
            box.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            box.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            box.SetValue(Grid.ColumnProperty, 0);

            var tick = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path), "Tick");
            tick.SetValue(System.Windows.Shapes.Path.DataProperty, Application.Current?.TryFindResource("Icon.Check") as Geometry);
            tick.SetValue(System.Windows.Shapes.Path.FillProperty, new SolidColorBrush(Color.FromArgb(0xFF, 0x15, 0x18, 0x1F)));
            tick.SetValue(System.Windows.Shapes.Path.StretchProperty, Stretch.Uniform);
            tick.SetValue(System.Windows.Shapes.Path.WidthProperty, 9.0);
            tick.SetValue(System.Windows.Shapes.Path.HeightProperty, 9.0);
            tick.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            tick.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            tick.SetValue(UIElement.OpacityProperty, 0.0);
            box.AppendChild(tick);

            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            presenter.SetValue(Grid.ColumnProperty, 1);

            grid.AppendChild(box);
            grid.AppendChild(presenter);
            row.AppendChild(grid);
            template.VisualTree = row;

            var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.55, "Row"));

            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)), "Row"));
            template.Triggers.Add(disabled);

            var checkedTrigger = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
            checkedTrigger.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0xE6, 0xEA, 0xF2, 0xFF)), "Box"));
            checkedTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(0xE6, 0xEA, 0xF2, 0xFF)), "Box"));
            checkedTrigger.Setters.Add(new Setter(UIElement.OpacityProperty, 1.0, "Tick"));

            template.Triggers.Add(hover);
            template.Triggers.Add(checkedTrigger);
            template.Seal();
            return template;
        }

        private static ControlTemplate BuildRestoreButtonTemplate()
        {
            var template = new ControlTemplate(typeof(Button));
            var border = new FrameworkElementFactory(typeof(Border), "Bd");
            border.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(presenter);
            template.VisualTree = border;

            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)), "Bd"));
            template.Triggers.Add(hover);
            template.Seal();
            return template;
        }
    }
}
