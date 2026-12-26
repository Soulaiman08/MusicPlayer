using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Dispatching;
using MusicPlayer.Database;
using MusicPlayer.Utilities;
using MusicPlayer.WinUI.Platform;

namespace MusicPlayer.WinUI.Appearance;

public sealed record ThemePalette(string Name, string Background, string Surface, string Toolbar, string Accent, string Selection, string Text, string Muted)
{
    public static IReadOnlyList<ThemePalette> All { get; } = new ThemePalette[]
    {
        new("Dark", "#FF1D2026", "#FF242831", "#FF16213E", "#FF4995F3", "#FFFFCF4D", "#FFFFFFFF", "#B3FFFFFF"),
        new("Light", "#FFFFFFFF", "#FFE8E8E8", "#FFDEE2E6", "#FF0078D7", "#FF99CCFF", "#FF000000", "#FF666666"),
        new("Midnight Blue", "#FF1A1B2E", "#FF232436", "#FF1E1F32", "#FFBD10E0", "#FFFFF0F5", "#FFFFFFFF", "#FFB3B3E5"),
        new("Forest", "#FF1B5E20", "#FF2E7D32", "#FF283534", "#FF6BB03F", "#FFC8E6C9", "#FFFFFFFF", "#B3E0B8"),
        new("Sunset", "#FF6D001F", "#FFE53935", "#FFBF360C", "#FFFB8C00", "#FFFFF3E0", "#FFFFFFFF", "#FFD1C4E0"),
        new("Custom", "#FF1D2026", "#FF242831", "#FF16213E", "#FF4995F3", "#FFFFCF4D", "#FFFFFFFF", "#B3FFFFFF")
    };
}

public sealed class AppearanceSettings
{
    public string Theme { get; set; } = "Dark";
    public string Wallpaper { get; set; } = WallpaperCatalog.DefaultId;
    public int Blur { get; set; }
    public int Dim { get; set; } = 51;
}

public sealed record WallpaperEntry(string Id, string Category, string Name, string SourcePath, string ThumbnailPath)
{
    public Microsoft.UI.Xaml.Media.Imaging.BitmapImage? ThumbnailImage => File.Exists(ThumbnailPath) ? new(new Uri(ThumbnailPath)) : null;
}

public static class WallpaperCatalog
{
    public const string DefaultId = "builtin:Defaut/bg_005";
    public static IReadOnlyList<WallpaperEntry> All { get; } = Build();

    private static IReadOnlyList<WallpaperEntry> Build()
    {
        var rows = new List<WallpaperEntry>
        {
            Make(DefaultId, "Defaut", "Default", "bg_005.png", "bg_005.jpg")
        };
        string[] names = ["Comet over forest", "Comet over observatory", "City bridge meteors", "Milky way panorama", "Meteor shower", "Meteor over mountain", "Meteor streaks", "Milky way shooting star", "Milky way vertical", "Night landscape", "Comet over pines"];
        string[] files = ["01_gettyimages_543217268_super_resized.png", "02_gettyimages_559175997_small_resized.png", "03_gettyimages_641740218_super_resized.png", "04_gettyimages_578830122_super_resized.png", "05_gettyimages_477920536_high_resized.png", "06_gettyimages_159063292_super_resized.png", "07_gettyimages_471782677_super_resized.png", "08_gettyimages_494290908_super_resized.png", "09_gettyimages_513037171_super_resized.png", "10_gettyimages_559549785_small_resized.png", "11_gettyimages_589513190_medium_resized.png"];
        for (int i = 0; i < files.Length; i++)
            rows.Add(Make($"builtin:LIve/{i + 1:00}", "LIve", names[i], files[i], Path.ChangeExtension(files[i], ".jpg")));
        return rows;
    }

    private static WallpaperEntry Make(string id, string category, string name, string image, string thumbnail)
    {
        string folder = category == "Defaut" ? "Defaut" : "LIve";
        string thumbFolder = Path.Combine("Thumbnails", folder);
        return new(id, category, name, Path.Combine(AppContext.BaseDirectory, "Wallpaper", folder, image), Path.Combine(AppContext.BaseDirectory, "Wallpaper", thumbFolder, thumbnail));
    }

    public static WallpaperEntry? Resolve(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return All.FirstOrDefault(x => string.Equals(x.Id, value, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileName(x.SourcePath), Path.GetFileName(value), StringComparison.OrdinalIgnoreCase));
    }
}

public sealed class ThemeService
{
    public AppearanceSettings Settings { get; private set; } = new();
    private readonly DatabaseService? _database;
    private readonly DispatcherQueue _dispatcherQueue;
    public event EventHandler? Changed;

    public ThemeService()
    {
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("ThemeService must be created on the WinUI dispatcher.");
        // Keep the existing setting keys in WinUI's isolated database.
        try
        {
            WinUiAppPaths.EnsureDirectories();
            _database = new DatabaseService(WinUiAppPaths.DatabasePath, NullLogger<DatabaseService>.Instance);
            Settings.Theme = _database.GetSetting("app_theme", Settings.Theme);
            Settings.Wallpaper = _database.GetSetting("app_wallpaper", Settings.Wallpaper);
            if (int.TryParse(_database.GetSetting("app_wallpaper_blur", Settings.Blur.ToString(System.Globalization.CultureInfo.InvariantCulture)), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int blur)) Settings.Blur = blur;
            if (int.TryParse(_database.GetSetting("app_wallpaper_alpha", Settings.Dim.ToString(System.Globalization.CultureInfo.InvariantCulture)), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int dim)) Settings.Dim = dim;
        }
        catch { }
        Settings.Theme = ThemePalette.All.Any(x => x.Name == Settings.Theme) ? Settings.Theme : "Dark";
        Settings.Blur = Math.Clamp(Settings.Blur, 0, 50);
        Settings.Dim = Math.Clamp(Settings.Dim, 0, 255);
        Settings.Wallpaper = ResolveWallpaper(Settings.Wallpaper)?.Id ?? WallpaperCatalog.DefaultId;
        ApplyPalette();
    }

    public IReadOnlyList<WallpaperEntry> Wallpapers => WallpaperCatalog.All;
    public WallpaperEntry? CurrentWallpaper => ResolveWallpaper(Settings.Wallpaper);
    public static WallpaperEntry? ResolveWallpaper(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (WallpaperCatalog.Resolve(value) is { } catalogEntry) return catalogEntry;

        // Earlier builds may persist a custom: prefix; remove it before file
        // lookup. Also preserve app/pack URIs so the image processor can resolve
        // them with StorageFile instead of treating them as filesystem paths.
        string source = value.StartsWith("custom:", StringComparison.OrdinalIgnoreCase) ? value[7..] : value;
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri))
        {
            if (uri.IsFile) source = uri.LocalPath;
            else if (uri.Scheme.Equals("ms-appx", StringComparison.OrdinalIgnoreCase) || uri.Scheme.Equals("pack", StringComparison.OrdinalIgnoreCase))
                return new WallpaperEntry("custom:" + source, "Custom", Path.GetFileName(source), source, source);
        }

        string resolved = Path.IsPathRooted(source) ? source : Path.Combine(AppContext.BaseDirectory, source);
        if (!File.Exists(resolved)) return null;
        resolved = Path.GetFullPath(resolved);
        return new WallpaperEntry("custom:" + resolved, "Custom", Path.GetFileName(resolved), resolved, resolved);
    }

    public void SetTheme(string theme, bool persist = true)
    {
        if (!ThemePalette.All.Any(x => x.Name == theme)) return;
        Settings.Theme = theme;
        ApplyPalette();
        if (persist)
        {
            try { _database?.SetSetting("app_theme", theme); } catch { }
        }
        RaiseChanged();
    }

    public void SetWallpaper(string wallpaper, int blur, int dim, bool persist = true)
    {
        var entry = ResolveWallpaper(wallpaper);
        if (entry is null) return;
        Settings.Wallpaper = entry.Id.StartsWith("custom:", StringComparison.Ordinal) ? entry.SourcePath : entry.Id;
        Settings.Blur = Math.Clamp(blur, 0, 50); Settings.Dim = Math.Clamp(dim, 0, 255);
        if (persist)
        {
            try
            {
                _database?.SetSetting("app_wallpaper", Settings.Wallpaper);
                _database?.SetSetting("app_wallpaper_blur", Settings.Blur.ToString(System.Globalization.CultureInfo.InvariantCulture));
                _database?.SetSetting("app_wallpaper_alpha", Settings.Dim.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            catch { }
        }
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        if (_dispatcherQueue.HasThreadAccess)
        {
            Changed?.Invoke(this, EventArgs.Empty);
            return;
        }

        _dispatcherQueue.TryEnqueue(() => Changed?.Invoke(this, EventArgs.Empty));
    }

    public void Dispose() => _database?.Dispose();

    private void ApplyPalette()
    {
        var p = ThemePalette.All.First(x => x.Name == Settings.Theme);
        Put("WindowBackgroundBrush", p.Background); Put("PanelBackgroundBrush", p.Surface); Put("ToolbarBackgroundBrush", p.Toolbar);
        Put("TabViewButtonBackground", p.Surface);
        Put("AccentBrush", p.Accent); Put("SelectionBrush", p.Selection); Put("PrimaryTextBrush", p.Text); Put("SecondaryTextBrush", p.Muted);
        Put("CardBackgroundBrush", p.Name == "Light" ? "#CCFFFFFF" : "#1F242C38");
        PutGradient("CardBorderBrush",
            p.Name == "Light" ? "#55000000" : "#33FFFFFF",
            p.Name == "Light" ? "#12000000" : "#0DFFFFFF");
        Put("SubtleHoverBrush", p.Name == "Light" ? "#10000000" : "#1AFFFFFF");
        Put("HoverOverlayBrush", p.Name == "Light" ? "#18000000" : "#26FFFFFF");
        Put("PressedOverlayBrush", p.Name == "Light" ? "#28000000" : "#40FFFFFF");
    }

    private static void Put(string key, string hex)
    {
        var color = ParseColor(hex);
        // Keep the shared brush instance so controls that resolved StaticResource
        // during XAML load still reflect a live palette switch.
        if (Application.Current.Resources.TryGetValue(key, out object? resource) && resource is SolidColorBrush brush)
            brush.Color = color;
        else
            Application.Current.Resources[key] = new SolidColorBrush(color);
    }

    private static void PutGradient(string key, string topHex, string bottomHex)
    {
        var top = ParseColor(topHex);
        var bottom = ParseColor(bottomHex);
        if (Application.Current.Resources.TryGetValue(key, out object? resource)
            && resource is LinearGradientBrush existing
            && existing.GradientStops.Count >= 2)
        {
            existing.GradientStops[0].Color = top;
            existing.GradientStops[1].Color = bottom;
        }
        else
        {
            var gradient = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(0, 1)
            };
            gradient.GradientStops.Add(new GradientStop { Color = top, Offset = 0 });
            gradient.GradientStops.Add(new GradientStop { Color = bottom, Offset = 1 });
            Application.Current.Resources[key] = gradient;
        }
    }

    private static Windows.UI.Color ParseColor(string hex)
    {
        if (hex.Length == 7) hex = "#FF" + hex[1..];
        byte a = Convert.ToByte(hex.Substring(1, 2), 16), r = Convert.ToByte(hex.Substring(3, 2), 16), g = Convert.ToByte(hex.Substring(5, 2), 16), b = Convert.ToByte(hex.Substring(7, 2), 16);
        return ColorHelper.FromArgb(a, r, g, b);
    }
}
