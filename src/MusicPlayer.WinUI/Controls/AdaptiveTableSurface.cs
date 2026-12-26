using Microsoft.UI.Xaml.Media;
using System;
using Windows.UI;

namespace MusicPlayer.WinUI.Controls
{
    /// <summary>
    /// Centralized adaptive table surface system driven by a single factor k.
    /// k = clamp(1.0 - (alpha / 65.0), 0.0, 1.0)
    /// - alpha == 0 (opaque wallpaper): k = 1.0 (max adaptive contrast)
    /// - alpha >= 65 or non-Wallpaper theme: k = 0.0 (native look, zero extra layers)
    ///
    /// Every formula is base + adaptive * k, where the base is the existing
    /// native table look, so k = 0 reproduces today's UI exactly and k = 1
    /// adds the wallpaper-contrast layers described in the design.
    /// All table surfaces (header, rows, outer frame) read from this single
    /// source so they stay in sync across the entire app.
    /// </summary>
    public static class AdaptiveTableSurface
    {
        private static double _k = 0.0;
        private static bool _isWallpaperTheme = false;

        // Existing native table alphas (the k = 0 baseline).
        private const double BaseHeaderScrim = 0x0A / 255.0;        // header background
        private const double BaseHeaderBottomRule = 0x0D / 255.0;   // header bottom edge
        private const double BaseHeaderColumnRule = 0x1C / 255.0;   // header separators
        private const double BaseRowDivider = 0x0D / 255.0;         // row bottom rule
        private const double BaseRowColumnDivider = 0x1C / 255.0;   // row column rules
        private const double BaseArtworkMark = 0x60 / 255.0;        // header artwork mark
        private const double BaseCellHover = 0x14 / 255.0;          // header cell hover
        private const double BaseHideHover = 0x2A / 255.0;          // hide button hover fill
        private const double BaseHideHoverBorder = 0x33 / 255.0;    // hide button hover border
        private const double BaseHidePressed = 0x3D / 255.0;        // hide button pressed fill
        private const double BaseHidePressedBorder = 0x44 / 255.0;  // hide button pressed border
        private const double HideGlyphAlpha = 0x99 / 255.0;         // hide glyph (fixed foreground)

        public static double K => _k;
        public static bool IsWallpaperTheme => _isWallpaperTheme;
        public static bool HasAdaptiveContrast => _k > 0.0;
        public static double TableCornerRadius => 12.0;

        public static event Action? Changed;

        /// <summary>Updates k. alpha is the wallpaper alpha (0-255); the design
        /// uses 0-65 as the meaningful range. Non-Wallpaper themes force k = 0.</summary>
        public static void Update(double alpha, bool isWallpaperTheme)
        {
            // alpha arrives on the stored/slider scale (0..255), NOT a
            // percentage: normalize once here. 0% -> k = 1 (full adaptive
            // contrast for a bright wallpaper), 65%+ -> k = 0 (backdrop is
            // nearly black, behave exactly like the Dark theme).
            double alphaPercent = Math.Clamp(alpha, 0.0, 255.0) / 255.0 * 100.0;
            double next = isWallpaperTheme
                ? Math.Clamp(1.0 - (alphaPercent / 65.0), 0.0, 1.0)
                : 0.0;
            bool changed = Math.Abs(next - _k) > 0.0001 || isWallpaperTheme != _isWallpaperTheme;
            _k = next;
            _isWallpaperTheme = isWallpaperTheme;
            if (changed) Changed?.Invoke();
        }

        public static void UpdateFromWallpaperAlpha(byte alpha, bool isWallpaperTheme)
            => Update(alpha, isWallpaperTheme);

        private static SolidColorBrush Brush(double whiteAlpha, double darkAlpha = 0.0)
        {
            byte w = (byte)Math.Round(Math.Clamp(whiteAlpha, 0.0, 1.0) * 255);
            byte d = (byte)Math.Round(Math.Clamp(darkAlpha, 0.0, 1.0) * 255);
            // Dark scrim wins when present (wallpaper mode); otherwise the
            // light hairline tint is used.
            return d > 0
                ? new SolidColorBrush(Color.FromArgb(d, 0, 0, 0))
                : new SolidColorBrush(Color.FromArgb(w, 255, 255, 255));
        }

        // ---- Header (stronger, independent) ----
        public static SolidColorBrush CreateHeaderScrimBrush()
            => _k <= 0.0
                ? Brush(BaseHeaderScrim)
                // Crisp-but-light target shared with WPF: 0.20 at full k.
                : Brush(0, 0.20 * _k);

        public static SolidColorBrush CreateHeaderBottomRuleBrush()
            => Brush(BaseHeaderBottomRule + 0.18 * _k);

        public static SolidColorBrush CreateHeaderColumnRuleBrush()
            => Brush(BaseHeaderColumnRule + 0.14 * _k);

        public static SolidColorBrush CreateHeaderArtworkMarkBrush()
            => Brush(BaseArtworkMark + 0.224 * _k); // 0.6 at k = 1

        public static SolidColorBrush CreateHeaderCellHoverBrush()
            => Brush(BaseCellHover + 0.08 * _k);

        public static SolidColorBrush CreateHeaderHideHoverBrush()
            => Brush(BaseHideHover + 0.08 * _k);

        public static SolidColorBrush CreateHeaderHideHoverBorderBrush()
            => Brush(BaseHideHoverBorder + 0.08 * _k);

        public static SolidColorBrush CreateHeaderHidePressedBrush()
            => Brush(BaseHidePressed + 0.10 * _k);

        public static SolidColorBrush CreateHeaderHidePressedBorderBrush()
            => Brush(BaseHidePressedBorder + 0.10 * _k);

        public static SolidColorBrush CreateHeaderHideGlyphBrush()
            => Brush(HideGlyphAlpha);

        // ---- Rows / files (subtle, lighter - NOT heavy glass) ----
        public static SolidColorBrush CreateRowBackingBrush()
            => Brush(0, 0.06 * _k);

        public static SolidColorBrush CreateRowInnerDividerBrush()
            => Brush(BaseRowDivider + 0.10 * _k);

        public static SolidColorBrush CreateRowColumnDividerBrush()
            => Brush(BaseRowColumnDivider + 0.10 * _k);

        public static SolidColorBrush CreateRowHoverHighlightBrush()
            => Brush(BaseCellHover + 0.12 * _k);

        // ---- Outer table frame (all 4 corners, hairline) ----
        public static SolidColorBrush CreateTableOuterBorderBrush()
            => Brush(0.18 * _k);
    }
}
