using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BetterRemoteDesktop;

// Checkpoints are private disk files, independent of the connection and host process.
internal sealed class TransferResumeStore(string root, TimeProvider? clock = null)
{
    internal static readonly TimeSpan Window = TimeSpan.FromSeconds(10);
    internal const int ChunkSize = 256 * 1024;
    private readonly TimeProvider clock = clock ?? TimeProvider.System;
    internal sealed record State(string Owner, string Mode, ClipboardOffer Offer, string Digest,
        uint Expected, DateTimeOffset Expires, uint? Completed = null, long Acknowledged = 0);
    internal static string Owner(string credential) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credential)));
    internal string Folder(string id)
    {
        if (id.Length != 64 || !id.All(char.IsAsciiHexDigit)) throw new ArgumentException("Invalid transfer identifier.");
        return Path.Combine(root, id);
    }
    internal void Prepare(bool machine)
    {
        FileTransfer.PrepareFolder(root, machine);
        Cleanup();
    }
    internal State? Find(string id, string owner)
    {
        string folder = Folder(id), metadata = Path.Combine(folder, "state.json");
        if (!File.Exists(metadata)) return null;
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 || new FileInfo(metadata).Length > 65536)
            throw new InvalidDataException("Invalid transfer checkpoint.");
        var state = JsonSerializer.Deserialize<State>(File.ReadAllText(metadata), Wire.Json)
            ?? throw new InvalidDataException("Invalid transfer checkpoint.");
        if (state.Owner != owner) throw new InvalidOperationException("This transfer belongs to another connection identity.");
        if (state.Expires <= clock.GetUtcNow()) { Delete(id); throw new InvalidOperationException("The 10-second transfer resume window expired. Copy again to retry."); }
        state.Offer.Validate();
        if (state.Completed is null && state.Mode.EndsWith("put", StringComparison.Ordinal))
        {
            using var payload = Payload(id, FileAccess.ReadWrite);
            if (state.Acknowledged < 0 || payload.Length < state.Acknowledged)
                throw new InvalidDataException("Transfer checkpoint data is incomplete.");
            // A process can stop after writing a chunk but before persisting its acknowledgement.
            if (payload.Length > state.Acknowledged) { payload.SetLength(state.Acknowledged); payload.Flush(true); }
        }
        return state;
    }
    internal State Create(string id, string owner, string mode, ClipboardOffer offer, string digest, uint expected)
    {
        offer.Validate();
        if (digest.Length != 64 || !digest.All(char.IsAsciiHexDigit)) throw new InvalidDataException("Invalid transfer digest.");
        Cleanup();
        long used = 0;
        int count = 0;
        foreach (string reservedFolder in Directory.EnumerateDirectories(root))
        {
            if ((File.GetAttributes(reservedFolder) & FileAttributes.ReparsePoint) != 0) continue;
            string metadata = Path.Combine(reservedFolder, "state.json");
            if (!File.Exists(metadata)) continue;
            if (++count >= 32 || new FileInfo(metadata).Length > 65536) throw new IOException("Transfer staging is full.");
            var reserved = JsonSerializer.Deserialize<State>(File.ReadAllText(metadata), Wire.Json)
                ?? throw new InvalidDataException("Invalid transfer checkpoint.");
            reserved.Offer.Validate();
            used = checked(used + reserved.Offer.Parts.Sum(p => p.Length));
        }
        if (used + offer.Parts.Sum(p => p.Length) > 4L * 1024 * 1024 * 1024)
            throw new IOException("Transfer staging is full. Wait for another transfer to finish.");
        string folder = Folder(id);
        if (Directory.Exists(folder)) throw new IOException("Transfer identifier already exists.");
        Directory.CreateDirectory(folder);
        using (File.Create(Path.Combine(folder, "payload"))) { }
        var state = new State(owner, mode, offer, digest, expected, clock.GetUtcNow() + Window);
        Save(id, state);
        return state;
    }
    internal void Save(string id, State state)
    {
        string folder = Folder(id), pending = Path.Combine(folder, "state.tmp");
        using (var file = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
        { JsonSerializer.Serialize(file, state with { Expires = clock.GetUtcNow() + Window }, Wire.Json); file.Flush(true); }
        File.Move(pending, Path.Combine(folder, "state.json"), true);
    }
    internal FileStream Payload(string id, FileAccess access = FileAccess.Read) =>
        new(Path.Combine(Folder(id), "payload"), FileMode.Open, access, FileShare.Read, 65536);
    internal long Append(string id, State state, long offset, byte[] bytes)
    {
        if (state.Completed is not null || state.Mode.EndsWith("get", StringComparison.Ordinal)) throw new InvalidOperationException("Transfer is not writable.");
        long total = state.Offer.Parts.Sum(p => p.Length);
        if (offset < 0 || bytes.Length is <= 0 or > ChunkSize || offset > total - bytes.Length)
            throw new InvalidDataException("Transfer chunk exceeds the declared size.");
        using var file = Payload(id, FileAccess.ReadWrite);
        if (offset > file.Length) throw new InvalidDataException("Transfer chunk has a gap.");
        // Replaying the last chunk after a lost acknowledgement is idempotent.
        if (offset < file.Length)
        {
            if (offset + bytes.Length > file.Length) throw new InvalidDataException("Transfer chunk overlaps a checkpoint.");
            byte[] previous = new byte[bytes.Length]; file.Position = offset; file.ReadExactly(previous);
            if (!previous.AsSpan().SequenceEqual(bytes)) throw new InvalidDataException("Transfer content changed during recovery.");
        }
        else { file.Position = offset; file.Write(bytes); file.Flush(true); }
        Save(id, state with { Acknowledged = file.Length });
        return file.Length;
    }
    internal byte[] Read(string id, State state, long offset)
    {
        using var file = Payload(id);
        if (offset < 0 || offset > file.Length) throw new InvalidDataException("Invalid resume offset.");
        byte[] bytes = new byte[(int)Math.Min(ChunkSize, file.Length - offset)];
        file.Position = offset; file.ReadExactly(bytes); Save(id, state); return bytes;
    }
    internal void Delete(string id)
    {
        string folder = Folder(id);
        if (!Directory.Exists(folder)) return;
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 || Directory.EnumerateDirectories(folder).Any()) return;
        foreach (string name in new[] { "state.json", "state.tmp", "payload" }) File.Delete(Path.Combine(folder, name));
        if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }
    internal void Cleanup()
    {
        if (!Directory.Exists(root)) return;
        foreach (string folder in Directory.EnumerateDirectories(root))
        {
            string id = Path.GetFileName(folder);
            if (id.Length != 64 || !id.All(char.IsAsciiHexDigit) || (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) continue;
            string file = Path.Combine(folder, "state.json");
            try
            {
                if (!File.Exists(file)) { if (Directory.GetLastWriteTimeUtc(folder) < clock.GetUtcNow().UtcDateTime - Window) Delete(id); continue; }
                if (new FileInfo(file).Length > 65536) continue;
                var state = JsonSerializer.Deserialize<State>(File.ReadAllText(file), Wire.Json);
                if (state is not null && state.Expires <= clock.GetUtcNow()) Delete(id);
            }
            catch (IOException) { } catch (UnauthorizedAccessException) { } catch (JsonException) { }
        }
    }
}
