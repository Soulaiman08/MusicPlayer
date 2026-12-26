using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace MusicPlayer.WinUI.Controls;

/// <summary>Thin track-table splitter with the native horizontal-resize cursor.</summary>
public sealed class ColumnResizeHandle : Grid
{
    public ColumnResizeHandle()
    {
        Opacity = 1.0;
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        // Connected double-headed resize glyph: arrowheads joined by a crisp bar.
        var glyphFill = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
        var arrows = new Grid { Width = 14, Height = 10, HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center, VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center };
        arrows.Children.Add(new Polygon
        {
            Points = new PointCollection
            {
                new Windows.Foundation.Point(0, 5),
                new Windows.Foundation.Point(5, 0),
                new Windows.Foundation.Point(5, 10)
            },
            Fill = glyphFill
        });
        arrows.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle
        {
            Width = 4,
            Height = 1.5,
            Fill = glyphFill,
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center
        });
        arrows.Children.Add(new Polygon
        {
            Points = new PointCollection
            {
                new Windows.Foundation.Point(14, 5),
                new Windows.Foundation.Point(9, 0),
                new Windows.Foundation.Point(9, 10)
            },
            Fill = glyphFill
        });
        var pill = new Border
        {
            Width = 24,
            Height = 22,
            CornerRadius = new Microsoft.UI.Xaml.CornerRadius(11),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x26, 0x2A, 0x34)),
            Opacity = 1.0,
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x5A, 0x62, 0x75)),
            BorderThickness = new Microsoft.UI.Xaml.Thickness(1),
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center,
            Child = arrows
        };
        pill.Shadow = new ThemeShadow();
        Children.Add(pill);

        PointerEntered += (_, _) =>
        {
            pill.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x32, 0x38, 0x46));
            pill.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF));
        };
        PointerExited += (_, _) =>
        {
            pill.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x26, 0x2A, 0x34));
            pill.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x5A, 0x62, 0x75));
        };
        PointerPressed += (_, _) =>
        {
            pill.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x3B, 0x42, 0x52));
        };
        PointerReleased += (_, args) =>
        {
            var pos = args.GetCurrentPoint(this).Position;
            bool stillOver = pos.X >= 0 && pos.X <= Width && pos.Y >= 0 && pos.Y <= Height;
            pill.Background = new SolidColorBrush(stillOver
                ? Windows.UI.Color.FromArgb(0xFF, 0x32, 0x38, 0x46)
                : Windows.UI.Color.FromArgb(0xFF, 0x26, 0x2A, 0x34));
        };
    }
}
