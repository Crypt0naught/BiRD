using System.Buffers.Binary;
using System.ComponentModel;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BetterRemoteDesktop;

internal sealed record ClipboardPart(string Name, long Length);
internal sealed record ClipboardOffer(uint Revision, string Kind, ClipboardPart[] Parts)
{
    internal void Validate()
    {
        if (Parts is null || Parts.Length > 64 || Kind is not ("none" or "text" or "image" or "files")) throw new InvalidDataException("Unsupported clipboard format.");
        if (Kind == "none" ? Parts.Length != 0 : Kind == "files" ? Parts.Length == 0 : Parts.Length != 1) throw new InvalidDataException("Invalid clipboard manifest.");
        long total = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in Parts)
        {
            if (part is null) throw new InvalidDataException("Invalid clipboard entry.");
            FileTransfer.ValidateName(part.Name); FileTransfer.ValidateLength(part.Length);
            if (!names.Add(part.Name)) throw new InvalidDataException("Duplicate clipboard filenames.");
            total = checked(total + part.Length);
        }
        long maximum = Kind == "text" ? 4 * 1024 * 1024 : Kind == "image" ? 32 * 1024 * 1024 : FileTransfer.MaximumLength;
        if (total > maximum) throw new InvalidDataException("Clipboard exceeds the size limit (text 4 MiB, images 32 MiB, files 2 GiB total).");
    }
}

internal sealed class ClipboardBundle(ClipboardOffer offer, Stream[] streams, string? directory = null) : IDisposable
{
    internal ClipboardOffer Offer { get; } = offer;
    internal Stream[] Streams { get; } = streams;
    internal string? DirectoryPath { get; } = directory;
    internal bool Published;
    internal string? VerifiedDigest;
    internal string[] FilePaths => Offer.Parts.Select(p => Path.Combine(DirectoryPath!, p.Name)).ToArray();
    public void Dispose()
    {
        foreach (var stream in Streams) stream.Dispose();
        if (DirectoryPath is not null && !Published) ClipboardDisk.AsUser(() => { ClipboardDisk.DeleteFlatDirectory(DirectoryPath); return true; });
    }
}

internal static class ClipboardDisk
{
    internal const long Capacity = 4L * 1024 * 1024 * 1024;
    private static readonly object capacityGate = new();
    // The SYSTEM console worker must read and stage files with the signed-in user's rights.
    internal static T AsUser<T>(Func<T> action)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!identity.IsSystem) return action();
        if (!WTSQueryUserToken(ConsoleWorker.ActiveSession, out var token)) throw new InvalidOperationException("Clipboard files require a signed-in console user.");
        using (token) return WindowsIdentity.RunImpersonated(token, action);
    }
    internal static string NewDirectory(long incoming)
    {
        using var identity = WindowsIdentity.GetCurrent();
        Guid id = new("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");
        Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(ref id, 0, identity.AccessToken.DangerousGetHandle(), out var pointer));
        string profile;
        try { profile = Marshal.PtrToStringUni(pointer)!; } finally { Marshal.FreeCoTaskMem(pointer); }
        string root = Path.Combine(profile, "BetterRemoteDesktop", "ClipboardCache");
        return NewDirectoryAtRoot(root, incoming);
    }
    // Reservations are persisted before receiving bytes. The exclusive lock also covers other
    // BiRD processes using this profile; incomplete transfers therefore consume their full budget.
    internal static string NewDirectoryAtRoot(string root, long incoming, long capacity = Capacity)
    {
        if (incoming < 0 || incoming > capacity) throw new IOException("Clipboard exceeds the cache capacity.");
        lock (capacityGate)
        {
            Directory.CreateDirectory(root);
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) throw new IOException("Clipboard cache cannot be a link.");
            Identity.ProtectDirectory(root);
            using var capacityLock = LockCapacity(root);
            long used = 0;
            foreach (var folder in new DirectoryInfo(root).EnumerateDirectories("clip-*"))
            {
                if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (folder.CreationTimeUtc < DateTime.UtcNow.AddDays(-1))
                    try { DeleteFlatDirectoryCore(folder.FullName); continue; } catch (IOException) { } catch (UnauthorizedAccessException) { }
                long written = 0;
                foreach (var file in folder.EnumerateFiles()) written = checked(written + file.Length);
                string reservation = ReservationPath(folder.FullName);
                long reserved = 0;
                if (File.Exists(reservation))
                {
                    byte[] bytes = File.ReadAllBytes(reservation);
                    if (bytes.Length != sizeof(long) || (reserved = BitConverter.ToInt64(bytes)) < 0)
                        throw new IOException("Invalid clipboard cache reservation.");
                }
                used = checked(used + Math.Max(written, reserved));
            }
            if (used > capacity - incoming) throw new IOException("Clipboard cache is full. Remove old files from the BRD ClipboardCache folder.");
            string path = Path.Combine(root, "clip-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            try { File.WriteAllBytes(ReservationPath(path), BitConverter.GetBytes(incoming)); }
            catch { Directory.Delete(path); throw; }
            return path;
        }
    }
    private static string ReservationPath(string path) => Path.Combine(Path.GetDirectoryName(path)!, ".reserve-" + Path.GetFileName(path));
    private static FileStream LockCapacity(string root) => new(Path.Combine(root, ".capacity.lock"), FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None);
    internal static void DeleteFlatDirectory(string path)
    {
        var directory = new DirectoryInfo(path);
        if (!directory.Name.StartsWith("clip-", StringComparison.Ordinal) || directory.Parent?.Name != "ClipboardCache")
            throw new IOException("Unexpected clipboard cache directory.");
        lock (capacityGate)
        {
            using var capacityLock = LockCapacity(Path.GetDirectoryName(path)!);
            DeleteFlatDirectoryCore(path);
        }
    }
    private static void DeleteFlatDirectoryCore(string path)
    {
        var directory = new DirectoryInfo(path);
        if (!directory.Name.StartsWith("clip-", StringComparison.Ordinal) || directory.Parent?.Name != "ClipboardCache" ||
            (directory.Attributes & FileAttributes.ReparsePoint) != 0 || directory.EnumerateDirectories().Any())
            throw new IOException("Unexpected clipboard cache directory.");
        foreach (var file in directory.EnumerateFiles()) file.Delete();
        directory.Delete();
        File.Delete(ReservationPath(path));
    }
    internal static FileStream OpenSource(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.Length < 3 || path[1] != ':' ||
            new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
            throw new InvalidOperationException("Clipboard file sharing supports local files only.");
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidOperationException("Copy regular files; folders and links are not supported yet.");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }
    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSQueryUserToken(uint session, out SafeAccessTokenHandle token);
    [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
}

internal static class NativeClipboard
{
    private const uint TextFormat = 13, BitmapFormat = 2, DibFormat = 8, FilesFormat = 15;
    private static readonly uint PngFormat = RegisterClipboardFormat("PNG");
    internal static uint Revision => GetClipboardSequenceNumber();
    internal static void RequireNormalDesktop()
    {
        IntPtr desktop = OpenInputDesktop(0, false, 1);
        if (desktop == IntPtr.Zero) throw new InvalidOperationException("Clipboard is unavailable on this Windows desktop.");
        try
        {
            var name = new StringBuilder(256);
            if (!GetUserObjectInformation(desktop, 2, name, 512, out _) || !name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Clipboard sharing pauses on Windows sign-in and UAC screens.");
        }
        finally { CloseDesktop(desktop); }
    }
    internal static ClipboardBundle Capture() { RequireNormalDesktop(); return CaptureOnCurrentDesktop(); }
    internal static uint RenderRevision()
    {
        RequireNormalDesktop();
        return RenderRevisionOnCurrentDesktop();
    }
    internal static uint RenderRevisionOnCurrentDesktop()
    {
        if (!OpenClipboard(IntPtr.Zero)) return Revision;
        try
        {
            // Windows may advance the revision only when the owner renders a delayed format.
            if (IsClipboardFormatAvailable(FilesFormat)) _ = GetClipboardData(FilesFormat);
            else if (IsClipboardFormatAvailable(PngFormat)) _ = GetClipboardData(PngFormat);
            else if (IsClipboardFormatAvailable(BitmapFormat)) _ = GetClipboardData(BitmapFormat);
            else if (IsClipboardFormatAvailable(TextFormat)) _ = GetClipboardData(TextFormat);
            return Revision;
        }
        finally { CloseClipboard(); }
    }

    internal static ClipboardBundle CaptureOnCurrentDesktop()
    {
        if (!OpenClipboard(IntPtr.Zero)) throw new InvalidOperationException("Clipboard is busy; try again.");
        try
        {
            // Read the revision after retrieving the data, including delayed formats.
            if (IsClipboardFormatAvailable(FilesFormat))
            {
                IntPtr drop = GetClipboardData(FilesFormat);
                uint count = DragQueryFile(drop, uint.MaxValue, null, 0);
                if (count is 0 or > 64) throw new InvalidOperationException("Copy between 1 and 64 files.");
                var sources = new List<Stream>(); var parts = new List<ClipboardPart>();
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    for (uint i = 0; i < count; i++)
                    {
                        var path = new StringBuilder(32768);
                        if (DragQueryFile(drop, i, path, (uint)path.Capacity) == 0) throw new IOException("Could not read clipboard filename.");
                        var source = ClipboardDisk.AsUser(() => ClipboardDisk.OpenSource(path.ToString()));
                        sources.Add(source);
                        string original = FileTransfer.ValidateName(Path.GetFileName(path.ToString())), name = original;
                        for (int n = 2; !names.Add(name); n++) name = Path.GetFileNameWithoutExtension(original) + $" ({n})" + Path.GetExtension(original);
                        parts.Add(new(name, source.Length));
                    }
                    var offer = new ClipboardOffer(Revision, "files", parts.ToArray()); offer.Validate();
                    return new(offer, sources.ToArray());
                }
                catch { foreach (var source in sources) source.Dispose(); throw; }
            }
            if (IsClipboardFormatAvailable(PngFormat))
            {
                var png = ReadBytes(PngFormat, 32 * 1024 * 1024);
                return Bytes(Revision, "image", png);
            }
            if (IsClipboardFormatAvailable(BitmapFormat))
            {
                IntPtr handle = GetClipboardData(BitmapFormat);
                if (handle == IntPtr.Zero) throw new InvalidOperationException("Could not read clipboard image.");
                using var image = Image.FromHbitmap(handle);
                CheckImage(image);
                using var buffer = new MemoryStream(); image.Save(buffer, ImageFormat.Png);
                return Bytes(Revision, "image", buffer.ToArray());
            }
            if (IsClipboardFormatAvailable(TextFormat))
            {
                var raw = ReadBytes(TextFormat, 8 * 1024 * 1024);
                string text = Encoding.Unicode.GetString(raw).Split('\0')[0];
                return Bytes(Revision, "text", Encoding.UTF8.GetBytes(text));
            }
            return new(new(Revision, "none", []), []);
        }
        finally { CloseClipboard(); }
    }
    internal static ClipboardBundle Bytes(uint revision, string kind, byte[] bytes)
    {
        var offer = new ClipboardOffer(revision, kind, [new(kind == "image" ? "image.png" : "text.txt", bytes.Length)]);
        offer.Validate(); return new(offer, [new MemoryStream(bytes, false)]);
    }
    internal static void CheckImage(Image image)
    {
        if (image.Width < 1 || image.Height < 1 || (long)image.Width * image.Height > 34_000_000) throw new InvalidDataException("Clipboard image exceeds 34 megapixels.");
    }
    internal static void ValidatePng(byte[] bytes)
    {
        if (bytes.Length < 24 || BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(8, 4)) != 13 || !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8) || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}) ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4)) is 0 or > 34000000 ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4)) is 0 or > 34000000 ||
            (long)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4)) * BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4)) > 34_000_000)
            throw new InvalidDataException("Invalid or oversized clipboard PNG.");
    }
    internal static uint Apply(ClipboardBundle bundle, uint? expectedRevision = null, CancellationToken? busyRetry = null,
        bool allowScreenshotJpeg = false, Func<bool>? stillCurrent = null)
    {
        RequireNormalDesktop(); return ApplyOnCurrentDesktop(bundle, expectedRevision, busyRetry, allowScreenshotJpeg, stillCurrent);
    }
    private static uint lastPublishedRevision;
    private static string? lastPublishedDigest;
    private static readonly object publicationGate = new();
    internal static uint ApplyOnCurrentDesktop(ClipboardBundle bundle, uint? expectedRevision = null, CancellationToken? busyRetry = null,
        bool allowScreenshotJpeg = false, Func<bool>? stillCurrent = null)
    {
        lock (publicationGate)
            return PublishOnCurrentDesktop(bundle, expectedRevision, busyRetry, allowScreenshotJpeg, stillCurrent);
    }
    private static uint PublishOnCurrentDesktop(ClipboardBundle bundle, uint? expectedRevision, CancellationToken? busyRetry,
        bool allowScreenshotJpeg, Func<bool>? stillCurrent)
    {
        bundle.Offer.Validate();
        if (bundle.Offer.Kind == "none") return Revision;
        string digest = bundle.VerifiedDigest ?? ClipboardFingerprint.Compute(bundle);
        var data = new List<(uint Format, byte[] Bytes)>();
        if (bundle.Offer.Kind == "files")
        {
            var names = Encoding.Unicode.GetBytes(string.Join('\0', bundle.FilePaths) + "\0\0");
            var drop = new byte[20 + names.Length];
            BinaryPrimitives.WriteInt32LittleEndian(drop, 20); BinaryPrimitives.WriteInt32LittleEndian(drop.AsSpan(16), 1);
            names.CopyTo(drop, 20); data.Add((FilesFormat, drop));
            data.Add((RegisterClipboardFormat("Preferred DropEffect"), new byte[] { 1, 0, 0, 0 }));
        }
        else
        {
            var source = bundle.Streams[0]; source.Position = 0;
            var bytes = new byte[checked((int)bundle.Offer.Parts[0].Length)]; source.ReadExactly(bytes);
            if (bundle.Offer.Kind == "text") data.Add((TextFormat, Encoding.Unicode.GetBytes(new UTF8Encoding(false, true).GetString(bytes) + "\0")));
            else
            {
                bool jpeg = allowScreenshotJpeg && bundle.Offer.Parts[0].Name == ClipboardCapture.JpegPart;
                if (jpeg)
                {
                    if (!bytes.AsSpan().StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) throw new InvalidDataException("Invalid screenshot JPEG.");
                }
                else ValidatePng(bytes);
                using var sourceImage = new MemoryStream(bytes);
                using var image = Image.FromStream(sourceImage, false, true); CheckImage(image);
                using var bitmap = new Bitmap(image); using var bmp = new MemoryStream(); bitmap.Save(bmp, ImageFormat.Bmp);
                if (jpeg)
                {
                    using var png = new MemoryStream();
                    bitmap.Save(png, ImageFormat.Png);
                    bytes = png.ToArray();
                }
                data.Add((PngFormat, bytes)); data.Add((DibFormat, bmp.ToArray()[14..]));
            }
        }
        IntPtr window = CreateWindowEx(0, "STATIC", "BRD Clipboard", 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (window == IntPtr.Zero) throw new InvalidOperationException("Could not create the Windows clipboard owner window.", new Win32Exception());
        try
        {
            uint writtenRevision;
            for (int attempt = 0; !OpenClipboard(window); attempt++)
            {
                if (busyRetry is not { } retry || attempt == 5)
                    throw new InvalidOperationException("Clipboard is busy; try again.");
                if (retry.WaitHandle.WaitOne(60)) retry.ThrowIfCancellationRequested();
            }
            try
            {
                busyRetry?.ThrowIfCancellationRequested();
                if (stillCurrent is not null && !stillCurrent()) throw new InvalidOperationException("A newer copy is in progress; this clipboard update was skipped.");
                if (expectedRevision is { } expected && Revision != expected) throw new InvalidOperationException("Clipboard changed during transfer; copy again to retry.");
                if (Revision == lastPublishedRevision && digest == lastPublishedDigest) return Revision;
                if (!EmptyClipboard()) throw new Win32Exception();
                foreach (var item in data) WriteBytes(item.Format, item.Bytes);
                bundle.Published = true;
                writtenRevision = Revision;
            }
            finally { CloseClipboard(); }
            // Windows publishes synthesized formats and advances the sequence on
            // CloseClipboard. Returning the earlier sequence makes every tab see
            // our own synchronized copy as a new local copy, creating an echo loop.
            uint publishedRevision = Revision;
            if (GetClipboardOwner() != window || Revision != publishedRevision)
                return writtenRevision; // Another application copied: do not mark its revision as ours.
            lastPublishedDigest = digest;
            lastPublishedRevision = publishedRevision;
            return publishedRevision;
        }
        finally { DestroyWindow(window); }
    }
    private static byte[] ReadBytes(uint format, int max)
    {
        IntPtr handle = GetClipboardData(format);
        ulong length = (ulong)GlobalSize(handle);
        if (handle == IntPtr.Zero || length > (ulong)max) throw new InvalidOperationException("Clipboard content is unavailable or too large.");
        IntPtr pointer = GlobalLock(handle); if (pointer == IntPtr.Zero) throw new Win32Exception();
        try { var bytes = new byte[(int)length]; Marshal.Copy(pointer, bytes, 0, bytes.Length); return bytes; }
        finally { GlobalUnlock(handle); }
    }
    private static void WriteBytes(uint format, byte[] bytes)
    {
        IntPtr handle = GlobalAlloc(0x42, (UIntPtr)Math.Max(1, bytes.Length));
        if (handle == IntPtr.Zero) throw new OutOfMemoryException();
        try
        {
            IntPtr pointer = GlobalLock(handle); if (pointer == IntPtr.Zero) throw new Win32Exception();
            try { Marshal.Copy(bytes, 0, pointer, bytes.Length); } finally { GlobalUnlock(handle); }
            if (SetClipboardData(format, handle) == IntPtr.Zero) throw new Win32Exception();
            handle = IntPtr.Zero;
        }
        finally { if (handle != IntPtr.Zero) GlobalFree(handle); }
    }
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardOwner();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr window);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint format, IntPtr data);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr size);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFile(IntPtr drop, uint index, StringBuilder? name, uint length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int length, out int needed);
}
