using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MusicPlayer.Utilities;

/// <summary>Chooses slider track contrast for the glass/backdrop beneath each control.</summary>
internal static class AdaptiveSliderContrast
{
    public static double EstimateLuminance(BitmapSource? source)
    {
        if (source is null || source.PixelWidth <= 0 || source.PixelHeight <= 0) return 0.58;

        int sampleWidth = 24;
        int sampleHeight = 24;
        var scaled = new TransformedBitmap(source, new ScaleTransform(
            sampleWidth / (double)source.PixelWidth,
            sampleHeight / (double)source.PixelHeight));
        var bgra = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
        byte[] pixels = new byte[sampleWidth * sampleHeight * 4];
        bgra.CopyPixels(pixels, sampleWidth * 4, 0);

        double total = 0;
        for (int offset = 0; offset < pixels.Length; offset += 4)
        {
            double b = Linearize(pixels[offset] / 255d);
            double g = Linearize(pixels[offset + 1] / 255d);
            double r = Linearize(pixels[offset + 2] / 255d);
            total += 0.2126 * r + 0.7152 * g + 0.0722 * b;
        }
        return total / (sampleWidth * sampleHeight);
    }

    public static void Apply(Slider slider, double backdropLuminance, double dimAlpha, double blur, string accent = "#FF38BDF8")
    {
        if (!slider.Dispatcher.CheckAccess())
        {
            slider.Dispatcher.BeginInvoke(new Action(() => Apply(slider, backdropLuminance, dimAlpha, blur, accent)));
            return;
        }

        double effectiveLuminance = Math.Clamp(backdropLuminance, 0, 1)
            * (1 - Math.Clamp(dimAlpha, 0, 1) * 0.55)
            * (1 - Math.Clamp(blur, 0, 50) / 50 * 0.08);
        bool useDarkTrack = effectiveLuminance >= 0.54;
        slider.Resources["APK_SliderTrackBrush"] = Brush(useDarkTrack ? "#660F172A" : "#4DFFFFFF");
        slider.Resources["APK_SliderActiveBrush"] = Brush(accent);
        slider.Resources["APK_SliderThumbBrush"] = Brush("#FFF8FAFC");
        slider.Resources["APK_SliderThumbBorderBrush"] = Brush("#00FFFFFF");
        slider.Resources["APK_SliderHaloBrush"] = Brush("#26FFFFFF");
    }

    private static SolidColorBrush Brush(string value)
    {
        var color = (Color)ColorConverter.ConvertFromString(value);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static double Linearize(double channel)
        => channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
}
