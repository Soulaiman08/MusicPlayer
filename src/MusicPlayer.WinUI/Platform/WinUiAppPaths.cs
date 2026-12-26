namespace MusicPlayer.WinUI.Platform;

public static class WinUiAppPaths
{
    public static string AppDataPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NOVA");

    public static string DatabasePath => Path.Combine(AppDataPath, "music.db");
    public static string SettingsPath => Path.Combine(AppDataPath, "settings.json");
    public static string LogsPath => Path.Combine(AppDataPath, "Logs");
    public static string CachePath => Path.Combine(AppDataPath, "Cache");
    public static string AlbumArtCachePath => Path.Combine(CachePath, "AlbumArt");
    public static string LyricsCachePath => Path.Combine(CachePath, "Lyrics");
    public static string ArtistImagesPath => Path.Combine(AppDataPath, "ArtistImages");

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(AppDataPath);
        Directory.CreateDirectory(LogsPath);
        Directory.CreateDirectory(CachePath);
        Directory.CreateDirectory(AlbumArtCachePath);
        Directory.CreateDirectory(LyricsCachePath);
        Directory.CreateDirectory(ArtistImagesPath);
    }

    /// <summary>Reads AppData without rejecting a concurrent atomic replace or
    /// another reader holding an ordinary read handle.</summary>
    public static string ReadAllTextShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Writes AppData via a unique temp file + atomic replace. Temp
    /// names are per-write so independent components never share a .tmp path.</summary>
    public static void AtomicWriteAllText(string path, string contents)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, contents);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }
}
