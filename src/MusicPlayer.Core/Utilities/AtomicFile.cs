using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MusicPlayer.Utilities;

/// <summary>
/// Shared AppData-style reads/writes. Readers permit concurrent replacement;
/// writers commit a unique sibling temporary file atomically.
/// </summary>
public static class AtomicFile
{
    public static string ReadAllTextShared(string path)
    {
        using var stream = OpenSharedRead(path);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    public static byte[] ReadAllBytesShared(string path)
    {
        using var stream = OpenSharedRead(path);
        using var output = new MemoryStream();
        stream.CopyTo(output);
        return output.ToArray();
    }

    public static async Task<byte[]> ReadAllBytesSharedAsync(string path, CancellationToken cancellationToken = default)
    {
        using var stream = OpenSharedRead(path);
        using var output = new MemoryStream();
        await stream.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        return output.ToArray();
    }

    public static void AtomicWriteAllText(string path, string contents)
    {
        string temp = NewTempPath(path);
        try
        {
            EnsureParentDirectory(path);
            File.WriteAllText(temp, contents, Encoding.UTF8);
            File.Move(temp, Path.GetFullPath(path), overwrite: true);
        }
        finally { TryDelete(temp); }
    }

    public static async Task AtomicWriteAllTextAsync(string path, string contents, CancellationToken cancellationToken = default)
    {
        string temp = NewTempPath(path);
        try
        {
            EnsureParentDirectory(path);
            await File.WriteAllTextAsync(temp, contents, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, Path.GetFullPath(path), overwrite: true);
        }
        finally { TryDelete(temp); }
    }

    public static void AtomicWriteAllBytes(string path, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        string temp = NewTempPath(path);
        try
        {
            EnsureParentDirectory(path);
            File.WriteAllBytes(temp, data);
            File.Move(temp, Path.GetFullPath(path), overwrite: true);
        }
        finally { TryDelete(temp); }
    }

    public static async Task AtomicWriteAllBytesAsync(string path, byte[] data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        string temp = NewTempPath(path);
        try
        {
            EnsureParentDirectory(path);
            await File.WriteAllBytesAsync(temp, data, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, Path.GetFullPath(path), overwrite: true);
        }
        finally { TryDelete(temp); }
    }

    private static FileStream OpenSharedRead(string path) => new(
        path,
        FileMode.Open,
        FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete);

    private static string NewTempPath(string path)
    {
        string fullPath = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
        return Path.Combine(directory, Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
    }

    private static void EnsureParentDirectory(string path)
    {
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
