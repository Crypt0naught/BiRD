using System.Text.Json;

namespace BetterRemoteDesktop.Client;

internal sealed record SavedConnection(Guid Id, string Name, Connection Endpoint)
{
    internal long? NestVersion { get; init; }
    internal bool Managed { get; init; }
}

internal sealed class ConnectionLibrary(string directory)
{
    internal string NestDirectory => directory + ".nest";
    private string HideServerTabFile => directory + ".hide-server-tab";
    internal bool ServerTabHidden => File.Exists(HideServerTabFile);

    internal void SetServerTabHidden(bool hidden)
    {
        if (hidden)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(HideServerTabFile))!);
            using var preference = File.Open(HideServerTabFile, FileMode.OpenOrCreate, FileAccess.Write);
        }
        else if (File.Exists(HideServerTabFile)) File.Delete(HideServerTabFile);
    }

    internal (List<SavedConnection> Profiles, int Skipped) Read()
    {
        if (!Directory.Exists(directory)) return ([], 0);
        Identity.ProtectDirectory(directory);
        var profiles = new List<SavedConnection>();
        int skipped = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            try
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id))
                    continue;
                using var source = File.OpenRead(file);
                var profile = JsonSerializer.Deserialize<SavedConnection>(source, Wire.Json);
                if (profile is null || profile.Id != id || string.IsNullOrWhiteSpace(profile.Name) || !IsValid(profile.Endpoint))
                    skipped++;
                else
                    profiles.Add(profile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { skipped++; }
        }
        return (profiles.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList(), skipped);
    }

    internal SavedConnection Import(Connection connection, string name)
    {
        if (!IsValid(connection)) throw new ArgumentException("The file needs a host, port, certificate fingerprint, and access token.");
        name = name.Trim();
        if (name.Length is < 1 or > 80) throw new ArgumentException("Enter a connection name between 1 and 80 characters.");
        Identity.ProtectDirectory(directory);
        var entry = new SavedConnection(Guid.NewGuid(), name, connection);
        var file = EntryPath(entry.Id);
        string pending = file + ".tmp";
        try
        {
            using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write))
                JsonSerializer.Serialize(output, entry, Wire.Json);
            File.Move(pending, file);
        }
        finally { File.Delete(pending); }
        return entry;
    }

    internal void Remove(Guid id) => File.Delete(EntryPath(id));
    internal void Update(SavedConnection profile)
    {
        if (!IsValid(profile.Endpoint)) throw new ArgumentException("Invalid connection.");
        string path = EntryPath(profile.Id), staged = path + ".tmp";
        try
        {
            File.WriteAllText(staged, JsonSerializer.Serialize(profile, Wire.Json));
            File.Move(staged, path, true);
        }
        finally { File.Delete(staged); }
    }
    private string EntryPath(Guid id) => Path.Combine(directory, id.ToString("N") + ".json");

    private static bool IsValid(Connection? connection) => connection is not null &&
        !string.IsNullOrWhiteSpace(connection.Host) && Uri.CheckHostName(connection.Host) != UriHostNameType.Unknown &&
        connection.Port is > 0 and <= 65535 && connection.Fingerprint is { Length: 64 } &&
        connection.Fingerprint.All(Uri.IsHexDigit) && !string.IsNullOrWhiteSpace(connection.Token);
}
