using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BetterRemoteDesktop.Endpoint;

// Public APK payloads are independent of the Nest executable and its ADB runtime.
// Immutable generations let an in-flight installation finish against its original files.
internal sealed record AndroidClientSelection(AndroidPayload Payload, string Folder)
{
    internal string ApkPath => Path.Combine(Folder, Payload.Apk);
}

internal static class AndroidClientStore
{
    internal static AndroidUsbInstaller Open(string bundled, string state)
    {
        var phone = Current(bundled, state);
        var tv = File.Exists(Path.Combine(bundled, AndroidPayload.ManifestName(true))) ? Current(bundled, state, television: true) : null;
        return new(bundled, clientFolder: phone.Folder, payload: phone.Payload, tvClientFolder: tv?.Folder, tvPayload: tv?.Payload);
    }

    internal static string StoreName(bool television) => television ? "AndroidTvClient" : "AndroidClient";
    internal static AndroidClientSelection Current(string bundled, string state, bool television = false)
    {
        var original = AndroidPayload.Load(bundled, television);
        string pointer = Path.Combine(state, StoreName(television), "current.txt");
        if (!File.Exists(pointer)) return new(original, bundled);
        if (new FileInfo(pointer).Length > 128) throw new IOException("Invalid Android client selection.");
        string digest = File.ReadAllText(pointer).Trim();
        if (digest.Length != 64 || !digest.All(c => char.IsAsciiHexDigit(c))) throw new IOException("Invalid Android client selection.");
        string generation = Path.Combine(state, StoreName(television), "packages", digest);
        var selected = AndroidPayload.Load(generation, television);
        var apkPin = selected.Files.Single(f => f.Name == selected.Apk);
        if (!apkPin.Sha256.Equals(digest, StringComparison.OrdinalIgnoreCase)) throw new IOException("The selected Android client does not match its checksum.");
        if (selected.VersionCode < original.VersionCode) return new(original, bundled);
        // A future Nest/ADB update supplies its own tools; an APK override cannot replace them.
        var merged = original with { Version = selected.Version, VersionCode = selected.VersionCode, MinSdk = selected.MinSdk,
            Preview = selected.Preview, Files = original.Files.Select(f => f.Name == original.Apk ? apkPin : f).ToArray() };
        return new(merged, generation);
    }

    internal static void Publish(string apkPath, string bundled, string state, CancellationToken cancellation, bool television = false)
    {
        string root = Path.Combine(state, StoreName(television)), packages = Path.Combine(root, "packages");
        Directory.CreateDirectory(packages);
        using var held = new FileStream(Path.Combine(root, "update.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var current = Current(bundled, state, television).Payload;
        using var source = File.Open(apkPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length is < 64 or > 64 * 1024 * 1024) throw new IOException("Choose a BiRD Watcher APK smaller than 64 MB.");
        string hash = Convert.ToHexString(SHA256.HashData(source)); source.Position = 0;
        var info = AndroidApkInfo.Read(source); source.Position = 0;
        if (info.Package != current.Package || info.MinSdk < 29 || info.VersionCode < 1 ||
            !System.Text.RegularExpressions.Regex.IsMatch(info.Version, @"^\d+\.\d+\.\d+$"))
            throw new IOException(television ? "Choose a BiRD Watcher TV APK with a valid package, version and Android minimum." : "Choose a BiRD Watcher APK with a valid package, version and Android minimum.");
        var previous = current.Files.Single(f => f.Name == current.Apk);
        if (hash == previous.Sha256) return;
        if (info.VersionCode <= current.VersionCode) throw new IOException("Choose an Android client with a newer version code. The current package was retained.");
        var next = current with { Version = info.Version, VersionCode = info.VersionCode, MinSdk = info.MinSdk,
            Files = current.Files.Select(f => f.Name == current.Apk ? new AndroidPayloadFile(f.Name, source.Length, hash) : f).ToArray() };
        string target = Path.Combine(packages, hash), pending = Path.Combine(packages, "pending-" + Guid.NewGuid().ToString("N"));
        string pendingPointer = Path.Combine(root, Guid.NewGuid().ToString("N") + ".pending");
        try
        {
            if (!Directory.Exists(target))
            {
                Directory.CreateDirectory(pending);
                using (var copy = new FileStream(Path.Combine(pending, next.Apk), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { source.CopyTo(copy); copy.Flush(true); }
                using (var manifest = new FileStream(Path.Combine(pending, AndroidPayload.ManifestName(television)), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { manifest.Write(JsonSerializer.SerializeToUtf8Bytes(next, BetterRemoteDesktop.Wire.Json)); manifest.Flush(true); }
                next.Verify(bundled, pending); cancellation.ThrowIfCancellationRequested();
                Directory.Move(pending, target);
            }
            var staged = AndroidPayload.Load(target, television); staged.Verify(bundled, target);
            if (staged.VersionCode != next.VersionCode || staged.Version != next.Version) throw new IOException("Android package metadata conflicts with the stored APK.");
            using (var file = new FileStream(pendingPointer, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { file.Write(Encoding.ASCII.GetBytes(hash)); file.Flush(true); }
            cancellation.ThrowIfCancellationRequested();
            File.Move(pendingPointer, Path.Combine(root, "current.txt"), overwrite: true);
        }
        finally
        {
            if (File.Exists(pendingPointer)) File.Delete(pendingPointer);
            if (Directory.Exists(pending))
            { File.Delete(Path.Combine(pending, next.Apk)); File.Delete(Path.Combine(pending, AndroidPayload.ManifestName(television))); Directory.Delete(pending); }
        }
    }
}

internal sealed record AndroidApkInfo(string Package, string Version, int VersionCode, int MinSdk)
{
    internal static AndroidApkInfo Read(Stream apk)
    {
        using var zip = new ZipArchive(apk, ZipArchiveMode.Read, leaveOpen: true);
        var entries = zip.Entries.Where(e => e.FullName == "AndroidManifest.xml").ToArray();
        if (entries.Length != 1 || entries[0].Length is < 8 or > 1024 * 1024) throw new IOException("APK manifest is missing or invalid.");
        using var input = entries[0].Open(); byte[] manifest = new byte[(int)entries[0].Length]; input.ReadExactly(manifest);
        if (input.ReadByte() != -1) throw new IOException("APK manifest exceeds its declared length.");
        return Parse(manifest);
    }

    // Android's ResChunk_header, ResStringPool and ResXMLTree_attrExt formats.
    internal static AndroidApkInfo Parse(byte[] xml)
    {
        int U16(int p) { if (p < 0 || p > xml.Length - 2) throw new IOException("Truncated APK manifest."); return BinaryPrimitives.ReadUInt16LittleEndian(xml.AsSpan(p)); }
        uint U32(int p) { if (p < 0 || p > xml.Length - 4) throw new IOException("Truncated APK manifest."); return BinaryPrimitives.ReadUInt32LittleEndian(xml.AsSpan(p)); }
        int Size(int p) { uint n = U32(p); if (n > int.MaxValue) throw new IOException("Invalid APK manifest length."); return (int)n; }
        if (xml.Length is < 8 or > 1024 * 1024 || U16(0) != 3 || U16(2) != 8 || Size(4) != xml.Length) throw new IOException("Invalid binary APK manifest.");
        string[] strings = []; string package = "", version = ""; int versionCode = 0, minSdk = 1;
        var elements = new List<string>(); bool rootSeen = false, sdkSeen = false;
        string Text(uint index) => index < strings.Length ? strings[index] : throw new IOException("Invalid APK string reference.");
        for (int p = 8; p < xml.Length;)
        {
            int header = U16(p + 2), size = Size(p + 4), type = U16(p), end;
            if (header < 8 || size < header || size > xml.Length - p) throw new IOException("Invalid APK chunk.");
            end = p + size;
            if (type == 1)
            {
                if (strings.Length != 0 || header < 28) throw new IOException("Invalid APK string pool.");
                int count = Size(p + 8), start = Size(p + 20), styles = Size(p + 24); bool utf8 = (U32(p + 16) & 256) != 0;
                if (count > 8192 || start < header || start > size || count > (start - header) / 4 || styles != 0 && (styles < start || styles > size)) throw new IOException("Invalid APK string pool size.");
                int stringEnd = styles == 0 ? end : p + styles;
                strings = new string[count];
                for (int i = 0; i < count; i++)
                {
                    int offset = Size(p + header + 4 * i); if (offset >= size - start) throw new IOException("Invalid APK string offset.");
                    int cursor = p + start + offset;
                    int Length8() { if (cursor >= stringEnd) throw new IOException("Truncated APK string."); int n = xml[cursor++]; if (n < 128) return n; if (cursor >= stringEnd) throw new IOException("Truncated APK string."); return ((n & 127) << 8) | xml[cursor++]; }
                    int Length16() { int n = U16(cursor); cursor += 2; if (n < 32768) return n; int tail = U16(cursor); cursor += 2; return ((n & 32767) << 16) | tail; }
                    int length, units;
                    if (utf8) { units = Length8(); length = Length8(); }
                    else { units = Length16(); if (units > 65536) throw new IOException("APK string too large."); length = units * 2; }
                    if (length > 65536 || cursor > stringEnd - length - (utf8 ? 1 : 2)) throw new IOException("APK string exceeds its pool.");
                    Encoding encoding = utf8 ? new UTF8Encoding(false, true) : new UnicodeEncoding(false, false, true);
                    strings[i] = encoding.GetString(xml, cursor, length);
                    if (strings[i].Length != units || xml[cursor + length] != 0 || !utf8 && xml[cursor + length + 1] != 0) throw new IOException("Invalid APK string length or terminator.");
                }
            }
            else if (type == 0x102)
            {
                if (header != 16 || size < 36) throw new IOException("Invalid APK element.");
                string element = Text(U32(p + 20)); int start = U16(p + 24), width = U16(p + 26), count = U16(p + 28);
                int depth = elements.Count;
                if (depth == 0) { if (rootSeen || element != "manifest" || U32(p + 16) != uint.MaxValue) throw new IOException("APK must have one manifest root."); rootSeen = true; }
                else if (element == "manifest") throw new IOException("Nested APK manifest is invalid.");
                if (element == "uses-sdk")
                { if (depth != 1 || sdkSeen || U32(p + 16) != uint.MaxValue) throw new IOException("APK uses-sdk must occur once directly inside the manifest."); sdkSeen = true; }
                if (start < 20 || width < 20 || count > 256 || start > size - 16 || count > (size - 16 - start) / width) throw new IOException("Invalid APK attributes.");
                var attributes = new HashSet<(string? Namespace, string Name)>();
                for (int i = 0; i < count; i++)
                {
                    int attr = p + 16 + start + i * width; string name = Text(U32(attr + 4)); uint ns = U32(attr), value = U32(attr + 16), raw = U32(attr + 8); int kind = xml[attr + 15];
                    string? nsName = ns == uint.MaxValue ? null : Text(ns);
                    if (!attributes.Add((nsName, name)) || U16(attr + 12) != 8 || xml[attr + 14] != 0) throw new IOException("Duplicate or invalid APK attribute.");
                    if (raw != uint.MaxValue && kind == 3 && Text(raw) != Text(value)) throw new IOException("Conflicting APK string attribute.");
                    if (depth == 0 && name == "package" && nsName is null && kind == 3) package = Text(value);
                    if (nsName != "http://schemas.android.com/apk/res/android") continue;
                    if (depth == 0 && name == "versionName" && kind == 3) version = Text(value);
                    if (value > int.MaxValue && kind is 0x10 or 0x11) throw new IOException("Invalid APK version.");
                    if (depth == 0 && name == "versionCodeMajor" && (kind is not (0x10 or 0x11) || value != 0)) throw new IOException("64-bit Android version codes are not supported by this installer.");
                    if (depth == 0 && name == "versionCode" && kind is 0x10 or 0x11) versionCode = (int)value;
                    if (depth == 1 && element == "uses-sdk" && name == "minSdkVersion" && kind is 0x10 or 0x11) minSdk = (int)value;
                }
                elements.Add(element);
            }
            else if (type == 0x103)
            {
                if (header != 16 || size != 24 || elements.Count == 0 || Text(U32(p + 20)) != elements[^1]) throw new IOException("Unbalanced APK elements.");
                elements.RemoveAt(elements.Count - 1);
            }
            p = end;
        }
        if (!rootSeen || elements.Count != 0 || package.Length is < 1 or > 256 || version.Length is < 1 or > 32 || versionCode < 1) throw new IOException("APK identity, version or balanced manifest root is missing.");
        return new(package, version, versionCode, minSdk);
    }
}
