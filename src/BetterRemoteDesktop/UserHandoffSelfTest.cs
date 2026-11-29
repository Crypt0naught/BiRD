using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    // A separate cold process matters: a dependency previously loaded by SYSTEM
    // would hide the private-runtime/ordinary-token assembly loading regression.
    internal static void TestColdHandoffGuard()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var restrictedSid = new SecurityIdentifier(WellKnownSidType.RestrictedCodeSid, null);
        byte[] bytes = new byte[restrictedSid.BinaryLength]; restrictedSid.GetBinaryForm(bytes, 0);
        IntPtr sid = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, sid, bytes.Length);
            if (!CreateGuardRestrictedToken(identity.AccessToken, 1, 0, IntPtr.Zero, 0, IntPtr.Zero, 1,
                [new GuardSid { Sid = sid }], out var token)) throw new System.ComponentModel.Win32Exception();
            using (token)
            {
                string path = Path.Combine(Path.GetTempPath(), "bird-guard-read-only", "Handoffs");
                WindowsIdentity.RunImpersonated(token, () => UserHandoff.LocalDirectory(path));
            }
            Console.WriteLine("PASS cold restricted-token local fixed-disk guard; no directories or ACLs changed.");
        }
        finally { Marshal.FreeHGlobal(sid); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct GuardSid { public IntPtr Sid; public uint Attributes; }
    [DllImport("advapi32.dll", EntryPoint = "CreateRestrictedToken", SetLastError = true)]
    private static extern bool CreateGuardRestrictedToken(SafeAccessTokenHandle existing, uint flags, uint disableCount, IntPtr disabled,
        uint privilegeCount, IntPtr privileges, uint restrictCount, [In] GuardSid[] restricted, out SafeAccessTokenHandle token);

    internal static async Task TestUserHandoff(bool native = false)
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-handoff-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        int passed = 0;
        void Check(bool condition, string message)
        { if (!condition) throw new InvalidOperationException(message); passed++; Console.WriteLine("PASS " + message); }
        async Task Reject(Func<Task> action, string code)
        {
            try { await action(); }
            catch (HandoffException ex) when (ex.Code == code) { passed++; Console.WriteLine("PASS refusal: " + code); return; }
            throw new InvalidOperationException("Expected handoff refusal: " + code);
        }
        var handlers = new ConcurrentBag<Task>();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var settings = Identity.Create(Path.Combine(root, "host"), port);
        using var certificate = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(root, "host", "host.pfx"), settings.Password, X509KeyStorageFlags.UserKeySet);
        var host = new Host(root, IPAddress.Loopback, true, false, false)
        { handoffTestUser = () => HandoffUser.ForTest(Path.Combine(root, "ordinary-user", "Handoffs")) };
        var connection = new Connection("127.0.0.1", port, settings.Fingerprint, settings.Token);
        var accept = Task.Run(async () =>
        {
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    var tcp = await listener.AcceptTcpClientAsync(lifetime.Token);
                    handlers.Add(host.Serve(tcp, certificate, settings, lifetime.Token, null));
                }
            }
            catch (OperationCanceledException) { }
        });
        try
        {
            var guardStart = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath)?.Equals("dotnet", StringComparison.OrdinalIgnoreCase) == true)
                guardStart.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "brd.dll"));
            guardStart.ArgumentList.Add("handoffselftest"); guardStart.ArgumentList.Add("--guard-probe");
            using (var guard = Process.Start(guardStart)!)
            {
                var output = guard.StandardOutput.ReadToEndAsync(ct); var errors = guard.StandardError.ReadToEndAsync(ct);
                await guard.WaitForExitAsync(ct);
                Check(guard.ExitCode == 0 && (await output).Contains("PASS cold restricted-token") && (await errors).Length == 0,
                    "cold child process validates the path guard while the runtime directory is unreadable to its restricted token");
            }
            string source = Path.Combine(root, "public-sample.bin");
            byte[] bytes = RandomNumberGenerator.GetBytes(1024 * 1024 + 17); await File.WriteAllBytesAsync(source, bytes, ct);
            string hash = Convert.ToHexString(SHA256.HashData(bytes));
            await using var observer = await Remote.Open(connection, ct);
            var target = await observer.GetHandoffTarget(ct);
            UserHandoffRequest Offer() => new(target.TargetId, target.SessionId, target.UserSid, "inbox", Path.GetFileName(source), bytes.Length, hash, Guid.NewGuid());
            async Task<UserHandoffReceipt> Send(UserHandoffRequest offer)
            {
                await using var remote = await Remote.Open(connection, ct);
                await remote.Call(new Request(ViewerRegistry.Register, Text: "CLI handoff test", ClientKind: "cli"), ct);
                return await remote.SendHandoffFile(source, offer, null, ct);
            }
            var offer = Offer(); var receipt = await Send(offer);
            Check(receipt.Sha256 == hash && receipt.Length == bytes.Length && receipt.UserSid == target.UserSid && receipt.SessionId == target.SessionId &&
                File.ReadAllBytes(receipt.Path).SequenceEqual(bytes), "authenticated TLS handoff returns actual saved length/SHA/user/session/path");
            var observed = await observer.GetHandoffStatus(offer, ct);
            Check(observed.State == "observed" && observed.Id == offer.Id && observed.Path == receipt.Path && observed.Bundle == "directory" &&
                observed.Reservation == "file" && observed.Incoming == "missing" && observed.Final == "file",
                "read-only status observes exact committed UUID paths without claiming content verification");
            string[] priorFiles = Directory.GetFiles(target.Root, "*", SearchOption.AllDirectories).Order().ToArray();
            var absent = Offer(); var missing = await observer.GetHandoffStatus(absent, ct);
            Check(missing.Bundle == "missing" && missing.Reservation == "missing" && missing.Incoming == "missing" && missing.Final == "missing" &&
                priorFiles.SequenceEqual(Directory.GetFiles(target.Root, "*", SearchOption.AllDirectories).Order()) &&
                !Directory.Exists(Path.Combine(target.Root, absent.Id.ToString("N"))),
                "status of an absent UUID creates no bundle, reservation or file");
            await Reject(async () => { await observer.GetHandoffStatus(offer with { Name = "../escape" }, ct); }, "invalid_request");
            await Reject(async () => { await observer.GetHandoffStatus(offer with { SessionId = target.SessionId + 1 }, ct); }, "target_changed");
            host.handoffTestStage = value => { if (value == "status_bundle") throw new UnauthorizedAccessException("PRIVATE-STATUS-PATH"); };
            try { await observer.GetHandoffStatus(absent, ct); throw new InvalidOperationException("Status swallowed access denied."); }
            catch (HandoffException ex) when (ex.Code == "handoff_failed")
            {
                Check(ex.Message.Contains("stage=status_bundle") && ex.Message.Contains("category=access_denied") && !ex.Message.Contains("PRIVATE-"),
                    "status access failure returns sanitized error rather than missing-path observations");
            }
            finally { host.handoffTestStage = null; }
            JsonElement Ready(object value) => JsonSerializer.SerializeToElement(value, Wire.Json);
            UserHandoff.ValidateReady(Ready(new { ready = true, offer.Id }), offer.Id);
            await Reject(() => { UserHandoff.ValidateReady(Ready(new { ready = true, id = Guid.NewGuid() }), offer.Id); return Task.CompletedTask; }, "invalid_reply");
            await Reject(() => { UserHandoff.ValidateReady(Ready(new { ready = false, offer.Id }), offer.Id); return Task.CompletedTask; }, "invalid_reply");
            await Reject(() => { UserHandoff.ValidateReady(Ready(new { ready = true }), offer.Id); return Task.CompletedTask; }, "invalid_reply");
            await Reject(() => { UserHandoff.ValidateReceipt(target, offer, receipt with { Path = Path.Combine(root, "other-destination.bin") }); return Task.CompletedTask; }, "invalid_receipt");
            await Reject(() => { UserHandoff.ValidateReceipt(target, offer, receipt with { Sha256 = null! }); return Task.CompletedTask; }, "invalid_receipt");
            await Reject(() => { UserHandoff.ReadReply(Ready(new { ok = false, data = new { } }), "unknown"); return Task.CompletedTask; }, "invalid_reply");
            await Reject(() => { UserHandoff.ReadReply(Ready(new { ok = true, data = "wrong shape" }), "unknown"); return Task.CompletedTask; }, "invalid_reply");
            Check(host.control.Owner is null && host.viewerRegistry.Snapshot(null).Count == 0, "file handoff remains an observer without claiming input or adding a video viewer");
            var human = new ControlLease.Session { DisplayName = "Fixture human controller" };
            host.control.Take(human); await Send(Offer());
            Check(host.control.Owner == human, "ordinary-user handoff succeeds while a human retains input control");
            host.control.Drop(human);
            Check(Directory.GetFiles(Path.Combine(root, "ordinary-user", "Handoffs"), "*", SearchOption.AllDirectories).All(p => !p.Contains("Clipboard", StringComparison.Ordinal)),
                "handoff uses only its inbox, independent of clipboard publication");
            await Reject(async () => { await Send(offer); }, "already_exists");
            Check(File.ReadAllBytes(receipt.Path).SequenceEqual(bytes), "duplicate ID never replaces the saved file");
            await Reject(async () => { await Send(Offer() with { SessionId = target.SessionId + 1 }); }, "target_changed");
            await Reject(async () => { await Send(Offer() with { UserSid = "S-1-5-21-other" }); }, "target_changed");
            await Reject(async () => { await Send(Offer() with { TargetId = new('0', 64) }); }, "target_changed");
            var originalUser = host.handoffTestUser;
            host.handoffTestUser = () => HandoffUser.ForTest(target.Root, "new-logon-same-user-session");
            await Reject(async () => { await Send(Offer()); }, "target_changed");
            host.handoffTestUser = originalUser;
            int userOpens = 0;
            var retainedChange = Offer();
            host.handoffTestUser = () => HandoffUser.ForTest(target.Root,
                Interlocked.Increment(ref userOpens) == 3 ? "retained-new-logon" : null);
            await Reject(async () => { await Send(retainedChange); }, "target_changed");
            host.handoffTestUser = originalUser;
            Check(!Directory.Exists(Path.Combine(target.Root, retainedChange.Id.ToString("N"))) &&
                !File.Exists(Path.Combine(target.Root, ".reserve-" + retainedChange.Id.ToString("N"))),
                "a changed retained-token logon is rejected before any bundle or reservation is created");
            foreach (var diagnostic in new[]
            {
                (Stage: "retained_token", Error: (Exception)new System.ComponentModel.Win32Exception(5, "PRIVATE-TOKEN-DETAIL"), Category: "windows", Native: "; native=5"),
                (Stage: "staging_capacity_lock", Error: (Exception)new IOException("PRIVATE-PATH-DETAIL", unchecked((int)0x80070020)), Category: "io", Native: ""),
                (Stage: "staging_create_incoming", Error: (Exception)new UnauthorizedAccessException("PRIVATE-PATH-DETAIL"), Category: "access_denied", Native: "")
            })
            {
                var refused = Offer();
                host.handoffTestStage = value => { if (value == diagnostic.Stage) throw diagnostic.Error; };
                try
                {
                    await Send(refused);
                    throw new InvalidOperationException("Expected a diagnostic refusal.");
                }
                catch (HandoffException ex) when (ex.Code == "handoff_failed")
                {
                    Check(ex.Delivery == "not_started" && ex.Message.Contains("stage=" + diagnostic.Stage) &&
                        ex.Message.Contains("category=" + diagnostic.Category) && ex.Message.Contains($"hresult=0x{diagnostic.Error.HResult:X8}") &&
                        (diagnostic.Native.Length == 0 || ex.Message.Contains(diagnostic.Native)) &&
                        !ex.Message.Contains("PRIVATE-") && !ex.Message.Contains(target.Root) && !ex.Message.Contains(target.UserSid),
                        "pre-ready " + diagnostic.Stage + " returns bounded OS diagnostics without exception text, paths or user identity");
                }
                finally { host.handoffTestStage = null; }
                Check(!Directory.Exists(Path.Combine(target.Root, refused.Id.ToString("N"))) &&
                    !File.Exists(Path.Combine(target.Root, ".reserve-" + refused.Id.ToString("N"))) && host.transferSlot.CurrentCount == 1,
                    "diagnostic refusal cleans unpublished fixture staging and releases the transfer slot");
            }
            await Reject(async () => { await Send(Offer() with { Destination = @"C:\Windows" }); }, "invalid_request");
            await Reject(async () => { await Send(Offer() with { Sha256 = new('0', 64) }); }, "source_mismatch");
            await Reject(async () => { await Send(Offer() with { Name = "../escape" }); }, "invalid_request");
            await Reject(async () => { await Send(Offer() with { Name = ".incoming" }); }, "invalid_request");
            host.handoffTestSharing = false;
            await Reject(async () => { await observer.GetHandoffTarget(ct); }, "sharing_disabled");
            host.handoffTestSharing = true;
            host.desktopGeneration++;
            await Reject(async () => { await observer.GetHandoffTarget(ct); }, "target_changed");
            host.desktopGeneration--;
            // Bypass the public source-hash check to exercise host-side rejection of corrupt bytes.
            var corrupt = Offer();
            await using (var raw = await Remote.Open(connection, ct))
            {
                await raw.Call(new Request(ViewerRegistry.Register, Text: "Codex transfer fixture", ClientKind: "cli"), ct);
                await raw.Call(new Request(UserHandoff.Send, Handoff: corrupt), ct);
                lock (host.inputGate) Check(host.viewerRegistry.Snapshot(null).CodexTransferring, "host exposes file loading state during an active CLI handoff");
                byte[] wrong = (byte[])bytes.Clone(); wrong[0] ^= 1;
                await raw.HandoffTestWire.WriteAsync(wrong, ct);
                var result = await Wire.Read<JsonElement>(raw.HandoffTestWire, 65536, ct);
                Check(!result.GetProperty("ok").GetBoolean() && result.GetProperty("data").GetProperty("code").GetString() == "hash_mismatch", "host rejects raw byte corruption independently of the CLI check");
            }
            Check(!Directory.Exists(Path.Combine(target.Root, corrupt.Id.ToString("N"))), "hash refusal removes partial data");
            lock (host.inputGate) Check(!host.viewerRegistry.Snapshot(null).CodexTransferring, "hash failure clears file loading state");
            var interrupted = Offer();
            await using (var raw = await Remote.Open(connection, ct))
            {
                await raw.Call(new Request(ViewerRegistry.Register, Text: "Codex interrupted fixture", ClientKind: "codex"), ct);
                await raw.Call(new Request(UserHandoff.Send, Handoff: interrupted), ct);
                await raw.HandoffTestWire.WriteAsync(bytes.AsMemory(0, 1024), ct);
            }
            for (int attempt = 0; attempt < 100 && Directory.Exists(Path.Combine(target.Root, interrupted.Id.ToString("N"))); attempt++) await Task.Delay(20, ct);
            Check(!Directory.Exists(Path.Combine(target.Root, interrupted.Id.ToString("N"))), "disconnect removes incomplete handoff and clears its transfer slot");
            lock (host.inputGate) Check(!host.viewerRegistry.Snapshot(null).CodexTransferring, "interrupted transfer clears file loading state");
            await Send(Offer());
            Check(host.transferSlot.CurrentCount == 1, "later transfer succeeds after interruption");
            var uncertain = Offer(); host.handoffTestDropReceipt = true;
            try { await Send(uncertain); throw new InvalidOperationException("Lost receipt was reported as success."); }
            catch (HandoffException ex) when (ex.Code == "connection_lost" && ex.Delivery == "unknown")
            { Check(File.ReadAllBytes(Path.Combine(target.Root, uncertain.Id.ToString("N"), uncertain.Name)).SequenceEqual(bytes), "lost final receipt reports unknown delivery and preserves committed bytes without retry"); }
            finally { host.handoffTestDropReceipt = false; }
            var revokedPublication = Offer();
            host.handoffTestPublished = _ => host.handoffTestSharing = false;
            try { await Send(revokedPublication); throw new InvalidOperationException("Revoked publication was accepted."); }
            catch (HandoffException ex) when (ex.Code == "sharing_disabled" && ex.Delivery == "unknown")
            {
                Check(File.ReadAllBytes(UserHandoff.SavedPath(target, revokedPublication)).SequenceEqual(bytes) &&
                    File.Exists(Path.Combine(target.Root, ".reserve-" + revokedPublication.Id.ToString("N"))),
                    "revocation after publication reports unknown and retains final bytes and reservation");
            }
            finally { host.handoffTestPublished = null; host.handoffTestSharing = true; }
            await Reject(async () => { await Send(uncertain); }, "already_exists");
            string emptySource = Path.Combine(root, "public-empty.bin"); File.WriteAllBytes(emptySource, []);
            var emptyOffer = Offer() with { Name = Path.GetFileName(emptySource), Length = 0, Sha256 = Convert.ToHexString(SHA256.HashData([])).ToLowerInvariant() };
            await using (var empty = await Remote.Open(connection, ct))
            {
                var saved = await empty.SendHandoffFile(emptySource, emptyOffer, null, ct);
                Check(saved.Length == 0 && new FileInfo(saved.Path).Length == 0 && saved.Sha256.Equals(emptyOffer.Sha256, StringComparison.OrdinalIgnoreCase),
                    "empty files with lowercase SHA complete the ready/verified receipt protocol without sending payload bytes");
            }
            var lostEmpty = emptyOffer with { Id = Guid.NewGuid() }; host.handoffTestDropReceipt = true;
            try
            {
                await using var empty = await Remote.Open(connection, ct);
                await empty.SendHandoffFile(emptySource, lostEmpty, null, ct);
                throw new InvalidOperationException("Lost empty-file receipt was reported as success.");
            }
            catch (HandoffException ex) when (ex.Code == "connection_lost" && ex.Delivery == "unknown")
            { Check(File.Exists(UserHandoff.SavedPath(target, lostEmpty)), "a lost empty-file receipt is unknown delivery, never not-started"); }
            finally { host.handoffTestDropReceipt = false; }
            // Exercise the actual exposed command parser and JSON/progress envelopes in a child process.
            string pairing = Path.Combine(root, "pairing.json"); Identity.ExportSavedConnection(connection, pairing);
            async Task<(int Exit, JsonElement Output, string Progress)> Cli(params string[] args)
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true };
                if (Path.GetFileNameWithoutExtension(Environment.ProcessPath)?.Equals("dotnet", StringComparison.OrdinalIgnoreCase) == true)
                    start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "brd.dll"));
                foreach (var arg in args.Concat(["--connection", pairing])) start.ArgumentList.Add(arg);
                using var process = Process.Start(start)!;
                var output = process.StandardOutput.ReadToEndAsync(ct); var errors = process.StandardError.ReadToEndAsync(ct);
                await process.WaitForExitAsync(ct);
                return (process.ExitCode, JsonDocument.Parse(await output).RootElement.Clone(), await errors);
            }
            var discovered = await Cli("handoff-target");
            Check(discovered.Exit == 0 && discovered.Output.GetProperty("data").GetProperty("targetId").GetString() == target.TargetId,
                "public CLI discovers the selected user/session inbox over TLS");
            string cliId = Guid.NewGuid().ToString();
            string[] arguments = ["handoff-file", "--target", target.TargetId, "--user-session", target.SessionId.ToString(), "--user-sid", target.UserSid,
                "--destination", "inbox", "--id", cliId, "--path", source, "--length", bytes.Length.ToString(), "--sha256", hash];
            var sent = await Cli(arguments);
            if (sent.Exit != 0) throw new InvalidOperationException("Public handoff CLI failed: " + sent.Output.GetRawText());
            if (!sent.Progress.Contains("awaiting_verification")) throw new InvalidOperationException("Public handoff CLI omitted verification progress: " + sent.Progress);
            Check(sent.Exit == 0 && sent.Output.GetProperty("data").GetProperty("sha256").GetString() == hash &&
                sent.Progress.Contains("awaiting_verification") && !sent.Progress.Contains(source) && !sent.Progress.Contains(settings.Token),
                "public CLI verifies supplied files and emits content-free JSONL byte progress on stderr");
            var duplicate = await Cli(arguments);
            Check(duplicate.Exit == 1 && duplicate.Output.GetProperty("data").GetProperty("code").GetString() == "already_exists",
                "public CLI preserves typed no-replace errors");
            var cliStatus = await Cli("handoff-status", "--target", target.TargetId, "--user-session", target.SessionId.ToString(), "--user-sid", target.UserSid,
                "--destination", "inbox", "--id", cliId, "--name", Path.GetFileName(source), "--length", bytes.Length.ToString(), "--sha256", hash);
            Check(cliStatus.Exit == 0 && cliStatus.Progress.Length == 0 && cliStatus.Output.GetProperty("data").GetProperty("state").GetString() == "observed" &&
                cliStatus.Output.GetProperty("data").GetProperty("final").GetString() == "file",
                "public handoff-status CLI uses a basename and explicit recipient without a local source or upload progress");
            using (var missingUser = HandoffUser.ForTest(Path.Combine(root, "absent-user", "Handoffs")))
            {
                var status = UserHandoff.Inspect(missingUser, Offer(), () => { }, _ => { });
                Check(status.Bundle == "missing" && status.Reservation == "missing" && !Directory.Exists(Path.Combine(root, "absent-user")),
                    "status does not create a missing inbox or its parent");
            }
            using (var user = HandoffUser.ForTest(Path.Combine(root, "quota", "Handoffs")))
            {
                await Reject(() => { using var staging = new HandoffStaging(user, Offer(), capacity: 1); return Task.CompletedTask; }, "inbox_full");
                var changed = Offer();
                using (var staging = new HandoffStaging(user, changed))
                {
                    await staging.Output.WriteAsync(bytes, ct);
                    await Reject(() => { staging.Commit(() => throw new HandoffException("target_changed", "test switch")); return Task.CompletedTask; }, "target_changed");
                }
                Check(!Directory.Exists(Path.Combine(user.Root, changed.Id.ToString("N"))), "session or sharing loss before commit discards staged bytes");
                var collision = Offer(); string collisionFile = Path.Combine(user.Root, collision.Id.ToString("N"), collision.Name);
                using (var staging = new HandoffStaging(user, collision))
                {
                    await staging.Output.WriteAsync(bytes, ct); await File.WriteAllTextAsync(collisionFile, "owner's existing file", ct);
                    bool refused = false;
                    try { staging.Commit(() => { }); } catch (IOException) { refused = true; }
                    Check(refused, "a destination created during upload is not replaced");
                }
                Check(File.ReadAllText(collisionFile) == "owner's existing file", "failure cleanup preserves the owner's colliding destination");
                var postPublish = Offer(); string publishedFile = Path.Combine(user.Root, postPublish.Id.ToString("N"), postPublish.Name);
                using (var staging = new HandoffStaging(user, postPublish))
                {
                    await staging.Output.WriteAsync(bytes, ct);
                    await Reject(() =>
                    {
                        staging.Commit(() => { }, () => File.WriteAllText(publishedFile, "changed after publication"));
                        return Task.CompletedTask;
                    }, "hash_mismatch");
                    Check(staging.Published, "publication state survives a final-path verification failure");
                    File.WriteAllText(publishedFile, "owner's replacement after failed verification");
                }
                Check(File.ReadAllText(publishedFile) == "owner's replacement after failed verification" &&
                    File.Exists(Path.Combine(user.Root, ".reserve-" + postPublish.Id.ToString("N"))),
                    "post-publication cleanup never deletes an owner's replacement or its reservation");
                var switched = Offer(); int checks = 0;
                using (var staging = new HandoffStaging(user, switched))
                {
                    await staging.Output.WriteAsync(bytes, ct);
                    await Reject(() =>
                    {
                        staging.Commit(() => { if (++checks == 3) throw new HandoffException("target_changed", "post-publication switch"); });
                        return Task.CompletedTask;
                    }, "target_changed");
                }
                Check(File.Exists(Path.Combine(user.Root, switched.Id.ToString("N"), switched.Name)),
                    "a final target switch retains published bytes for explicit reconciliation");
            }
            host.handoffTestUser = null;
            await using (var old = await Remote.Open(connection, ct))
                await Reject(async () => { await old.GetHandoffTarget(ct); }, "unsupported");
            if (native)
            {
                using var user = HandoffUser.Open();
                Check(user.SessionId == ConsoleWorker.ActiveSession && user.Run(() => !System.Security.Principal.WindowsIdentity.GetCurrent().IsSystem),
                    "native active-console token resolves the current ordinary user without writing to their profile");
                UserHandoff.LocalDirectory(user.Root);
                Check(Path.GetFileName(user.Root) == "Handoffs", "native known-folder discovery selects only the BiRD inbox");
            }
            Console.WriteLine($"User handoff tests passed: {passed}. No live user clipboard, target, ACL, service or workload changed.");
        }
        finally
        {
            lifetime.Cancel(); listener.Stop(); await accept; await Task.WhenAll(handlers).WaitAsync(TimeSpan.FromSeconds(10));
            // Only this unique test-created root is removed; it contains no links.
            Directory.Delete(root, recursive: true);
        }
    }
}

public sealed partial class Remote
{
    internal Stream HandoffTestWire => ssl!;
}
