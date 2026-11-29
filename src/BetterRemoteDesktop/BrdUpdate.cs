using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed record BrdUpdateRelease(string Component, long Sequence, DateTimeOffset Expires, long Length, string Sha256);
public sealed record BrdUpdateEnvelope(byte[] Payload, byte[] Signature);
public enum BrdUpdateState { NotChecked, Disabled, NotPublished, Current, Available, CheckFailed }
public sealed record BrdUpdateStatus(BrdUpdateState State, long? Sequence = null);
public sealed record BrdUpdateProgress(string Stage, long Received = 0, long Total = 0, long Sequence = 0, string? Error = null)
{
    public int? Percent => Total > 0 ? (int)Math.Clamp(Received * 100.0 / Total, 0, 100) : null;
}

public static class BrdUpdate
{
    public const string Viewer = "viewer", Service = "service";
    public const int ManifestLimit = 8192;
    private const int MaximumPackage = 250 * 1024 * 1024;
    private static readonly Dictionary<string, string?> BuildMetadata = typeof(BrdUpdate).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Where(attribute => attribute.Key is "BrdUpdateKey" or "BrdUpdateSequence").ToDictionary(attribute => attribute.Key, attribute => attribute.Value);
    private static readonly string? PublicKey = BuildMetadata.GetValueOrDefault("BrdUpdateKey");
    public static long Sequence { get; } = long.TryParse(BuildMetadata.GetValueOrDefault("BrdUpdateSequence"), out long sequence) && sequence > 0
        ? sequence : VersionSequence(typeof(BrdUpdate).Assembly.GetName().Version ?? new Version(0, 1));
    public static bool Enabled => Sequence > 0;
    public static long VersionSequence(Version version) => checked(version.Major * 1_000_000_000_000L + version.Minor * 100_000_000L +
        Math.Max(0, version.Build) * 10_000L + Math.Max(0, version.Revision));
    private static string? TrustedKey(string relay) => !string.IsNullOrWhiteSpace(PublicKey) ? PublicKey : NestUpdateTrust.Read(relay);

    public static string Extension(string component) => component switch
    {
        Viewer => ".exe", Service => ".zip", _ => throw new ArgumentException("Unknown update component.")
    };

    public static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    public static BrdUpdateRelease VerifyManifest(byte[] bytes, string component, string publicKey, DateTimeOffset now)
    {
        if (bytes.Length > ManifestLimit) throw new InvalidDataException("The update manifest is too large.");
        var envelope = JsonSerializer.Deserialize<BrdUpdateEnvelope>(bytes, Wire.Json);
        if (envelope is not { Payload.Length: > 0, Signature.Length: 64 })
            throw new InvalidDataException("The update manifest envelope is invalid.");
        using var key = ECDsa.Create();
        byte[] encoded = Convert.FromBase64String(publicKey);
        key.ImportSubjectPublicKeyInfo(encoded, out int consumed);
        if (consumed != encoded.Length || key.KeySize != 256 || !key.VerifyData(envelope.Payload, envelope.Signature, HashAlgorithmName.SHA256))
            throw new InvalidDataException("The update manifest signature is invalid.");
        var release = JsonSerializer.Deserialize<BrdUpdateRelease>(envelope.Payload, Wire.Json);
        if (release is null || release.Component != component || release.Sequence <= 0 || release.Expires <= now ||
            release.Length is <= 0 or > MaximumPackage || !IsHash(release.Sha256))
            throw new InvalidDataException("The update manifest is expired or its release metadata is invalid.");
        return release;
    }

    public sealed record Staged(string Directory, BrdUpdateRelease Release)
    {
        public string Package => Path.Combine(Directory, "package" + Extension(Release.Component));
    }

    public static async Task<BrdUpdateStatus> CheckAvailability(string relay, string component, CancellationToken ct,
        CloudEndpoint? enrollment = null)
    {
        try
        {
            string? key = TrustedKey(relay);
            if (!Enabled || key is null) return new(BrdUpdateState.Disabled);
            var origin = UpdateOrigin(relay, component, enrollment);
            if (await ReadManifest(origin, component, enrollment, ct, key).ConfigureAwait(false) is not { } manifest)
                return new(BrdUpdateState.NotPublished);
            return manifest.Release.Sequence > Sequence
                ? new(BrdUpdateState.Available, manifest.Release.Sequence)
                : new(BrdUpdateState.Current);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or JsonException or
            CryptographicException or FormatException or ArgumentException or UnauthorizedAccessException)
        {
            return new(BrdUpdateState.CheckFailed);
        }
    }

    public static async Task<Staged?> Download(string relay, string component, string stagingRoot, long minimum, CancellationToken ct,
        CloudEndpoint? enrollment = null, Action<BrdUpdateProgress>? progress = null)
    {
        string? key = TrustedKey(relay);
        if (!Enabled || key is null) return null;
        progress?.Invoke(new("Checking"));
        Uri origin = UpdateOrigin(relay, component, enrollment);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(8));
        var token = timeout.Token;
        if (await ReadManifest(origin, component, enrollment, token, key) is not { } manifest) return null;
        var (release, bytes) = manifest;
        if (release.Sequence <= Math.Max(Sequence, minimum)) return null;

        string directory = Path.Combine(stagingRoot, "Stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var staged = new Staged(directory, release);
        try
        {
            using var package = await Get(origin, component, release.Sha256.ToUpperInvariant() + Extension(component), enrollment, token);
            package.EnsureSuccessStatusCode();
            if (package.Content.Headers.ContentLength is { } length && length != release.Length)
                throw new InvalidDataException("The update package length does not match its manifest.");
            await using (var file = new FileStream(staged.Package, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                await CopyBounded(package, file, release.Length, token,
                    received => progress?.Invoke(new("Downloading", received, release.Length, release.Sequence)));
            progress?.Invoke(new("Verifying", release.Length, release.Length, release.Sequence));
            VerifyPackage(staged.Package, release);
            await File.WriteAllBytesAsync(Path.Combine(directory, "manifest.json"), bytes, token);
            await File.WriteAllTextAsync(Path.Combine(directory, "source.json"), JsonSerializer.Serialize(relay, Wire.Json), token);
            return staged;
        }
        catch { RemoveStage(stagingRoot, directory); throw; }
    }

    private static Uri UpdateOrigin(string relay, string component, CloudEndpoint? enrollment)
    {
        _ = Extension(component);
        if (component == Service && enrollment is null) throw new ArgumentException("Service updates require a host enrollment.");
        return NestProtocol.AccountUri(enrollment?.Url ?? relay);
    }

    private static async Task<(BrdUpdateRelease Release, byte[] Bytes)?> ReadManifest(Uri origin, string component,
        CloudEndpoint? enrollment, CancellationToken ct, string key)
    {
        using var manifest = await Get(origin, component, "manifest.json", enrollment, ct).ConfigureAwait(false);
        if (manifest.StatusCode == HttpStatusCode.NotFound) return null;
        manifest.EnsureSuccessStatusCode();
        using var buffer = new MemoryStream();
        await CopyBounded(manifest, buffer, ManifestLimit, ct).ConfigureAwait(false);
        byte[] bytes = buffer.ToArray();
        return (VerifyManifest(bytes, component, key, DateTimeOffset.UtcNow), bytes);
    }

    private static async Task<HttpResponseMessage> Get(Uri origin, string component, string file, CloudEndpoint? enrollment,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, $"/download/updates/{component}/{file}"));
        if (enrollment is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", enrollment.Key);
            request.Headers.Add("X-BiRD-Host", enrollment.HostId);
        }
        return await NestLocalHttp.Send(request, ct).ConfigureAwait(false);
    }

    public static Staged Reopen(string stagingRoot, string stage, string component)
    {
        if (!Enabled || !IsStageName(stage)) throw new InvalidDataException("Unknown update staging directory.");
        string directory = Path.Combine(stagingRoot, stage);
        var info = new DirectoryInfo(directory);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The update staging directory is unavailable.");
        using var manifest = File.OpenRead(Path.Combine(directory, "manifest.json"));
        if (manifest.Length is <= 0 or > ManifestLimit) throw new InvalidDataException("The update manifest is too large.");
        byte[] bytes = new byte[manifest.Length];
        manifest.ReadExactly(bytes);
        string sourcePath = Path.Combine(directory, "source.json");
        string? key = File.Exists(sourcePath) ? TrustedKey(JsonSerializer.Deserialize<string>(File.ReadAllText(sourcePath), Wire.Json)
            ?? throw new InvalidDataException("Missing update source.")) : PublicKey;
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidDataException("This Nest's update signing key is not trusted.");
        var release = VerifyManifest(bytes, component, key, DateTimeOffset.UtcNow);
        if (release.Sequence <= Sequence) throw new InvalidDataException("An update must have a newer release sequence.");
        var staged = new Staged(directory, release);
        VerifyPackage(staged.Package, release);
        return staged;
    }

    public static void VerifyPackage(string path, BrdUpdateRelease release)
    {
        using var file = File.OpenRead(path);
        if (file.Length != release.Length || !Convert.ToHexString(SHA256.HashData(file)).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The update package does not match its signed manifest.");
    }

    public static bool Probe(string sequence) => Enabled && long.TryParse(sequence, out long expected) && expected == Sequence;

    public static Process Start(string executable, params string[] args)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable)! };
        foreach (var argument in args) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start the BiRD updater.");
    }

    public static bool IsStageName(string name) => name.StartsWith("Stage-", StringComparison.Ordinal) && Guid.TryParseExact(name[6..], "N", out _);

    public static void RemoveStage(string stagingRoot, string directory)
    {
        var info = new DirectoryInfo(directory);
        if (!info.Exists || !IsStageName(info.Name) || !string.Equals(info.Parent?.FullName, Path.GetFullPath(stagingRoot), StringComparison.OrdinalIgnoreCase) ||
            (info.Attributes & FileAttributes.ReparsePoint) != 0) return;
        try { info.Delete(recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static async Task CopyBounded(HttpResponseMessage response, Stream output, long limit, CancellationToken ct,
        Action<long>? progress = null)
    {
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[65536];
        long total = 0;
        long lastReported = -1;
        progress?.Invoke(0);
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) != 0)
        {
            total += read;
            if (total > limit) throw new InvalidDataException("The update response exceeded its expected length.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            long percent = total * 100 / limit;
            if (percent != lastReported) { progress?.Invoke(total); lastReported = percent; }
        }
    }
}
