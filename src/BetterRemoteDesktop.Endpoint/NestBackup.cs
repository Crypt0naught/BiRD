using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BetterRemoteDesktop;
using Microsoft.AspNetCore.Http.Features;

namespace BetterRemoteDesktop.Endpoint;

internal sealed class NestBackup(string configPath, NestAccounts accounts)
{
    internal const string PassphraseHeader = "X-BiRD-Backup-Passphrase";
    private const int MaxBytes = 128 * 1024 * 1024;
    private const int SaltSize = 16, NonceSize = 12, TagSize = 16, Rounds = 600_000;
    private static ReadOnlySpan<byte> Magic => "BRDNBK01"u8;
    private static int HeaderSize => Magic.Length + SaltSize + NonceSize + TagSize;
    private readonly SemaphoreSlim operation = new(1);
    private sealed record Archive(EndpointConfig Endpoint, JsonElement Accounts, CollaborationSnapshot? Collaboration = null, byte[]? UpdateSigningKey = null);
    private sealed record Pending(Archive Data, string ConfigHash, string AccountsHash);

    internal async Task Run(HttpContext context, bool import)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!operation.Wait(0)) { context.Response.StatusCode = 429; return; }
        try
        {
            string phrase = ReadPassphrase(context);
            if (import)
            {
                var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = MaxBytes;
                if (context.Request.ContentLength is not (>= 64 and <= MaxBytes))
                    throw new InvalidDataException("Invalid Nest backup size.");
                byte[] encrypted = new byte[context.Request.ContentLength.Value];
                await context.Request.Body.ReadExactlyAsync(encrypted, context.RequestAborted);
                var archive = Decrypt(encrypted, phrase);
                try { Stage(archive); }
                finally { if (archive.UpdateSigningKey is { } signingKey) CryptographicOperations.ZeroMemory(signingKey); }
                context.Response.StatusCode = 202;
                return;
            }
            byte[] output = Capture(phrase);
            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength = output.Length;
            await context.Response.Body.WriteAsync(output, context.RequestAborted);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidDataException or JsonException or CryptographicException or IOException)
        {
            if (context.Response.HasStarted) return;
            context.Response.StatusCode = 400;
            string error = ex is CryptographicException ? "The passphrase or backup is invalid." :
                ex is FormatException or JsonException ? "Invalid Nest backup." : ex.Message;
            await context.Response.WriteAsJsonAsync(new NestReply(Error: error), Wire.Json, context.RequestAborted);
        }
        finally { operation.Release(); }
    }

    internal async Task<byte[]> Export(string phrase, CancellationToken ct)
    {
        if (phrase.Length is < 12 or > 128) throw new ArgumentException("Use a backup passphrase of 12–128 characters.");
        await operation.WaitAsync(ct);
        try { ct.ThrowIfCancellationRequested(); return Capture(phrase); }
        finally { operation.Release(); }
    }

    private byte[] Capture(string phrase)
    {
        string before = FileHash(configPath);
        var config = EndpointConfig.Load(configPath) with { AdminKey = "", DeploymentRequests = null };
        var saved = accounts.BackupAll();
        byte[] signingKey = new NestUpdatePublisher(Path.GetDirectoryName(configPath)!).BackupKey();
        try
        {
            var snapshot = new Archive(config, saved.Accounts, saved.Collaboration, signingKey);
            if (before != FileHash(configPath)) throw new IOException("Nest changed during backup. Try again.");
            return Encrypt(snapshot, phrase);
        }
        finally { CryptographicOperations.ZeroMemory(signingKey); }
    }

    private static string ReadPassphrase(HttpContext context)
    {
        string header = context.Request.Headers[PassphraseHeader].ToString();
        if (header.Length is < 16 or > 768) throw new ArgumentException("Use a backup passphrase of 12–128 characters.");
        byte[] bytes = Convert.FromBase64String(header);
        try
        {
            string phrase = new UTF8Encoding(false, true).GetString(bytes);
            if (phrase.Length is < 12 or > 128) throw new ArgumentException("Use a backup passphrase of 12–128 characters.");
            return phrase;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static byte[] Encrypt(Archive archive, string phrase)
    {
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(archive, Wire.Json);
        byte[] key = [];
        try
        {
            if (plain.Length + HeaderSize > MaxBytes) throw new IOException("Nest backup is too large.");
            byte[] output = new byte[HeaderSize + plain.Length];
            Magic.CopyTo(output);
            var salt = output.AsSpan(Magic.Length, SaltSize);
            var nonce = output.AsSpan(Magic.Length + SaltSize, NonceSize);
            var tag = output.AsSpan(Magic.Length + SaltSize + NonceSize, TagSize);
            RandomNumberGenerator.Fill(salt);
            RandomNumberGenerator.Fill(nonce);
            key = Rfc2898DeriveBytes.Pbkdf2(phrase, salt, Rounds, HashAlgorithmName.SHA256, 32);
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plain, output.AsSpan(HeaderSize), tag, Magic);
            return output;
        }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(key); }
    }

    private static Archive Decrypt(byte[] encrypted, string phrase)
    {
        if (encrypted.Length <= HeaderSize || !encrypted.AsSpan().StartsWith(Magic))
            throw new InvalidDataException("This file is not a supported Nest backup.");
        byte[] plain = new byte[encrypted.Length - HeaderSize];
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(phrase, encrypted.AsSpan(Magic.Length, SaltSize), Rounds, HashAlgorithmName.SHA256, 32);
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(encrypted.AsSpan(Magic.Length + SaltSize, NonceSize), encrypted.AsSpan(HeaderSize),
                encrypted.AsSpan(Magic.Length + SaltSize + NonceSize, TagSize), plain, Magic);
            var archive = JsonSerializer.Deserialize<Archive>(plain, Wire.Json)
                ?? throw new InvalidDataException("The Nest backup contains no data.");
            if (archive.Endpoint is not { Hosts: not null, Allow: not null, Deny: not null, MaxConnections: >= 16 and <= 4096 } ||
                archive.Endpoint.Hosts.Any(h => h is null || !RelayServer.ValidMachineName(h.Name) ||
                    !HostDeploymentProtocol.ValidKey(h.HostKey) || !HostDeploymentProtocol.ValidKey(h.ViewerKey)))
                throw new InvalidDataException("The Nest backup has invalid enrollments.");
            NestAccounts.ValidateBackup(archive.Accounts);
            if (archive.Collaboration is { } collab &&
                (collab.Database is null || collab.Database.Length is < 100 or > 32 * 1024 * 1024 ||
                 collab.Files is null || collab.Files.Count > 128 || collab.Files.Sum(p => (long)(p.Value?.Length ?? 0)) > 64L * 1024 * 1024))
                throw new InvalidDataException("The backup contains an invalid collaboration snapshot.");
            if (archive.UpdateSigningKey is { } signingKey)
            {
                using var signer = ECDsa.Create(); signer.ImportPkcs8PrivateKey(signingKey, out int consumed);
                if (consumed != signingKey.Length || signer.KeySize != 256) throw new InvalidDataException("The backup contains an invalid update signing identity.");
            }
            return archive;
        }
        finally { CryptographicOperations.ZeroMemory(plain); CryptographicOperations.ZeroMemory(key); }
    }

    private void Stage(Archive archive)
    {
        var (accountsPath, pendingPath, _) = Paths(configPath);
        if (File.Exists(pendingPath)) throw new InvalidDataException("Restart Nest to finish the pending import first.");
        string configHash = FileHash(configPath), accountsHash = FileHash(accountsPath);
        if (EndpointConfig.Load(configPath).Hosts.Length != 0 || accounts.HasAccounts)
            throw new InvalidDataException("Import into an empty Nest installation.");
        PrivateNestFile.Write(pendingPath, new Pending(archive, configHash, accountsHash), MaxBytes);
    }

    internal static void ApplyPending(string configPath)
    {
        var (accounts, pending, applying) = Paths(configPath);
        var restore = PrivateNestFile.Read<Pending>(pending, MaxBytes);
        if (restore is null) { File.Delete(applying); return; }
        if (!File.Exists(applying))
        {
            if (FileHash(configPath) != restore.ConfigHash || FileHash(accounts) != restore.AccountsHash)
            {
                File.Move(pending, pending + ".conflict-" + Guid.NewGuid().ToString("N"));
                return;
            }
            using var marker = File.Open(applying, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            marker.Flush(flushToDisk: true);
        }
        if (restore.Data.Collaboration is { } collaboration)
            NestCollaboration.Restore(Path.Combine(Path.GetDirectoryName(configPath)!, "Collaboration"), collaboration);
        EndpointConfig.Update(configPath, target => restore.Data.Endpoint with { AdminKey = target.AdminKey });
        NestAccounts.RestoreBackup(accounts, restore.Data.Accounts);
        if (restore.Data.UpdateSigningKey is { } signingKey)
        {
            try { new NestUpdatePublisher(Path.GetDirectoryName(configPath)!).RestoreKey(signingKey); }
            finally { CryptographicOperations.ZeroMemory(signingKey); }
        }
        File.Delete(pending);
        File.Delete(applying);
    }

    private static (string Accounts, string Pending, string Applying) Paths(string configPath)
    {
        string state = Path.GetDirectoryName(configPath)!;
        return (Path.Combine(state, "nest.bin"), Path.Combine(state, "restore-pending.bin"), Path.Combine(state, "restore-applying"));
    }

    private static string FileHash(string path)
    {
        if (!File.Exists(path)) return "";
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(file));
    }
}
