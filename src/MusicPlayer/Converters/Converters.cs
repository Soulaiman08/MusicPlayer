using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using MusicPlayer.Library;
using MusicPlayer.Models;
using MusicPlayer.ViewModels;

namespace MusicPlayer.Converters;

// ── Slow-conversion attribution (scroll stutter forensics) ───────────────────
// Counts converter calls that took >0.5ms ON THE UI THREAD (i.e. synchronous
// image decodes stalling rendering). BurstProfiler snapshots these per render
// frame, so a dropped frame can be attributed to decode vs GC vs layout.
public static class UiSlowAttrib
{
    public static long Count;  // slow UI-thread conversions
    public static long Ms;     // their total wall ms
}

// ─────────────────────────────────────────────────────────────────────────────
// ResourceKeyToGeometryConverter
// Converts a resource-key string (e.g. "Icon.Songs") → Geometry
// This fixes the _Icon_* text regression in HomeCard and other icon elements.
// ─────────────────────────────────────────────────────────────────────────────
public class ResourceKeyToGeometryConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is string key && !string.IsNullOrEmpty(key))
        {
            try
            {
                return Application.Current?.TryFindResource(key) as Geometry;
            }
            catch { }
        }
        return null;
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// BoolToVisibilityConverter
// usage: Visibility="{Binding SomeBool, Converter={StaticResource BoolToVisibilityConverter}}"
// usage inverse: Visibility="{Binding SomeBool, Converter={StaticResource BoolToVisibilityConverter}, ConverterParameter=inverse}"
// ─────────────────────────────────────────────────────────────────────────────
public class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        var isTrue  = value is bool b && b;
        var inverse = parameter is string s && s.Equals("inverse", StringComparison.OrdinalIgnoreCase);
        return (isTrue ^ inverse) ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        var isVisible = value is Visibility v && v == Visibility.Visible;
        var inverse   = parameter is string s && s.Equals("inverse", StringComparison.OrdinalIgnoreCase);
        return isVisible ^ inverse;
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// DurationConverter — TimeSpan / long(ms) → "m:ss"
// ─────────────────────────────────────────────────────────────────────────────
public class DurationConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is TimeSpan ts)
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{ts.Minutes}:{ts.Seconds:D2}";

        if (value is long ms)
        {
            var t = TimeSpan.FromMilliseconds(ms);
            return t.TotalHours >= 1
                ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}"
                : $"{t.Minutes}:{t.Seconds:D2}";
        }
        return "0:00";
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// AlbumArtConverter — MusicTrack or string path → ImageSource?
// ─────────────────────────────────────────────────────────────────────────────
public class AlbumArtConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        using var imageProbe = AlbumArtLoader.MeasureUiImage(AlbumArtUiMetric.Converter);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            return ConvertCore(value, targetType, parameter, culture);
        }
        finally
        {
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0
                        / System.Diagnostics.Stopwatch.Frequency;
            if (ms > 0.5 && Application.Current?.Dispatcher?.CheckAccess() == true)
            {
                System.Threading.Interlocked.Increment(ref UiSlowAttrib.Count);
                System.Threading.Interlocked.Add(ref UiSlowAttrib.Ms, (long)ms);
            }
        }
    }

    private object? ConvertCore(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (MusicPlayer.Diagnostics.ScrollDiagHarness.Mode == MusicPlayer.Diagnostics.ScrollDiagHarness.DiagMode.A)
        {
            return null;
        }
        if (MusicPlayer.Diagnostics.ScrollDiagHarness.Mode == MusicPlayer.Diagnostics.ScrollDiagHarness.DiagMode.B)
        {
            MusicPlayer.Diagnostics.ScrollDiagHarness.RecordSourceUpdate();
            if (value is MusicTrack tr && AlbumArtLoader.Instance != null)
                return AlbumArtLoader.Instance.GetCachedOnly(tr.FilePath) ?? MusicPlayer.Diagnostics.ScrollDiagHarness.GetOrCreateRamFallbackBitmap();
            return MusicPlayer.Diagnostics.ScrollDiagHarness.GetOrCreateRamFallbackBitmap();
        }
        if (AlbumArtLoader.Instance == null) return null;

        var paramStr = parameter as string ?? "";
        var fullQuality   = paramStr.Equals("full",   StringComparison.OrdinalIgnoreCase);
        var largeQuality  = paramStr.Equals("large",  StringComparison.OrdinalIgnoreCase);
        var mediumQuality = paramStr.Equals("medium", StringComparison.OrdinalIgnoreCase);
        var smallQuality  = paramStr.Equals("small",  StringComparison.OrdinalIgnoreCase);

        if (fullQuality)
        {
            if (value is MusicTrack trackFull)
                return AlbumArtLoader.Instance.LoadFullAlbumArt(trackFull);
            if (value is string path && !string.IsNullOrWhiteSpace(path))
                return AlbumArtLoader.Instance.LoadFullAlbumArt(path);
        }

        if (largeQuality)
        {
            if (value is MusicTrack trackLarge)
                return AlbumArtLoader.Instance.LoadLargeAlbumArt(trackLarge);
            if (value is string pathLarge && !string.IsNullOrWhiteSpace(pathLarge))
                return AlbumArtLoader.Instance.LoadLargeAlbumArt(pathLarge);
        }

        if (mediumQuality)
        {
            if (value is MusicTrack trackMed)
                return AlbumArtLoader.Instance.LoadMediumAlbumArt(trackMed);
            if (value is string pathMed && !string.IsNullOrWhiteSpace(pathMed))
                return AlbumArtLoader.Instance.LoadMediumAlbumArt(pathMed);
        }

        if (smallQuality)
        {
            if (value is MusicTrack trackSmall)
                return AlbumArtLoader.Instance.LoadSmallAlbumArt(trackSmall);
            if (value is string pathSmall && !string.IsNullOrWhiteSpace(pathSmall))
                return AlbumArtLoader.Instance.LoadSmallAlbumArt(pathSmall);
        }

        var result = value switch
        {
            MusicTrack track => AlbumArtLoader.Instance.LoadAlbumArt(track),
            string path      => AlbumArtLoader.Instance.LoadAlbumArt(path),
            _                => AlbumArtLoader.Instance.GetDefaultAlbumArt()
        };
        if (result != null) MusicPlayer.Diagnostics.ScrollDiagHarness.RecordSourceUpdate();
        return result;
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// StringNullOrEmptyToVisibilityConverter
// Visible when string is non-empty (or inverse: visible when empty)
// ─────────────────────────────────────────────────────────────────────────────
public class StringNullOrEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        var isEmpty = string.IsNullOrWhiteSpace(value as string);
        var inverse = parameter is string s && s.Equals("inverse", StringComparison.OrdinalIgnoreCase);
        return (isEmpty ^ inverse) ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// EqualityToVisibilityConverter — Visible when value.ToString() == parameter
// usage: Visibility="{Binding CurrentView, Converter={StaticResource EqualityToVisibilityConverter}, ConverterParameter=songs}"
// ─────────────────────────────────────────────────────────────────────────────
// ReverseConcealOpacityConverter - 0.0 when the card's album key matches
// the active reverse-conceal key (destination artwork of an in-flight
// reverse hero), else 1.0. Binding-driven: evaluated before first render.
public class ReverseConcealOpacityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values == null || values.Length < 3) return 1.0;
        string key = values[2]?.ToString() ?? string.Empty;
        if (key.Length == 0) return 1.0;
        string album = values[0]?.ToString() ?? string.Empty;
        string artist = values[1]?.ToString() ?? string.Empty;
        return string.Equals(album + "\u001f" + artist, key, StringComparison.Ordinal) ? 0.0 : 1.0;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public class EqualityToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        var match = string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase);
        return match ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}
// ─────────────────────────────────────────────────────────────────────────────
// SortCriterionAllowedConverter — shows a sort option only when it applies to
// the collection that is on screen (value = "title|size|duration|…").
// ─────────────────────────────────────────────────────────────────────────────
public class SortCriterionAllowedConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        string available = value?.ToString() ?? string.Empty;
        string criterion = parameter?.ToString() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(criterion)) return Visibility.Collapsed;

        bool allowed = available
            .Split('|')
            .Any(entry => string.Equals(entry, criterion, StringComparison.OrdinalIgnoreCase));

        return allowed ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// ZeroToVisibilityConverter — Visible when int value == 0 (empty state)
// ─────────────────────────────────────────────────────────────────────────────
public class ZeroToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int i) return i == 0 ? Visibility.Visible : Visibility.Collapsed;
        return Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// BoolToBrushConverter — returns ActiveBrush when true, InactiveBrush when false
// ─────────────────────────────────────────────────────────────────────────────
public class BoolToBrushConverter : IValueConverter
{
    public Brush ActiveBrush   { get; set; } = Brushes.CornflowerBlue;
    public Brush InactiveBrush { get; set; } = Brushes.White;

    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
        => (value is bool b && b) ? ActiveBrush : InactiveBrush;

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// PlayModeToVisibilityConverter
// Visible when PlayMode.ToString() == parameter
// ─────────────────────────────────────────────────────────────────────────────
public class PlayModeToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        var match = string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase);
        return match ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// IntEqualityToBrushConverter — returns ActiveBrush when int == parameter, InactiveBrush otherwise
// ─────────────────────────────────────────────────────────────────────────────
public class IntEqualityToBrushConverter : IValueConverter
{
    private static readonly Brush DefaultActiveBrush;
    private static readonly Brush DefaultInactiveBrush;

    static IntEqualityToBrushConverter()
    {
        var ab = new SolidColorBrush(Color.FromRgb(0x49, 0x95, 0xF3));
        ab.Freeze();
        DefaultActiveBrush = ab;

        var ib = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
        ib.Freeze();
        DefaultInactiveBrush = ib;
    }

    public Brush ActiveBrush   { get; set; } = DefaultActiveBrush;
    public Brush InactiveBrush { get; set; } = DefaultInactiveBrush;

    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value != null && parameter != null && int.TryParse(value.ToString(), out var v) && int.TryParse(parameter.ToString(), out var p))
        {
            return v == p ? ActiveBrush : InactiveBrush;
        }
        return InactiveBrush;
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// EqualityToBrushConverter — returns ActiveBrush when value == parameter, InactiveBrush otherwise
// ─────────────────────────────────────────────────────────────────────────────
public class EqualityToBrushConverter : IValueConverter
{
    private static readonly Brush DefaultActiveBrush;
    private static readonly Brush DefaultInactiveBrush;

    static EqualityToBrushConverter()
    {
        var ab = new SolidColorBrush(Color.FromRgb(0xFF, 0xCF, 0x4D)); // APK Accent Yellow
        ab.Freeze();
        DefaultActiveBrush = ab;

        var ib = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)); // Subtle White
        ib.Freeze();
        DefaultInactiveBrush = ib;
    }

    public Brush ActiveBrush   { get; set; } = DefaultActiveBrush;
    public Brush InactiveBrush { get; set; } = DefaultInactiveBrush;

    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        var match = string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase);
        return match ? ActiveBrush : InactiveBrush;
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

public class PlayingTrackHighlightConverter : IMultiValueConverter
{
    private static readonly Brush ActiveBrush;
    private static readonly Brush InactiveBrush = Brushes.Transparent;

    static PlayingTrackHighlightConverter()
    {
        var brush = new SolidColorBrush(Color.FromArgb(0x35, 0x49, 0x95, 0xF3));
        brush.Freeze();
        ActiveBrush = brush;
    }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length == 2 && values[0] is int trackId && values[1] is int currentId)
            return trackId == currentId ? ActiveBrush : InactiveBrush;
        return InactiveBrush;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

public class DateAddedShortConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is long ticks && ticks != 0)
        {
            // Negative epochs are valid (files dated before 1970).
            var date = DateTimeOffset.FromUnixTimeSeconds(ticks).LocalDateTime;
            return date.ToString("MM-dd");
        }
        return string.Empty;
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// StringToFontWeightConverter — converts "Normal"/"Bold"/"Medium" to FontWeight
public class StringToFontWeightConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        var s = value?.ToString();
        return s switch
        {
            "Bold"   => FontWeights.Bold,
            "Medium" => FontWeights.Medium,
            _        => FontWeights.Normal,
        };
    }
    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// StringToBrushConverter — converts hex color string to Brush
public class StringToBrushConverter : IValueConverter
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Brush> _hexCache = new(StringComparer.OrdinalIgnoreCase);

    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is string hex && !string.IsNullOrEmpty(hex))
        {
            if (_hexCache.TryGetValue(hex, out var cached)) return cached;
            try
            {
                var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
                brush.Freeze();
                if (_hexCache.Count < 200) _hexCache[hex] = brush;
                return brush;
            }
            catch { }
        }
        return Brushes.White;
    }
    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

public class ArtistImageConverter : IValueConverter
{
    public static System.Windows.Media.ImageSource? DefaultArtistImage { get; set; }
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Windows.Media.ImageSource> HighResCache = new(StringComparer.OrdinalIgnoreCase);

    private const int HighResCacheLimit = 64;

    private static void StoreHighRes(string key, System.Windows.Media.ImageSource image)
    {
        HighResCache[key] = image;
        if (HighResCache.Count <= HighResCacheLimit) return;

        int target = HighResCacheLimit * 3 / 4;
        foreach (string candidate in HighResCache.Keys)
        {
            if (HighResCache.Count <= target) break;
            if (string.Equals(candidate, key, StringComparison.OrdinalIgnoreCase)) continue;
            HighResCache.TryRemove(candidate, out _);
        }
    }

    // Cached on the UI thread when the window's DataContext is assigned. Reading
    // Application.Current.MainWindow enforces dispatcher affinity and throws when
    // touched from a worker thread (e.g. the background hi-res prefetch in
    // ArtistRow_Click), so background callers must use this cached reference.
    public static ViewModels.MainViewModel? SharedViewModel { get; set; }

    private static ViewModels.MainViewModel? GetViewModel()
    {
        var cached = SharedViewModel;
        if (cached != null) return cached;

        var app = System.Windows.Application.Current;
        if (app?.Dispatcher?.CheckAccess() == true &&
            app.MainWindow?.DataContext is ViewModels.MainViewModel vm)
        {
            SharedViewModel = vm;
            return vm;
        }
        return null;
    }

    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            return ConvertCore(value, targetType, parameter, culture);
        }
        finally
        {
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0
                        / System.Diagnostics.Stopwatch.Frequency;
            if (ms > 0.5 && Application.Current?.Dispatcher?.CheckAccess() == true)
            {
                System.Threading.Interlocked.Increment(ref UiSlowAttrib.Count);
                System.Threading.Interlocked.Add(ref UiSlowAttrib.Ms, (long)ms);
            }
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _inFlightDecodes = new(StringComparer.OrdinalIgnoreCase);

    private object ConvertCore(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        var paramStr = parameter as string ?? "";
        // "full-null": hi-res lookup, but return null (NOT the pre-rendered
        // default bitmap) when no real artwork exists, so callers can render
        // their own identical XAML placeholder instead of a mismatched asset.
        bool nullIfMissing = paramStr.Equals("full-null", StringComparison.OrdinalIgnoreCase);

        if (value is not string artistName || string.IsNullOrWhiteSpace(artistName))
            return nullIfMissing ? null : DefaultArtistImage ?? string.Empty as object;

        bool isHighRes = nullIfMissing || paramStr.Equals("full", StringComparison.OrdinalIgnoreCase) ||
                         paramStr.Equals("detail", StringComparison.OrdinalIgnoreCase);

        if (isHighRes && HighResCache.TryGetValue(artistName, out var cachedHighRes))
            return cachedHighRes;

        var coord = ImageLoading.ImageLoadingCoordinator.Instance;
        if (coord != null)
        {
            var mem = coord.TryGetArtistImage(artistName, isHighRes);
            if (mem != null)
            {
                if (isHighRes) StoreHighRes(artistName, mem);
                return mem;
            }
        }

        if (GetViewModel() is { } vm)
        {
            if (!isHighRes && vm.ArtistImageCache.TryGetValue(artistName, out var img))
                return img;

            if (isHighRes && vm.ArtistImageCache.TryGetValue(artistName, out var fallbackImg))
                return fallbackImg;

            // Offload decode entirely from the UI thread
            if (coord != null && _inFlightDecodes.TryAdd(artistName + (isHighRes ? ":full" : ":thumb"), 1))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var priority = isHighRes ? ImageLoading.ImagePriority.Playback : ImageLoading.ImagePriority.Visible;
                        var result = await coord.LoadArtistImageAsync(artistName, isHighRes, priority).ConfigureAwait(false);
                        if (result != null)
                        {
                            if (isHighRes)
                                StoreHighRes(artistName, result);
                            else
                            {
                                vm.ArtistImageCache[artistName] = result;
                                vm.TrimArtistImageCache(artistName);
                            }

                            // Notify on UI thread
                            var disp = Application.Current?.Dispatcher;
                            if (disp != null && !disp.HasShutdownStarted)
                            {
                                _ = disp.BeginInvoke(() => vm.NotifyArtistImagesChanged(), System.Windows.Threading.DispatcherPriority.Background);
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        _inFlightDecodes.TryRemove(artistName + (isHighRes ? ":full" : ":thumb"), out _);
                    }
                });
            }
        }

        return nullIfMissing ? null : DefaultArtistImage ?? string.Empty as object;
    }
    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

public class WidthToItemSizeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double width || width < 50) return 120.0;
        double padding = 0;
        if (parameter is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p))
            padding = p;
        double available = width - padding;
        if (available < 50) return 120.0;
        int cols = Math.Max(2, (int)(available / 160));
        return available / cols - 16.0;
    }
    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

public class HalfPointConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        double d = value is double v ? v : 110;
        return new Point(d / 2, d / 2);
    }
    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

public class HalfConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
        => value is double v ? v / 2 : 55.0;
    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

/// <summary>
/// Circle-icon ratio: 0.38 x diameter (matches the Artist Detail header's
/// person-silhouette proportion ~38% of the circle) so grid cards and the
/// detail header share the exact icon-to-circle ratio during hero flights.
/// </summary>
public class CircleIconRatioConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is null || value == DependencyProperty.UnsetValue) return 0.0;
        try
        {
            double v = System.Convert.ToDouble(value, CultureInfo.InvariantCulture);
            return double.IsFinite(v) ? Math.Max(0.0, v * 0.38) : 0.0;
        }
        catch { return 0.0; }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

// ─────────────────────────────────────────────────────────────────────────────
// CircleClipConverter — square item width → one shared, frozen circular clip.
//
// The artist cards used to build their own EllipseGeometry whose Center,
// RadiusX and RadiusY were three separate AncestorType bindings: three
// visual-tree look-ups plus two converter calls per realized card, and a
// private, never-frozen geometry for every card.
//
// This converter keeps the exact same circle (a circle inscribed in the
// square item box) but produces ONE frozen geometry per distinct width, so
// every card of a panel shares a single cached clip instead of carrying its
// own mutable geometry.
// ─────────────────────────────────────────────────────────────────────────────
public class CircleClipConverter : IValueConverter
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<double, EllipseGeometry> Cache = new();

    public object? Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double width) return null;
        if (double.IsNaN(width) || double.IsInfinity(width) || width <= 0) return null;

        return Cache.GetOrAdd(width, static w =>
        {
            double r = w / 2.0;
            var geometry = new EllipseGeometry(new Point(r, r), r, r);
            geometry.Freeze();
            return geometry;
        });
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// DiameterToCornerRadiusConverter — square item width → CornerRadius(w/2).
// Lets a Border draw circular artwork purely from its rounded background
// fill (Border backgrounds are clipped to CornerRadius natively), with no
// EllipseGeometry Clip and no per-element SizeChanged clip maintenance.
public class DiameterToCornerRadiusConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double width || !double.IsFinite(width) || width <= 0)
            return new CornerRadius(0);
        return new CornerRadius(width / 2.0);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

public class WidthToColumnsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double width || width < 50) return 5;
        double padding = 0;
        if (parameter is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p))
            padding = p;
        double available = width - padding;
        if (available < 50) return 5;
        return Math.Max(2, (int)(available / 158));
    }
    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

public class ThemeCardWidthConverter : IValueConverter
{
    private const double AspectRatio = 16.0 / 9.0;
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double width || width < 100) return 200.0;
        double available = width - 32;
        int columns = Math.Max(3, (int)(available / 180));
        double cardWidth = (available / columns) - 10;
        return Math.Max(120, cardWidth);
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

public class ThemeCardHeightConverter : IValueConverter
{
    private const double AspectRatio = 16.0 / 9.0;
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double width || width < 100) return 113.0;
        double available = width - 32;
        int columns = Math.Max(3, (int)(available / 180));
        double cardWidth = (available / columns) - 10;
        cardWidth = Math.Max(120, cardWidth);
        return cardWidth / AspectRatio;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

public class ThemeColumnsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double width || width < 100) return 4;
        double available = width - 32;
        return Math.Max(3, (int)(available / 180));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// Home PLAYLISTS cards stay at their compact preferred width (215) with a fixed
// 14px gap; only when the container becomes narrower than one compact card does
// the width clamp to (containerWidth - totalGaps) / visibleCount so cards shrink
// proportionally instead of overflowing, while the 14px gap never changes.
public class CompactCardWidthConverter : IValueConverter
{
    private const double PreferredWidth = 215;
    private const double Gap = 14;

    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not double width || !double.IsFinite(width) || width < 100) return PreferredWidth;
        int visibleCount = Math.Max(1, (int)((width + Gap) / (PreferredWidth + Gap)));
        double fittedWidth = (width - (visibleCount - 1) * Gap) / visibleCount;
        return Math.Min(PreferredWidth, Math.Max(1, fittedWidth));
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// AlbumCoverArtConverter (MultiBinding: album name + window DataContext/VM)
// Resolves the ONE canonical cover for an album name (see
// DatabaseService.PickCanonicalTrack) instead of the card's own track art —
// multi-song pseudo-albums ("Unknown Album") otherwise show a different cover
// on every surface. Expects: values[0] = album name, values[1] = MainViewModel
// (whose AlbumCoverTracks is pre-warmed off the UI thread before cards publish,
// so this never touches the database). Falls back to the neutral placeholder.
// ─────────────────────────────────────────────────────────────────────────────
public class AlbumCoverArtConverter : IMultiValueConverter
{
    public object? Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        try
        {
            var loader = AlbumArtLoader.Instance;
            string? album = values.Length > 0 ? values[0] as string : null;
            MusicTrack? cover = null;
            if (!string.IsNullOrWhiteSpace(album) && values.Length > 1 &&
                values[1] is MainViewModel vm &&
                loader != null)
            {
                vm.AlbumCoverTracks.TryGetValue(album.Trim(), out cover);
            }
            if (loader == null || cover == null)
                return loader?.GetDefaultAlbumArt();
            var paramStr = parameter as string ?? "";
            if (paramStr.Equals("full", StringComparison.OrdinalIgnoreCase))
                return loader.LoadFullAlbumArt(cover);
            if (paramStr.Equals("medium", StringComparison.OrdinalIgnoreCase))
                return loader.LoadMediumAlbumArt(cover);
            return loader.LoadAlbumArt(cover);
        }
        catch { return AlbumArtLoader.Instance?.GetDefaultAlbumArt(); }
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}
public class RoundedClipConverter : IMultiValueConverter
{
    // Cache frozen RectangleGeometry instances by quantized (w, h, r) so fixed-size
    // cards/thumbnails never reallocate and resize frames hit zero-alloc on repeat/converged sizes.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int W, int H, int R), RectangleGeometry> _geomCache = new();
    private const int MaxGeomCacheEntries = 512;

    public object? Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        long probeStart = parameter is "sidebar"
            ? MusicPlayer.Diagnostics.SidebarPerfProbe.BeginClipConvert()
            : 0;
        double r = 16;
        if (parameter is "sidebar")
        {
            r = values.Length > 2 && values[2] is bool drawerOpen && drawerOpen ? 20 : 25;
        }
        else if (parameter is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p))
            r = p;

        if (values.Length >= 2)
        {
            var w = ToFinite(values[0]);
            var h = ToFinite(values[1]);
            if (w > 0 && h > 0)
            {
                int qw = (int)Math.Round(w * 2.0);
                int qh = (int)Math.Round(h * 2.0);
                int qr = (int)Math.Round(r * 2.0);
                var key = (qw, qh, qr);
                if (!_geomCache.TryGetValue(key, out var geom))
                {
                    geom = new RectangleGeometry(new Rect(0, 0, qw * 0.5, qh * 0.5), qr * 0.5, qr * 0.5);
                    geom.Freeze();
                    if (_geomCache.Count < MaxGeomCacheEntries)
                        _geomCache.TryAdd(key, geom);
                }
                MusicPlayer.Diagnostics.SidebarPerfProbe.EndClipConvert(probeStart);
                return geom;
            }
        }
        MusicPlayer.Diagnostics.SidebarPerfProbe.EndClipConvert(probeStart);
        return null;
    }

    private static double ToFinite(object? value)
    {
        if (value is double d && !double.IsNaN(d) && !double.IsInfinity(d)) return d;
        return 0;
    }
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

public class WallpaperThumbnailConverter : IValueConverter
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Windows.Media.ImageSource> _cache = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxCacheEntries = 100;

    public static System.Windows.Media.ImageSource? GetThumbnail(string thumbPath, int decodeWidth = 240)
    {
        if (string.IsNullOrWhiteSpace(thumbPath)) return null;

        // Cache key includes width: the same file serves 240px gallery thumbs and
        // the ~700px theme-editor preview — they must not collide.
        string cacheKey = thumbPath + "|" + decodeWidth;
        if (_cache.TryGetValue(cacheKey, out var cached))
            return cached;

        bool isPack = thumbPath.StartsWith("pack:", StringComparison.OrdinalIgnoreCase);
        if (!isPack && !System.IO.File.Exists(thumbPath)) return null;

        System.IO.Stream? stream = null;
        try
        {
            var bi = new System.Windows.Media.Imaging.BitmapImage();
            bi.BeginInit();
            bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bi.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreColorProfile;
            if (decodeWidth > 0)
                bi.DecodePixelWidth = decodeWidth;
            if (thumbPath.StartsWith("pack:", StringComparison.OrdinalIgnoreCase))
            {
                stream = MusicPlayer.Utilities.PackResourceLoader.GetStream(thumbPath);
                if (stream != null) bi.StreamSource = stream;
                else bi.UriSource = new Uri(thumbPath, UriKind.Absolute);
            }
            else
            {
                bi.UriSource = new Uri(thumbPath, UriKind.Absolute);
            }
            bi.EndInit();
            bi.Freeze();

            if (bi.PixelWidth <= 0 || bi.PixelHeight <= 0)
            {
                Utilities.LogHelper.LogInfo($"[WallpaperThumb] loaded but zero dimensions: {thumbPath} ({bi.PixelWidth}x{bi.PixelHeight})");
                return null;
            }

            if (_cache.Count < MaxCacheEntries)
                _cache.TryAdd(cacheKey, bi);

            Utilities.LogHelper.LogInfo($"[WallpaperThumb] OK: {thumbPath} -> {bi.PixelWidth}x{bi.PixelHeight}");
            return bi;
        }
        catch (Exception ex)
        {
            Utilities.LogHelper.LogError($"[WallpaperThumb] FAILED: {thumbPath}", ex);
            return null;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    // Non-decoding probe: lets callers decide between the synchronous fast path
    // (cached) and an off-UI slow path without paying a decode to find out.
    public static bool IsCached(string thumbPath, int decodeWidth = 240)
    {
        if (string.IsNullOrWhiteSpace(thumbPath)) return false;
        return _cache.ContainsKey(thumbPath + "|" + decodeWidth);
    }

    public static void PreloadThumbnails(System.Collections.Generic.IEnumerable<string> paths, int decodeWidth = 240)
    {
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            if (_cache.ContainsKey(path + "|" + decodeWidth)) continue;
            GetThumbnail(path, decodeWidth);
        }
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is System.Windows.Media.ImageSource img)
            return img;

        if (value is not string thumbPath || string.IsNullOrWhiteSpace(thumbPath))
            return DependencyProperty.UnsetValue;

        // Optional width override (e.g. ConverterParameter=700 for the theme-editor
        // preview); defaults to gallery thumbnail size. Kept in the cache key.
        int width = 240;
        if (parameter != null && int.TryParse(parameter.ToString(), out int parsed) && parsed > 0)
            width = parsed;

        if (_cache.TryGetValue(thumbPath + "|" + width, out var cached))
            return cached;

        var loaded = GetThumbnail(thumbPath, width);
        return loaded ?? DependencyProperty.UnsetValue;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// FallbackIfEmptyConverter — Returns fallback string (e.g. "Unknown") if value is null or empty
// ─────────────────────────────────────────────────────────────────────────────
public class FallbackIfEmptyConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        string? text = value?.ToString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return parameter?.ToString() ?? "Unknown";
        }
        return text;
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ───────────────────────────────────────────────────────────────────────────────
// InverseBoolToVisibilityConverter — Visible when false, Collapsed when true
// ─────────────────────────────────────────────────────────────────────────────
public class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
        => value is bool flag && !flag ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// YearToTextConverter — renders a track year, or a fallback when missing (0)
// ─────────────────────────────────────────────────────────────────────────────
public class YearToTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int year && year > 0)
        {
            return year.ToString(CultureInfo.InvariantCulture);
        }
        return parameter?.ToString() ?? "Unknown Year";
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// FractionOfWidthConverter — returns a fraction of the bound width, so grid
// cards keep a constant column count at any window size.
// ─────────────────────────────────────────────────────────────────────────────
public class FractionOfWidthConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        double fraction = 0.25;
        if (parameter is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var f))
        {
            fraction = f;
        }
        if (value is not double width || width < 50) return 240.0;
        return Math.Max(140.0, Math.Round((width - 32.0) * fraction, MidpointRounding.AwayFromZero));
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// ActiveBoundaryConverter — shows a resize handle only when it touches the
// column the user selected: parameter = this handle's boundary index.
// ─────────────────────────────────────────────────────────────────────────────
public class ActiveBoundaryConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not int active || active < 0) return Visibility.Collapsed;
        if (!int.TryParse(parameter?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int boundary))
        {
            return Visibility.Collapsed;
        }
        return boundary == active || boundary == active + 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// ActiveColumnConverter — visible only on the selected column: parameter = index.
// ─────────────────────────────────────────────────────────────────────────────
public class ActiveColumnConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not int active || active < 0) return Visibility.Collapsed;
        if (!int.TryParse(parameter?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
        {
            return Visibility.Collapsed;
        }
        return active == index ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// NonZeroToVisibilityConverter — Visible only when the bound count is > 0
// ─────────────────────────────────────────────────────────────────────────────
public class NonZeroToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        int count = value is int i ? i : 0;
        return count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// HiddenRowConverter — hides a table row whose id is in the list, without
// touching the track itself. values[0] = track id, values[1] = hidden ids.
// ─────────────────────────────────────────────────────────────────────────────
public class HiddenRowConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not int trackId || values[1] is not System.Collections.IEnumerable hidden)
        {
            return Visibility.Visible;
        }
        foreach (var item in hidden)
        {
            if (item is int hiddenId && hiddenId == trackId) return Visibility.Collapsed;
        }
        return Visibility.Visible;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// RightInsetConverter — turns a width into a right-only Thickness, used to keep
// the table header aligned with rows that sit inside a scrollbar.
// ─────────────────────────────────────────────────────────────────────────────
public class RightInsetConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        double width = value is double d && !double.IsNaN(d) ? Math.Max(0, d) : 0;
        return new Thickness(0, 0, width, 0);
    }

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// SettingsSectionMatchConverter — true when the bound section key equals the
// ConverterParameter key (case-insensitive). Drives settings rail highlight.
// ─────────────────────────────────────────────────────────────────────────────
public class SettingsSectionMatchConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
        => string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase);

    public object ConvertBack(object? value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// ─────────────────────────────────────────────────────────────────────────────
// SettingsCardVisibilityConverter — MultiBinding (SelectedSection, SearchText,
// CardKey): shows a settings group card when its section is selected (or All)
// and the search query matches the group's keywords. Fail-open: never hides on
// error so a converter bug can't blank the whole page.
// ─────────────────────────────────────────────────────────────────────────────
public class SettingsCardVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        try
        {
            string section = values.Length > 0 ? values[0]?.ToString() ?? "All" : "All";
            string query = values.Length > 1 ? values[1]?.ToString()?.Trim().ToLowerInvariant() ?? "" : "";
            string key = values.Length > 2 ? values[2]?.ToString() ?? "" : "";
            bool sectionOk = section.Equals("All", StringComparison.OrdinalIgnoreCase)
                || section.Equals(key, StringComparison.OrdinalIgnoreCase);
            if (!sectionOk) return Visibility.Collapsed;
            if (query.Length == 0) return Visibility.Visible;
            string keywords = key switch
            {
                "Playback" => "playback eq equalizer bass boost virtualizer virtualiser fade gapless sound audio",
                "Library" => "library hidden folders ignore short tracks files folders",
                "Lyrics" => "lyrics show text sing panel",
                "About" => "about version app music player",
                _ => "",
            };
            if (keywords.Length == 0) return Visibility.Visible;
            return keywords.Contains(query) ? Visibility.Visible : Visibility.Collapsed;
        }
        catch { return Visibility.Visible; }
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}


// ============================================================================
// ColumnHoverConverter - tint for the whole column under the pointer.
// value = the window's hovered column index (-1 when nothing is hovered),
// parameter = the index of the column this cell belongs to.
// ============================================================================
public class ColumnHoverConverter : IValueConverter
{
    private static readonly Brush Idle = System.Windows.Media.Brushes.Transparent;
    private static readonly Brush Hover = MakeHover();

    private static Brush MakeHover()
    {
        var brush = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
        brush.Freeze();
        return brush;
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not int hover || hover < 0) return Idle;
        if (!int.TryParse(parameter?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int column))
            return Idle;
        return hover == column ? Hover : Idle;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotImplementedException();
}
// ============================================================================
// ColumnHandleVisibilityConverter - decides which resize handles show for the
// selected column. A handle is anchored to a Grid column, so once a column is
// hidden its handle sits in a 0px cell and WPF clips it in half. Instead of the
// fixed "active / active+1" rule, this resolves the two *visible* boundaries
// next to the selected column.
// values[0]  = selected column index (-1 when none)
// values[1..]= the text columns' widths, in order
// parameter = the text column the handle is anchored to (its left edge)
// ============================================================================
public class ColumnHandleVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 2) return Visibility.Collapsed;
        if (!int.TryParse(parameter?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int handle))
            return Visibility.Collapsed;
        if (values[0] is not int active || active < 0) return Visibility.Collapsed;

        int count = values.Length - 1;                 // text columns only
        if (handle < 0 || handle >= count) return Visibility.Collapsed;

        bool Visible(int i)
        {
            if (i < 0 || i >= count) return false;
            return values[i + 1] is not GridLength gl || !gl.IsAbsolute || gl.Value > 0;
        }

        if (!Visible(handle)) return Visibility.Collapsed;
        if (handle == active) return Visibility.Visible;
        for (int i = active + 1; i < count; i++)
        {
            if (!Visible(i)) continue;                // skip hidden columns
            return handle == i ? Visibility.Visible : Visibility.Collapsed;
        }
        return Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

// Converts progress percentage (0-100) to scale factor (0-1) for ScaleTransform
public class ProgressToScaleConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is double d) return d / 100.0;
        if (value is int i) return i / 100.0;
        return 0.0;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotImplementedException();
}

/// <summary>
/// Bipolar (center-origin) fill height for vertical sliders: given
/// (value, minimum, maximum, half-container height) returns the pixel height
/// of the accent segment between the midpoint and the thumb - 0 at the
/// midpoint, growing upward for values above it and downward below it.
/// ConverterParameter selects the half: "Upper" (value &gt; mid) or "Lower".
/// </summary>
public class BipolarFillHeightConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        // Crash-proof: template-init MultiBinding can deliver UnsetValue/null
        // or not-yet-arranged heights; never throw, never return NaN/negative.
        if (values == null || values.Length < 4) return 0.0;
        if (!TryFinite(values[0], out double value) || !TryFinite(values[1], out double min)
            || !TryFinite(values[2], out double max) || !TryFinite(values[3], out double halfHeight))
            return 0.0;
        if (max <= min || halfHeight <= 0) return 0.0;

        double mid = (min + max) / 2.0;
        bool upper = string.Equals(parameter?.ToString(), "Upper", StringComparison.OrdinalIgnoreCase);
        double result;
        if (upper)
        {
            if (value <= mid || max <= mid) return 0.0;
            result = halfHeight * (value - mid) / (max - mid);
        }
        else
        {
            if (value >= mid || mid <= min) return 0.0;
            result = halfHeight * (mid - value) / (mid - min);
        }
        result = Math.Max(0.0, Math.Min(halfHeight, result));
        return double.IsFinite(result) ? result : 0.0;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => targetTypes.Select(_ => (object)Binding.DoNothing).ToArray();

    private static bool TryFinite(object? value, out double result)
    {
        result = 0;
        if (value is null || value == DependencyProperty.UnsetValue) return false;
        try { result = System.Convert.ToDouble(value, CultureInfo.InvariantCulture); }
        catch { return false; }
        return double.IsFinite(result);
    }
}

/// <summary>
/// EQ bipolar fill scale (render-only, never layout): inputs are
/// (Value, Minimum, Maximum) from the templated slider - NO ActualHeight -
/// plus the track total height via ConverterParameter (e.g. "140").
/// Exact thumb-center geometry with a 28px thumb (inset 14):
///   t = clamp((v-min)/(max-min)); usable = total-28; yThumb = 14+(1-t)*usable;
///   yZero = total/2; UpperScale = clamp((yZero-yThumb)/(total/2)) for v&gt;mid.
/// The rendered fill therefore stops at the exact thumb center - never past it.
/// </summary>
public class EqPositiveScaleConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
        => BipolarScale(values, parameter, upper: true);

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture)
        => targetTypes.Select(_ => (object)Binding.DoNothing).ToArray();

    internal static double BipolarScale(object[]? values, object? parameter, bool upper)
    {
        if (values == null || values.Length < 3) return 0.0;
        if (!TryEqFinite(values[0], out double v) || !TryEqFinite(values[1], out double min)
            || !TryEqFinite(values[2], out double max))
            return 0.0;
        double total = 140.0;
        if (parameter != null)
        {
            try { total = System.Convert.ToDouble(parameter, CultureInfo.InvariantCulture); } catch { total = 140.0; }
        }
        if (!double.IsFinite(total) || total <= 28.0 || max <= min) return 0.0;

        double t = Math.Clamp((v - min) / (max - min), 0.0, 1.0);
        double usable = total - 28.0;
        double yThumb = 14.0 + (1.0 - t) * usable;
        double yZero = total / 2.0;
        double half = total / 2.0;
        double scale = upper ? (yZero - yThumb) / half : (yThumb - yZero) / half;
        scale = Math.Clamp(scale, 0.0, 1.0);
        return double.IsFinite(scale) ? scale : 0.0;
    }

    internal static bool TryEqFinite(object? value, out double result)
    {
        result = 0;
        if (value is null || value == DependencyProperty.UnsetValue) return false;
        try { result = System.Convert.ToDouble(value, CultureInfo.InvariantCulture); }
        catch { return false; }
        return double.IsFinite(result);
    }
}

/// <summary>EQ bipolar fill scale (render-only): lower half, mirrored.</summary>
public class EqNegativeScaleConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
        => EqPositiveScaleConverter.BipolarScale(values, parameter, upper: false);

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture)
        => targetTypes.Select(_ => (object)Binding.DoNothing).ToArray();
}

/// <summary>Enum &lt;-&gt; integer index (e.g. ReverbPreset enum bound to ComboBox.SelectedIndex).</summary>
public class EnumToIndexConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is Enum e ? System.Convert.ToInt32(e, CultureInfo.InvariantCulture) : 0;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (targetType.IsEnum && value is int i && Enum.IsDefined(targetType, i))
            return Enum.ToObject(targetType, i);
        return Binding.DoNothing;
    }
}

/// <summary>Normalized speed/pitch mapping: slider t in [-1,1] &lt;-&gt; multiplier v in [0.5,2.0],
/// with t=0 exactly at v=1.00 (geometric midpoint). Piecewise: below center scales by 0.5, above by 1.0.</summary>
public class NormalizedSpeedPitchConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not double v || !double.IsFinite(v)) return 0.0;
        if (Math.Abs(v - 1.0) < 0.001) return 0.0;
        double t = v < 1.0 ? (v - 1.0) / 0.5 : (v - 1.0) / 1.0;
        return Math.Clamp(t, -1.0, 1.0);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not double t || !double.IsFinite(t)) return 1.0;
        if (Math.Abs(t) < 0.0001) return 1.0;
        double v = t < 0 ? 1.0 + t * 0.5 : 1.0 + t * 1.0;
        return Math.Round(Math.Clamp(v, 0.5, 2.0), 2);
    }
}

/// <summary>Horizontal bipolar fill (right of anchor): fraction of the positive half-range.</summary>
public class BipolarRightScaleConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 3 || values[0] is not double v || values[1] is not double min || values[2] is not double max
            || !double.IsFinite(v) || !double.IsFinite(min) || !double.IsFinite(max) || max <= min) return 0.0;
        double mid = (min + max) / 2.0;
        return v <= mid ? 0.0 : Math.Clamp((v - mid) / (max - mid), 0, 1);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture)
        => targetTypes.Select(_ => (object)Binding.DoNothing).ToArray();
}

/// <summary>Horizontal bipolar fill (left of anchor): fraction of the negative half-range.</summary>
public class BipolarLeftScaleConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        if (values.Length < 3 || values[0] is not double v || values[1] is not double min || values[2] is not double max
            || !double.IsFinite(v) || !double.IsFinite(min) || !double.IsFinite(max) || max <= min) return 0.0;
        double mid = (min + max) / 2.0;
        return v >= mid ? 0.0 : Math.Clamp((mid - v) / (mid - min), 0, 1);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture)
        => targetTypes.Select(_ => (object)Binding.DoNothing).ToArray();
}
