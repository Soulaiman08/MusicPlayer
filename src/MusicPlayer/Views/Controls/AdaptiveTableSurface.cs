using System;
using System.Windows;
using System.Windows.Media;

namespace MusicPlayer.Views.Controls;

/// <summary>
/// Centralized adaptive table surface system driven by a single factor k.
/// k = clamp(1.0 - (alpha / 65.0), 0.0, 1.0)
/// - alpha == 0 (fully transparent wallpaper): k = 1.0 (max adaptive contrast)
/// - alpha >= 65 or non-Wallpaper theme: k = 0.0 (native look, zero extra layers)
///
/// Every formula is base + adaptive * k, where the base is the existing
/// native table look, so k = 0 reproduces today's UI exactly. Brushes are
/// published into application resources under the AdaptiveTable.* keys and
/// consumed with DynamicResource, so a single Update call resynchronizes
/// every table surface in the app.
/// </summary>
public static class AdaptiveTableSurface
{
    public const string HeaderScrimKey = "AdaptiveTable.HeaderScrimBrush";
    public const string HeaderBottomRuleKey = "AdaptiveTable.HeaderBottomRuleBrush";
    public const string HeaderColumnRuleKey = "AdaptiveTable.HeaderColumnRuleBrush";
    public const string HeaderArtworkMarkKey = "AdaptiveTable.HeaderArtworkMarkBrush";
    public const string HeaderCellHoverKey = "AdaptiveTable.HeaderCellHoverBrush";
    public const string RowDividerKey = "AdaptiveTable.RowDividerBrush";
    public const string RowColumnDividerKey = "AdaptiveTable.RowColumnDividerBrush";
    public const string OuterBorderKey = "AdaptiveTable.OuterBorderBrush";

    private static double _k;

    // Existing native table alphas (the k = 0 baseline).
    private const double BaseHeaderBottomRule = 0x0D / 255.0;
    private const double BaseHeaderColumnRule = 0x18 / 255.0;
    private const double BaseRowDivider = 0x0D / 255.0;
    private const double BaseRowColumnDivider = 0x18 / 255.0;

    public static double K => _k;
    public static bool HasAdaptiveContrast => _k > 0.0;
    public const double TableCornerRadius = 12.0;

    public static event Action? Changed;

    /// <summary>Updates k and republishes every AdaptiveTable.* brush.
    /// alpha is the wallpaper alpha (0-255); non-Wallpaper themes force k = 0.</summary>
    public static void Update(double alpha, bool isWallpaperTheme)
    {
        // alpha arrives on the stored/slider scale (0..255), NOT a percentage:
        // normalize once here. 0% -> k = 1 (full adaptive contrast for a
        // bright wallpaper), 65%+ -> k = 0 (backdrop is nearly black, behave
        // exactly like the Dark theme).
        double alphaPercent = Math.Clamp(alpha, 0.0, 255.0) / 255.0 * 100.0;
        double next = isWallpaperTheme
            ? Math.Clamp(1.0 - (alphaPercent / 65.0), 0.0, 1.0)
            : 0.0;
        bool changed = Math.Abs(next - _k) > 0.0001;
        _k = next;

        var resources = Application.Current?.Resources;
        if (resources is not null)
        {
            // Crisp-but-light target shared with WinUI: 0.20 at full k.
            resources[HeaderScrimKey] = Brush(0, 0.20 * _k);
            resources[HeaderBottomRuleKey] = Brush(BaseHeaderBottomRule + 0.18 * _k);
            resources[HeaderColumnRuleKey] = Brush(BaseHeaderColumnRule + 0.14 * _k);
            resources[HeaderArtworkMarkKey] = Brush(0x60 / 255.0 + 0.224 * _k);
            resources[HeaderCellHoverKey] = Brush(0x0F / 255.0 + 0.08 * _k);
            resources[RowDividerKey] = Brush(BaseRowDivider + 0.10 * _k);
            resources[RowColumnDividerKey] = Brush(BaseRowColumnDivider + 0.10 * _k);
            resources[OuterBorderKey] = Brush(0.18 * _k);
        }
        if (changed) Changed?.Invoke();
    }

    private static SolidColorBrush Brush(double whiteAlpha, double darkAlpha = 0.0)
    {
        byte w = (byte)Math.Round(Math.Clamp(whiteAlpha, 0.0, 1.0) * 255);
        byte d = (byte)Math.Round(Math.Clamp(darkAlpha, 0.0, 1.0) * 255);
        var brush = d > 0
            ? new SolidColorBrush(Color.FromArgb(d, 0, 0, 0))
            : new SolidColorBrush(Color.FromArgb(w, 255, 255, 255));
        brush.Freeze();
        return brush;
    }
}
