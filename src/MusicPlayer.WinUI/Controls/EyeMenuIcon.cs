using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace MusicPlayer.WinUI.Controls;

/// <summary>
/// Eye / eye-off menu icons for Hide and Restore, built from the same Tabler
/// outlines as the Folders breadcrumb. MenuFlyoutItem.Icon only accepts an
/// IconElement (PathIcon fills, it cannot stroke), so the stroked look is
/// reconstructed with hollow filled shapes under FillRule=Nonzero: the outer
/// almond minus a reverse-wound inner almond (a thin ring), a small solid
/// pupil dot, and a same-winding diagonal slash for eye-off. Nonzero keeps
/// the slash solid where it crosses the ring (EvenOdd punched it into dots).
/// Zero font-glyph dependency.
/// </summary>
public static class EyeMenuIcon
{
    private static readonly Color NormalColor = Color.FromArgb(255, 208, 215, 229);

    public static PathIcon Create(bool off, Brush? foreground = null)
    {
        // Nonzero everywhere: hollow shapes are made by reverse-wound inner
        // rings (winding 1 - 1 = 0), while the slash only ever ADDS winding,
        // so it stays continuous across everything it crosses.
        var geometry = new PathGeometry { FillRule = FillRule.Nonzero };

        var outline = new PathFigure { StartPoint = new Point(21, 12), IsClosed = true };
        outline.Segments.Add(new BezierSegment { Point1 = new Point(18.6, 16), Point2 = new Point(15.6, 18), Point3 = new Point(12, 18) });
        outline.Segments.Add(new BezierSegment { Point1 = new Point(8.4, 18), Point2 = new Point(5.4, 16), Point3 = new Point(3, 12) });
        outline.Segments.Add(new BezierSegment { Point1 = new Point(5.4, 8), Point2 = new Point(8.4, 6), Point3 = new Point(12, 6) });
        outline.Segments.Add(new BezierSegment { Point1 = new Point(15.6, 6), Point2 = new Point(18.6, 8), Point3 = new Point(21, 12) });
        geometry.Figures.Add(outline);

        // Inner almond: the outline scaled 0.8 toward (12,12) and traversed in
        // REVERSE order, so its winding subtracts and the eye becomes a thin
        // stroked-looking ring (~1.2px at 16x16).
        var inner = new PathFigure { StartPoint = new Point(19.2, 12), IsClosed = true };
        inner.Segments.Add(new BezierSegment { Point1 = new Point(17.28, 8.8), Point2 = new Point(14.88, 7.2), Point3 = new Point(12, 7.2) });
        inner.Segments.Add(new BezierSegment { Point1 = new Point(9.12, 7.2), Point2 = new Point(6.72, 8.8), Point3 = new Point(4.8, 12) });
        inner.Segments.Add(new BezierSegment { Point1 = new Point(6.72, 15.2), Point2 = new Point(9.12, 16.8), Point3 = new Point(12, 16.8) });
        inner.Segments.Add(new BezierSegment { Point1 = new Point(14.88, 16.8), Point2 = new Point(17.28, 15.2), Point3 = new Point(19.2, 12) });
        geometry.Figures.Add(inner);

        // Small solid pupil dot (r=2, same winding as the outline).
        var pupil = new PathFigure { StartPoint = new Point(10, 12), IsClosed = true };
        pupil.Segments.Add(new ArcSegment
        {
            Point = new Point(14, 12),
            Size = new Size(2, 2),
            SweepDirection = SweepDirection.Clockwise,
            IsLargeArc = false
        });
        pupil.Segments.Add(new ArcSegment
        {
            Point = new Point(10, 12),
            Size = new Size(2, 2),
            SweepDirection = SweepDirection.Clockwise,
            IsLargeArc = false
        });
        geometry.Figures.Add(pupil);

        if (off)
        {
            // Same winding as the outline, so Nonzero fills the overlaps.
            var slash = new PathFigure { StartPoint = new Point(3.2, 4.2), IsClosed = true };
            slash.Segments.Add(new LineSegment { Point = new Point(5, 2.2) });
            slash.Segments.Add(new LineSegment { Point = new Point(20.8, 19.8) });
            slash.Segments.Add(new LineSegment { Point = new Point(19, 21.8) });
            geometry.Figures.Add(slash);
        }

        // The Tabler paths use a 24x24 coordinate box; PathIcon renders them
        // at their raw size inside its 16x16 slot, clipping the right/bottom
        // edges. Scale the geometry into 16x16 (centered 0..16 box) so both
        // the eye and the eye-off fit fully with even padding.
        const double scale = 16.0 / 24.0;
        geometry.Transform = new ScaleTransform { ScaleX = scale, ScaleY = scale };

        return new PathIcon
        {
            Data = geometry,
            Foreground = foreground ?? new SolidColorBrush(NormalColor),
            Width = 16,
            Height = 16,
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Center,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center
        };
    }
}
