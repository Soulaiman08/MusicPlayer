using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Microsoft.Graphics.Canvas;

namespace MusicPlayer.WinUI.Appearance;

/// <summary>Applies surface-aware track and thumb colors to a native WinUI Slider.</summary>
internal static class AdaptiveSliderContrast
{
    public static double EstimateLuminance(CanvasBitmap bitmap)
    {
        var size = bitmap.SizeInPixels;
        int width = (int)size.Width;
        int height = (int)size.Height;
        if (width <= 0 || height <= 0) return 0.58;

        byte[] pixels = bitmap.GetPixelBytes();
        int stepX = Math.Max(1, width / 24);
        int stepY = Math.Max(1, height / 24);
        double total = 0;
        int count = 0;
        for (int y = stepY / 2; y < height; y += stepY)
        for (int x = stepX / 2; x < width; x += stepX)
        {
            int offset = (y * width + x) * 4;
            double b = Linearize(pixels[offset] / 255d);
            double g = Linearize(pixels[offset + 1] / 255d);
            double r = Linearize(pixels[offset + 2] / 255d);
            total += 0.2126 * r + 0.7152 * g + 0.0722 * b;
            count++;
        }

        return count == 0 ? 0.58 : total / count;
    }

    public static void Apply(Slider slider, double backdropLuminance, double dimAlpha, double blur, string accent = "#FF38BDF8")
    {
        double effectiveLuminance = Math.Clamp(backdropLuminance, 0, 1)
            * (1 - Math.Clamp(dimAlpha, 0, 1) * 0.55)
            * (1 - Math.Clamp(blur, 0, 50) / 50 * 0.08);
        bool useDarkTrack = effectiveLuminance >= 0.54;

        Set(slider, "SliderTrackFill", useDarkTrack ? "#660F172A" : "#4DFFFFFF");
        Set(slider, "SliderTrackFillPointerOver", useDarkTrack ? "#801E293B" : "#66FFFFFF");
        Set(slider, "SliderTrackFillPressed", useDarkTrack ? "#801E293B" : "#66FFFFFF");
        Set(slider, "SliderTrackValueFill", accent);
        Set(slider, "SliderTrackValueFillPointerOver", accent);
        Set(slider, "SliderTrackValueFillPressed", accent);
        Set(slider, "SliderThumbBackground", "#FFF8FAFC");
        Set(slider, "SliderThumbBackgroundPointerOver", "#FFFFFFFF");
        Set(slider, "SliderThumbBackgroundPressed", "#FFFFFFFF");
        Set(slider, "SliderOuterThumbBackground", "#26FFFFFF");
        Set(slider, "SliderOuterThumbBackgroundPointerOver", "#4038BDF8");
        Set(slider, "SliderOuterThumbBackgroundPressed", "#5938BDF8");
        Set(slider, "SliderThumbBorderBrush", "#00FFFFFF");
        Set(slider, "SliderThumbBorderBrushPointerOver", "#00FFFFFF");
        Set(slider, "SliderThumbBorderBrushPressed", "#00FFFFFF");
    }

    private static void Set(Slider slider, string key, string hex)
    {
        // Keep the application defaults current for sliders created later, while the
        // per-control value preserves contrast when a particular surface differs.
        var brush = new SolidColorBrush(Parse(hex));
        Application.Current.Resources[key] = brush;
        slider.Resources[key] = brush;
    }

    private static Color Parse(string value)
    {
        var hex = value.TrimStart('#');
        byte a = Convert.ToByte(hex[..2], 16);
        byte r = Convert.ToByte(hex[2..4], 16);
        byte g = Convert.ToByte(hex[4..6], 16);
        byte b = Convert.ToByte(hex[6..8], 16);
        return Color.FromArgb(a, r, g, b);
    }

    private static double Linearize(double channel)
        => channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
}
