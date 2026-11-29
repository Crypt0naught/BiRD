using System.Buffers.Binary;
using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed record DownloadBootstrap(string Origin, string Package)
{
    public const string SidecarFileName = "bird-download-bootstrap.json";
    private static ReadOnlySpan<byte> Magic => "BiRDDownload-v1!"u8;
    public string Path => Package switch
    {
        "client" => "/download/", "viewer" => "/viewer/", "host" => "/deploy/", "mcp" => "/download/mcp/",
        _ => throw new InvalidDataException("Unknown BiRD package.")
    };
    public string FileName => Package switch
    {
        "client" => "BiRD-Setup.exe", "viewer" => "brd-client.exe", "host" => "BiRD-HostOnly.exe", "mcp" => "BiRD-MCP.zip",
        _ => throw new InvalidDataException("Unknown BiRD package.")
    };
    public void Validate()
    {
        _ = Path;
        if (Origin is not { Length: > 0 and <= 2048 } || !Uri.TryCreate(Origin, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback) || uri.UserInfo.Length != 0 ||
            uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("The downloader needs its Nest's HTTPS origin.");
    }
    public byte[] ToJsonBytes()
    {
        Validate();
        return JsonSerializer.SerializeToUtf8Bytes(this, Wire.Json);
    }
    public void Append(Stream output)
    {
        Validate();
        ExecutableOverlay.RequireUnsigned(output);
        output.Seek(0, SeekOrigin.End);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(this, Wire.Json);
        output.Write(json);
        Span<byte> size = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(size, json.Length);
        output.Write(size); output.Write(Magic);
    }
    public static DownloadBootstrap? Read(string executable)
    {
        string? dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(executable));
        if (!string.IsNullOrEmpty(dir))
        {
            string sidecar = System.IO.Path.Combine(dir, SidecarFileName);
            if (File.Exists(sidecar))
            {
                if ((File.GetAttributes(sidecar) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Downloader sidecar cannot be a symbolic link or reparse point.");
                var info = new FileInfo(sidecar);
                if (info.Length is <= 0 or > 4096) throw new InvalidDataException("Invalid downloader configuration.");
                var sidecarConfig = JsonSerializer.Deserialize<DownloadBootstrap>(File.ReadAllBytes(sidecar), Wire.Json)
                    ?? throw new InvalidDataException("Missing downloader configuration.");
                sidecarConfig.Validate();
                return sidecarConfig;
            }
        }
        using var file = File.OpenRead(executable);
        long contentLength = ExecutableOverlay.ContentLength(file);
        if (contentLength < 20) return null;
        file.Position = contentLength - 20; Span<byte> footer = stackalloc byte[20]; file.ReadExactly(footer);
        if (!footer[4..].SequenceEqual(Magic)) return null;
        int length = BinaryPrimitives.ReadInt32LittleEndian(footer);
        if (length is <= 0 or > 4096 || contentLength < length + 20) throw new InvalidDataException("Invalid downloader configuration.");
        file.Position = contentLength - 20 - length; var bytes = new byte[length]; file.ReadExactly(bytes);
        var config = JsonSerializer.Deserialize<DownloadBootstrap>(bytes, Wire.Json) ?? throw new InvalidDataException("Missing downloader configuration.");
        config.Validate(); return config;
    }
}
