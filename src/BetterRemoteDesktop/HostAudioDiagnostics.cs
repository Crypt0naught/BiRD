using System.Text.Json;

namespace BetterRemoteDesktop;

internal sealed record AudioDiagnosticsGrant(string Account, string HostId, Uri Nest, DateTimeOffset Expires)
{
    internal const string Operation = "audio-compare-v1";
    internal const int MaximumArchiveLength = 24 * 1024 * 1024;
    private const string FileName = "audio-diagnostics.json";
    private const int MaximumMinutes = 120;

    internal static AudioDiagnosticsGrant Arm(string directory, string account, string? hostId, int minutes, DateTimeOffset now)
    {
        if (account.Length is < 3 or > 32 || !char.IsAsciiLetterOrDigit(account[0]) ||
            account.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new ArgumentException("Use the existing Nest username.");
        if (minutes is < 1 or > MaximumMinutes) throw new ArgumentException("Use a capture window of 1 to 120 minutes.");
        var endpoints = CloudTransport.ReadHostEndpoints(directory).Where(endpoint => hostId is null || endpoint.HostId == hostId).ToArray();
        if (endpoints.Length != 1) throw new ArgumentException("Select exactly one of this Host's Nest enrollments with --machine.");
        var endpoint = endpoints[0];
        var grant = new AudioDiagnosticsGrant(account, endpoint.HostId, NestProtocol.AccountUri(endpoint.Url), now.AddMinutes(minutes));
        string path = Path.Combine(directory, FileName), pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(grant, Wire.Json));
            File.Move(pending, path, overwrite: true);
        }
        finally { File.Delete(pending); }
        return grant;
    }

    internal static void Disarm(string directory) => File.Delete(Path.Combine(directory, FileName));

    internal static AudioDiagnosticsGrant? Read(string directory, DateTimeOffset now)
    {
        try
        {
            using var file = File.Open(Path.Combine(directory, FileName), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length > 4096) return null;
            var grant = JsonSerializer.Deserialize<AudioDiagnosticsGrant>(file, Wire.Json);
            return grant is not null && grant.Expires > now && grant.Expires <= now.AddMinutes(MaximumMinutes) ? grant : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal bool Allows(ControlAccount? account, string? hostId) =>
        account is not null && hostId == HostId && account.Nest == Nest && StringComparer.OrdinalIgnoreCase.Equals(account.Name, Account);
}

public sealed partial class Host
{
    private async Task ServeAudioComparison(Stream stream, Request request, ControlLease.Session viewer,
        NestControlChallenge? challenge, CancellationToken stop)
    {
        var proof = request.ControlProof;
        var now = DateTimeOffset.UtcNow;
        var account = challenge is null ? null : proof?.Verify(enrollments, challenge.Nonce, now);
        var grant = AudioDiagnosticsGrant.Read(directory, now);
        if (consoleDesktop is null || synthetic || grant?.Allows(account, proof?.HostId) != true)
        {
            await Wire.Write(stream, new Reply(false, "Audio diagnostics are not armed for this Nest account."), stop);
            return;
        }

        bool transferring = false;
        try
        {
            long generation = OnDesktop(() =>
            {
                NativeClipboard.RequireNormalDesktop();
                lock (inputGate)
                {
                    if (codexExclusions.Count != 0 && viewer.ClientKind == "codex")
                        throw new InvalidOperationException("This machine is marked Not For Codex.");
                    viewerRegistry.RecordTool(viewer, request.ToolActivity);
                    viewerRegistry.RecordActivity(viewer);
                }
                return desktopGeneration;
            });
            lock (audioGate)
            {
                if (sharedAudio is null || sharedAudio.Closed || sharedAudioDesktop != generation)
                    throw new InvalidOperationException("Keep BiRD Opus audio playing while requesting a comparison.");
            }
            await AudioComparison.UseResult(directory, async path =>
            {
                stop.ThrowIfCancellationRequested();
                if (AudioDiagnosticsGrant.Read(directory, DateTimeOffset.UtcNow) != grant)
                    throw new InvalidOperationException("The audio diagnostics grant changed or expired.");
                OnDesktop(() => { NativeClipboard.RequireNormalDesktop(); return true; }, generation);
                await using var file = File.OpenRead(path);
                if (file.Length is <= 0 or > AudioDiagnosticsGrant.MaximumArchiveLength)
                    throw new InvalidOperationException("The audio comparison archive exceeds the diagnostic limit.");
                transferring = true;
                await Wire.Write(stream, new Reply(true, Data: new { length = file.Length }), stop);
                await FileTransfer.CopyExactly(file, stream, file.Length, null, stop);
            });
        }
        catch (Exception ex) when (!transferring && ex is InvalidOperationException or TimeoutException or IOException)
        {
            string message = ex is IOException ? "Another audio capture is running or the diagnostic archive is unavailable." : ex.Message;
            await Wire.Write(stream, new Reply(false, message), stop);
        }
    }
}

public sealed partial class Remote
{
    internal async Task SaveAudioComparison(string output, NestControlProof proof, CancellationToken stop)
    {
        string path = Path.GetFullPath(output);
        if (File.Exists(path) || !Directory.Exists(Path.GetDirectoryName(path)))
            throw new ArgumentException("Choose an unused ZIP filename in an existing folder.");
        string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var reply = await Call(new Request(AudioDiagnosticsGrant.Operation, ControlProof: proof), stop);
            if (!reply.TryGetProperty("length", out var field) || !field.TryGetInt64(out long length) ||
                length is <= 0 or > AudioDiagnosticsGrant.MaximumArchiveLength)
                throw new InvalidDataException("The Host returned an invalid audio comparison size.");
            await using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await FileTransfer.CopyExactly(ssl!, file, length, null, stop);
            File.Move(pending, path);
        }
        finally { File.Delete(pending); }
    }
}
