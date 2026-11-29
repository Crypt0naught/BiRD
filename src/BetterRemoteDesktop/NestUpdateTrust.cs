using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;

namespace BetterRemoteDesktop;

public sealed record NestUpdateKey(string PublicKey);

public static class NestUpdateTrust
{
    private static readonly object Gate = new();
    private static string DirectoryPath => Path.Combine(Identity.DefaultDirectory, "UpdateTrust");
    private static string KeyPath(string relay) => Path.Combine(DirectoryPath,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Origin(relay)))) + ".bin");
    private static string Origin(string relay) => NestProtocol.AccountUri(relay).GetLeftPart(UriPartial.Authority);

    public static string? Read(string relay)
    {
        lock (Gate) return PrivateNestFile.Read<NestUpdateKey>(KeyPath(relay), 8192)?.PublicKey;
    }

    public static void Pin(string relay, string publicKey)
    {
        using var key = ECDsa.Create();
        byte[] encoded = Convert.FromBase64String(publicKey);
        key.ImportSubjectPublicKeyInfo(encoded, out int consumed);
        if (consumed != encoded.Length || key.KeySize != 256) throw new InvalidDataException("Invalid Nest update signing key.");
        lock (Gate)
        {
            Identity.ProtectDirectory(DirectoryPath);
            using var held = File.Open(KeyPath(relay) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var previous = Read(relay);
            if (previous is not null && previous != publicKey)
                throw new InvalidDataException("Nest's update signing key changed. Ask its administrator to verify the change before trusting updates.");
            if (previous is null) PrivateNestFile.Write(KeyPath(relay), new NestUpdateKey(publicKey), 8192);
        }
    }

    // TLS authenticates the chosen Nest during setup; update manifests never supply trust keys.
    public static async Task Bootstrap(string relay, CancellationToken ct)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 8192 };
        using var reply = await http.GetAsync(new Uri(NestProtocol.AccountUri(relay), "/download/updates/key"), ct).ConfigureAwait(false);
        if (reply.StatusCode == HttpStatusCode.NotFound) return; // Older Nest.
        reply.EnsureSuccessStatusCode();
        var key = await reply.Content.ReadFromJsonAsync<NestUpdateKey>(Wire.Json, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Nest did not return its update signing key.");
        Pin(relay, key.PublicKey);
    }
}
