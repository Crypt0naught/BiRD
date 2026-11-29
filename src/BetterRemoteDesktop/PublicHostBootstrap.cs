using System.Buffers.Binary;
using System.Text.Json;

namespace BetterRemoteDesktop;

// Public routing metadata only. This grants no enrollment or desktop access.
public sealed record PublicHostBootstrap(int Format, string Relay)
{
    public const string SidecarFileName = "bird-public-bootstrap.json";
    private static ReadOnlySpan<byte> Marker => "BiRD public host v1!"u8;
    private const int MaximumBytes = 4096;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public void Validate()
    {
        if (Format != 1 || Relay is not { Length: > 0 and <= 2048 } ||
            Relay != Relay.Trim() || Relay.Any(char.IsControl) ||
            !Uri.TryCreate(Relay, UriKind.Absolute, out var uri) || uri.Host.Length == 0 ||
            uri.Scheme != "wss" && !(uri.Scheme == "ws" && uri.IsLoopback) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("Use this Nest's secure relay address for public Host Only setup.");
    }

    public PublicHostBootstrap? ForInstall(bool hostAlreadyInstalled, bool privateTicketSelected) =>
        hostAlreadyInstalled || privateTicketSelected ? null : this;

    public byte[] ToJsonBytes()
    {
        Validate();
        return JsonSerializer.SerializeToUtf8Bytes(this, Json);
    }

    public void WriteSidecar(string path)
    {
        byte[] bytes = ToJsonBytes();
        string full = Path.GetFullPath(path);
        string staged = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(true);
            }
            File.Move(staged, full, overwrite: true);
        }
        finally { File.Delete(staged); }
    }

    public static PublicHostBootstrap? ReadSidecar(string executablePath)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(executablePath));
        if (string.IsNullOrEmpty(dir)) return null;
        string stem = Path.GetFileNameWithoutExtension(executablePath);
        foreach (string name in new[] { SidecarFileName, stem + ".bootstrap.json" })
        {
            string candidate = Path.Combine(dir, name);
            if (!File.Exists(candidate)) continue;
            if ((File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Public Host Only setup sidecar cannot be a symbolic link or reparse point.");
            var info = new FileInfo(candidate);
            if (info.Length is < 1 or > MaximumBytes)
                throw new InvalidDataException("Invalid public Host Only setup sidecar size.");
            byte[] bytes = File.ReadAllBytes(candidate);
            var value = JsonSerializer.Deserialize<PublicHostBootstrap>(bytes, Json)
                ?? throw new InvalidDataException("Missing public Host Only setup metadata.");
            value.Validate();
            return value;
        }
        return null;
    }

    public static PublicHostBootstrap? ReadFromExecutableOrSidecar(string executablePath)
    {
        if (ReadSidecar(executablePath) is { } sidecar) return sidecar;
        using var file = File.OpenRead(executablePath);
        return Read(file);
    }

    public static PublicHostBootstrap? Read(Stream executable)
    {
        int footerSize = sizeof(int) + Marker.Length;
        long contentLength = ExecutableOverlay.ContentLength(executable);
        if (contentLength <= footerSize) return null;
        executable.Position = contentLength - footerSize;
        Span<byte> footer = stackalloc byte[footerSize]; executable.ReadExactly(footer);
        if (!footer[sizeof(int)..].SequenceEqual(Marker)) return null;
        int length = BinaryPrimitives.ReadInt32LittleEndian(footer);
        if (length is < 1 or > MaximumBytes || contentLength <= footerSize + length)
            throw new InvalidDataException("Invalid public Host Only setup metadata.");
        executable.Position = contentLength - footerSize - length;
        byte[] bytes = new byte[length]; executable.ReadExactly(bytes);
        var value = JsonSerializer.Deserialize<PublicHostBootstrap>(bytes, Json)
            ?? throw new InvalidDataException("Missing public Host Only setup metadata.");
        value.Validate(); return value;
    }

    public void Append(Stream executable)
    {
        Validate();
        ExecutableOverlay.RequireUnsigned(executable);
        if (DeploymentEnvelope.Read(executable) is not null || Read(executable) is not null)
            throw new InvalidDataException("Use an unconfigured Host Only installer as the public template.");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(this, Json);
        executable.Seek(0, SeekOrigin.End); executable.Write(bytes);
        Span<byte> size = stackalloc byte[sizeof(int)]; BinaryPrimitives.WriteInt32LittleEndian(size, bytes.Length);
        executable.Write(size); executable.Write(Marker);
    }
}
