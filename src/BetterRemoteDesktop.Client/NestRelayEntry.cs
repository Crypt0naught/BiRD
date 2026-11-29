using System.Text.Json;

namespace BetterRemoteDesktop.Client;

internal sealed record NestRelayEntry(string Name, string Url)
{
    public override string ToString() => $"{Name}  ·  {new Uri(Url).Authority}";

    internal static NestRelayEntry FromAddress(string? name, string? address)
    {
        var settings = NestDeploymentSettings.FromAddress(name, address);
        return new(settings.Name, settings.Relay);
    }

    internal static NestRelayEntry? ReadDeployment(string directory)
    {
        try
        {
            using var stream = File.OpenRead(Path.Combine(directory, NestDeploymentSettings.ClientFileName));
            if (stream.Length > HostDeploymentProtocol.MaxBytes) return null;
            var settings = JsonSerializer.Deserialize<NestDeploymentSettings>(stream, Wire.Json);
            return settings is null ? null : FromAddress(settings.Name, settings.Relay);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return null; }
    }
}
