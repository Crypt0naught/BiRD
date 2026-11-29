using System.Buffers;

namespace BetterRemoteDesktop;

public sealed record SharedFile(string Name, long Length);

internal static class FileTransfer
{
    internal const string List = "files-list", Send = "file-upload", Receive = "file-download";
    internal const long MaximumLength = 2L * 1024 * 1024 * 1024;
    private const string TemporaryPrefix = ".brd-transfer-";

    internal static string ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200 || name != Path.GetFileName(name) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.') || name.EndsWith(' ') ||
            name.StartsWith(TemporaryPrefix, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Invalid transfer filename.");
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && stem[3] is >= '0' and <= '9' or '¹' or '²' or '³' &&
                (stem.StartsWith("COM") || stem.StartsWith("LPT"))))
            throw new ArgumentException("Invalid transfer filename.");
        return name;
    }

    internal static long ValidateLength(long length)
    {
        if (length is < 0 or > MaximumLength) throw new ArgumentException("File size must be at most 2 GiB.");
        return length;
    }

    internal static void PrepareFolder(string path, bool machine = false)
    {
        Directory.CreateDirectory(path);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The transfer folder must be a local directory.");
        Identity.ProtectDirectory(path, machine);
    }

    internal static SharedFile[] GetFiles(string root) =>
        new DirectoryInfo(root).EnumerateFiles()
            .Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0 &&
                !f.Name.StartsWith(TemporaryPrefix, StringComparison.OrdinalIgnoreCase) && f.Length <= MaximumLength)
            .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(200).Select(f => new SharedFile(f.Name, f.Length)).ToArray();

    internal static FileStream OpenDownload(string root, string name)
    {
        string file = Path.Combine(root, ValidateName(name));
        if ((File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidOperationException("Only regular files can be downloaded.");
        return File.OpenRead(file);
    }

    internal static string TemporaryPath(string directory) =>
        Path.Combine(directory, TemporaryPrefix + Guid.NewGuid().ToString("N") + ".part");

    internal static async Task CopyExactly(Stream source, Stream destination, long length, IProgress<long>? progress, CancellationToken stop)
    {
        ValidateLength(length);
        long remaining = length;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (remaining > 0)
            {
                using var read = CancellationTokenSource.CreateLinkedTokenSource(stop);
                read.CancelAfter(TimeSpan.FromSeconds(15));
                int count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), read.Token).ConfigureAwait(false);
                if (count == 0) throw new EndOfStreamException("The file transfer ended early.");
                using var write = CancellationTokenSource.CreateLinkedTokenSource(stop);
                write.CancelAfter(TimeSpan.FromSeconds(15));
                await destination.WriteAsync(buffer.AsMemory(0, count), write.Token).ConfigureAwait(false);
                remaining -= count;
                progress?.Report(length - remaining);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
