using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BetterRemoteDesktop;

internal static class NestLocalFileGuardSelfTest
{
    internal static void Run()
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bird-local-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        int checks = 0;
        try
        {
            string folder = System.IO.Path.Combine(root, "ordinary folder");
            Directory.CreateDirectory(folder);
            string source = System.IO.Path.Combine(folder, "report-\u96ea.txt");
            File.WriteAllText(source, "Disposable ordinary source");
            string session = System.IO.Path.Combine(root, "fake-protected-session.bin");
            File.WriteAllText(session, "Owned synthetic session fixture");

            using (var guard = NestLocalFileGuard.ForRead(source, session))
            {
                Check(guard.Source is { CanRead: true } && System.IO.Path.IsPathFullyQualified(guard.Path), "ordinary source has one held readable stream and canonical absolute path");
                RejectIo(() => File.Open(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose(), "source remains closed to writers during hashing and transfer");
                RejectIo(() => File.Move(source, source + ".moved"), "source cannot be renamed during transfer");
                RejectIo(() => Directory.Move(folder, folder + ".moved"), "parent directory cannot be renamed during transfer");
                using (var mutation = CreateFile(folder, 0x40000000, 7, 0, 3, 0x02200000, 0))
                    Check(mutation.IsInvalid && Marshal.GetLastWin32Error() == 32, "parent reparse mutation cannot obtain a write handle while custody is held");
                string child = System.IO.Path.Combine(folder, "ordinary-child.tmp");
                File.WriteAllText(child, "child creation remains supported");
                Check(File.Exists(child), "held parent metadata handles allow ordinary child file creation");
                File.Delete(child);
            }
            string renamed = folder + ".moved";
            Directory.Move(folder, renamed);
            Directory.Move(renamed, folder);
            Check(File.Exists(source), "disposing the guard releases directory custody");

            RejectPolicy(() => NestLocalFileGuard.ForRead(session, session).Dispose(), "current protected session is denied before content access");
            RejectPolicy(() => NestLocalFileGuard.ForWrite(session, session).Dispose(), "protected session cannot be an output target");
            string privateCandidate = System.IO.Path.Combine(Identity.DefaultDirectory, "synthetic-uncreated-guard-test.bin");
            RejectPolicy(() => NestLocalFileGuard.ForRead(privateCandidate, session).Dispose(), "Identity state subtree cannot be read even when the named leaf does not exist");
            RejectPolicy(() => NestLocalFileGuard.ForWrite(privateCandidate, session).Dispose(), "Identity state subtree cannot receive an output");

            foreach (string path in new[] { "relative.txt", @"\root-relative.txt", @"C:drive-relative.txt", @"\\server\share\file.txt",
                @"\\?\C:\file.txt", @"\\.\C:\file.txt", source + ":$DATA", source + ".", source + " ",
                System.IO.Path.Combine(folder, "..", "alias.txt"), source + "\n" })
                RejectPolicy(() => NestLocalFileGuard.ForRead(path, session).Dispose(), "nonordinary path syntax is rejected");

            foreach (string name in new[] { "CON", "prn", "AUX.log", "nul.txt", "NUL .txt", "CONIN$", "conout$.log", "CONIN$.txt",
                "COM1", "com9.bin", "LPT1.log", "lpt9", "COM\u00b9", "com\u00b2.txt", "COM\u00b3.bin", "LPT\u00b9.txt", "lpt\u00b2", "LPT\u00b3.log" })
            {
                string reserved = System.IO.Path.Combine(folder, name);
                RejectPolicy(() => NestLocalFileGuard.ForWrite(reserved, session).Dispose(), "DOS device component is rejected lexically before an output open");
                string ancestor = System.IO.Path.Combine(folder, name, "safe-leaf.txt");
                RejectPolicy(() => NestLocalFileGuard.ForWrite(ancestor, session).Dispose(), "DOS device ancestor is rejected lexically before directory custody");
            }
            foreach (string name in new[] { "CONTEXT.txt", "AUXILIARY.log", "COM10.txt", "LPT0.txt" })
            {
                using var ordinary = NestLocalFileGuard.ForWrite(System.IO.Path.Combine(folder, name), session);
                Check(ordinary.Source is null, "ordinary names sharing a DOS device prefix remain valid");
            }

            string alias = System.IO.Path.Combine(folder, "innocent-session-alias.bin");
            if (!CreateHardLink(alias, session, 0)) throw new IOException("Disposable hard-link fixture could not be created.");
            RejectPolicy(() => NestLocalFileGuard.ForRead(alias, session).Dispose(), "hard-linked source cannot alias protected session content");
            File.Delete(alias);
            string ordinaryLink = System.IO.Path.Combine(folder, "ordinary-hardlink.txt");
            if (!CreateHardLink(ordinaryLink, source, 0)) throw new IOException("Disposable ordinary hard-link fixture could not be created.");
            RejectPolicy(() => NestLocalFileGuard.ForRead(source, session).Dispose(), "ordinary source with multiple hard links is conservatively rejected");
            File.Delete(ordinaryLink);

            var shortName = new StringBuilder(32768);
            uint shortLength = GetShortPathName(session, shortName, (uint)shortName.Capacity);
            if (shortLength != 0 && !string.Equals(shortName.ToString(), session, StringComparison.OrdinalIgnoreCase))
                RejectPolicy(() => NestLocalFileGuard.ForRead(shortName.ToString(), session).Dispose(), "8.3 protected session alias resolves to the same denied target");
            else Console.WriteLine("SKIP 8.3 alias fixture: this volume did not provide an alternate short name.");

            string output = System.IO.Path.Combine(folder, "new-output.txt");
            using (var guard = NestLocalFileGuard.ForWrite(output, session))
            {
                Check(guard.Source is null && !File.Exists(output), "output guard reserves directory custody without creating a destination");
                RejectIo(() => Directory.Move(folder, folder + ".moved"), "output parent stays fixed through temporary save and publication");
                string partial = output + ".synthetic.partial";
                File.WriteAllText(partial, "verified disposable payload");
                guard.Publish(partial, guard.Path, new FileInfo(partial).Length, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(partial))));
                Check(File.ReadAllText(output) == "verified disposable payload", "temporary file can publish atomically while directory handles are held");
            }
            RejectPolicy(() => NestLocalFileGuard.ForWrite(output, session).Dispose(), "an existing output is refused without overwrite");
            RejectIo(() => NestLocalFileGuard.ForWrite(System.IO.Path.Combine(root, "missing", "output.txt"), session).Dispose(), "missing parent is not created by the guard");
            Check(!Directory.Exists(System.IO.Path.Combine(root, "missing")), "missing output directories remain absent");

            string raced = System.IO.Path.Combine(folder, "raced-output.txt"), racePartial = raced + ".partial";
            using (var guard = NestLocalFileGuard.ForWrite(raced, session))
            {
                byte[] payload = Encoding.UTF8.GetBytes("synthetic expected payload");
                File.WriteAllBytes(racePartial, payload);
                string digest = Convert.ToHexString(SHA256.HashData(payload));
                File.WriteAllText(raced, "concurrent existing output");
                RejectIo(() => guard.Publish(racePartial, raced, payload.Length, digest), "concurrently created output is never replaced during native publication");
                Check(File.ReadAllText(raced) == "concurrent existing output" && File.Exists(racePartial), "failed no-clobber publication preserves existing destination and temporary input");
            }
            File.Delete(racePartial);
            string changed = System.IO.Path.Combine(folder, "changed-output.txt"), changedPartial = changed + ".partial";
            using (var guard = NestLocalFileGuard.ForWrite(changed, session))
            {
                byte[] expected = Encoding.UTF8.GetBytes("expected content");
                File.WriteAllText(changedPartial, "replaced content");
                RejectIo(() => guard.Publish(changedPartial, changed, expected.Length, Convert.ToHexString(SHA256.HashData(expected))), "temporary replacement or modification is rejected by pins before publication");
                Check(!File.Exists(changed), "pin failure never creates the destination");
            }
            File.Delete(changedPartial);
            string privateAliasOutput = System.IO.Path.Combine(folder, "private-alias-output.bin"), privatePartial = privateAliasOutput + ".partial";
            if (!CreateHardLink(privatePartial, session, 0)) throw new IOException("Disposable publication hard-link fixture could not be created.");
            using (var guard = NestLocalFileGuard.ForWrite(privateAliasOutput, session))
            {
                byte[] syntheticSession = Encoding.UTF8.GetBytes("Owned synthetic session fixture");
                RejectPolicy(() => guard.Publish(privatePartial, privateAliasOutput, syntheticSession.Length, Convert.ToHexString(SHA256.HashData(syntheticSession))), "publication refuses a hard-link alias before hashing private contents");
                Check(!File.Exists(privateAliasOutput), "private alias rejection never publishes an output");
            }
            File.Delete(privatePartial);

            string symlink = System.IO.Path.Combine(root, "linked-parent");
            bool symbolicLink = false;
            try
            {
                try { Directory.CreateSymbolicLink(symlink, folder); symbolicLink = true; }
                catch (IOException failure) when ((failure.HResult & 0xffff) == 1314)
                { CreateJunction(symlink, folder); }
                RejectPolicy(() => NestLocalFileGuard.ForRead(System.IO.Path.Combine(symlink, System.IO.Path.GetFileName(source)), session).Dispose(), "source parent reparse point is rejected");
                RejectPolicy(() => NestLocalFileGuard.ForWrite(System.IO.Path.Combine(symlink, "new.txt"), session).Dispose(), "output parent reparse point is rejected");
                Check((File.GetAttributes(symlink) & FileAttributes.ReparsePoint) != 0, symbolicLink ? "disposable symbolic-link fixture was exercised" : "disposable junction fixture was exercised without symbolic-link privilege");
            }
            finally { if (Directory.Exists(symlink)) Directory.Delete(symlink); }

            Console.WriteLine($"Nest local file guard self-test passed ({checks} checks). Only disposable synthetic files used.");
        }
        finally
        {
            if (System.IO.Path.GetDirectoryName(root) == System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetTempPath()) &&
                System.IO.Path.GetFileName(root).StartsWith("bird-local-guard-", StringComparison.Ordinal)) Directory.Delete(root, recursive: true);
        }

        void Check(bool condition, string message)
        { if (!condition) throw new InvalidOperationException(message); checks++; Console.WriteLine("PASS " + message); }
        void RejectPolicy(Action action, string message)
        {
            try { action(); }
            catch (ArgumentException failure)
            {
                Check(!failure.Message.Contains(root, StringComparison.OrdinalIgnoreCase) && !failure.Message.Contains("fake-protected-session.bin", StringComparison.Ordinal), message);
                return;
            }
            throw new InvalidOperationException(message);
        }
        void RejectIo(Action action, string message)
        {
            try { action(); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { Check(true, message); return; }
            throw new InvalidOperationException(message);
        }
    }

    private static void CreateJunction(string path, string target)
    {
        Directory.CreateDirectory(path);
        byte[] substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
        byte[] print = Encoding.Unicode.GetBytes(target);
        byte[] buffer = new byte[16 + substitute.Length + 2 + print.Length + 2];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buffer, 0xa0000003);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4), (ushort)(buffer.Length - 8));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(10), (ushort)substitute.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(12), (ushort)(substitute.Length + 2));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(14), (ushort)print.Length);
        substitute.CopyTo(buffer, 16);
        print.CopyTo(buffer, 18 + substitute.Length);
        using var handle = CreateFile(path, 0x40000000, 7, 0, 3, 0x02200000, 0);
        if (handle.IsInvalid || !DeviceIoControl(handle, 0x000900a4, buffer, buffer.Length, 0, 0, out _, 0))
            throw new IOException("Disposable junction fixture could not be created.");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string name, string existing, nint security);
    [DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathName(string path, StringBuilder output, uint length);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint mode, uint attributes, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint operation, byte[] input, int length, nint output, int outputLength, out uint returned, nint overlapped);
}
