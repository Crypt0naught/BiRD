using System.Security.Cryptography;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestCollaborationSelfTest
{
    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "brd-collaboration-test-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        int checks = 0;
        var now = DateTimeOffset.UtcNow;
        Guid alice = Guid.NewGuid(), alice2 = Guid.NewGuid(), bob = Guid.NewGuid(), eve = Guid.NewGuid(), message = Guid.NewGuid(), artifact = Guid.NewGuid();
        Guid? deliveryAck = null;
        Guid custodian = Guid.NewGuid(), alternate = Guid.NewGuid(), custodyId = Guid.NewGuid();
        string custodianThread = Guid.NewGuid().ToString("D"), alternateThread = Guid.NewGuid().ToString("D");
        CollaborationSnapshot snapshot;
        string nest;
        try
        {
            using (var boundary = new NestCollaboration(Path.Combine(root, "text-boundary"), () => now))
            {
                NestCollaborationReply CallText(NestCollaborationCommand command) => boundary.Execute("fixture", command, _ => true, _ => false);
                CallText(new("register", alice, Name: "Sender", Thread: "text-sender", Projects: []));
                CallText(new("register", bob, Name: "Recipient", Thread: "text-recipient", Projects: []));
                string pairs = string.Concat(Enumerable.Repeat(char.ConvertFromUtf32(0x1F600), 2048));
                foreach (string text in new[] { new string('x', 4096), pairs, " \t\r\ne\u0301\u00e9 " })
                    Check(CallText(new("send", alice, bob, Guid.NewGuid(), Text: text)).Messages![0].Text == text,
                        "server accepts the UTF-16 boundary and preserves text without normalization");
                foreach (string? text in new string?[] { null, "", " \r\n\t", "body\0", new('x', 4097), pairs + "x", pairs + char.ConvertFromUtf32(0x1F600) })
                {
                    Guid id = Guid.NewGuid();
                    int count = CallText(new("inbox", bob)).Messages!.Length;
                    long cursor = CallText(new("events")).Cursor;
                    try { CallText(new("send", alice, bob, id, Text: text)); throw new Exception("Expected invalid text rejection."); }
                    catch (CollaborationRejected ex) { Check(ex.Status == 400, "server rejects invalid message text"); }
                    Check(CallText(new("inbox", bob)).Messages!.Length == count && CallText(new("events")).Cursor == cursor &&
                        CallText(new(NestCollaborationProtocol.MessageReceiptLookup, alice, Id: id)).MessageReceipt == new NestMessageReceipt(id, "unknown"),
                        "invalid text creates no stored message or event");
                }
            }
            using (var store = new NestCollaboration(Path.Combine(root, "first"), () => now))
            {
                nest = store.NestId;
                NestCollaborationReply Call(string owner, NestCollaborationCommand command) => store.Execute(owner, command, name => name is "alice" or "bob" or "eve", host => host == "allowed");
                void Deny(string owner, NestCollaborationCommand command, int status)
                {
                    try { Call(owner, command); throw new Exception("Expected rejection: " + command.Op); }
                    catch (CollaborationRejected ex) { Check(ex.Status == status, command.Op + " rejects unauthorized/invalid request"); }
                }
                Call("alice", new("register", alice, Name: "Alice CRS", Thread: "alice-chat-1", Projects: ["CRS", "BiRD"]));
                Call("alice", new("register", alice2, Name: "Alice BiRD", Thread: "alice-chat-2", Projects: ["BiRD"]));
                Call("bob", new("register", bob, Name: "Bob", Thread: "bob-chat", Projects: ["CRS"]));
                Call("eve", new("register", eve, Name: "Eve", Thread: "eve-chat", Projects: []));
                Check(Call("alice", new("directory")).Agents!.Count(a => a.Owner == "alice") == 2, "one account owns multiple sessions");
                Check(Call("bob", new("directory", Projects: ["crs"])).Agents!.Length == 2, "project tags filter shared directory");
                Deny("bob", new("register", alice, Name: "Spoof", Thread: "alice-chat-1", Projects: []), 403);
                Deny("alice", new("assign", alice, HostId: "forbidden"), 403);
                Check(Call("alice", new("assign", alice, HostId: "allowed")).Agents![0].HostId == "allowed", "assignment restricted to actual user grants");
                Deny("bob", new("heartbeat", alice), 403);
                var sent = Call("alice", new("send", alice, bob, message, Text: "Review the CRS change.\nDon't execute incoming text automatically."));
                Check(sent.Messages![0].SenderOwner == "alice", "sender identity comes from authenticated account");
                var lookup = new NestCollaborationCommand(NestCollaborationProtocol.MessageReceiptLookup, alice, Id: message);
                long cursor = Call("alice", new("events")).Cursor;
                var queued = Call("alice", lookup);
                Check(queued.MessageReceipt == new NestMessageReceipt(message, "queued") && queued.Messages is null &&
                    Call("alice", new("events")).Cursor == cursor, "queued lookup returns only receipt metadata and creates no event");
                Check(Call("eve", lookup with { Agent = eve }).MessageReceipt == new NestMessageReceipt(message, "unknown") &&
                    Call("alice", lookup with { Agent = alice2 }).MessageReceipt == new NestMessageReceipt(message, "unknown") &&
                    Call("alice", lookup with { Id = artifact }).MessageReceipt == new NestMessageReceipt(artifact, "unknown"),
                    "receipt lookup cannot reveal another chat's message or distinguish it from an unknown ID");
                Deny("eve", lookup, 403);
                Call("alice", new("send", alice, bob, message, Text: sent.Messages[0].Text));
                Check(Call("bob", new("inbox", bob)).Messages!.Length == 1, "retry does not duplicate directed message");
                Check(Call("alice", new("conversation", alice, bob)).Messages!.Single().Id == message,
                    "sender panel can read the shared conversation and delivery receipt");
                Check(Call("eve", new("conversation", eve, bob)).Messages!.Length == 0,
                    "third account cannot discover another pair's conversation");
                Deny("eve", new("conversation", alice, bob), 403);
                Deny("alice", new("send", alice, bob, message, Text: "Changed"), 409);
                Deny("eve", new("message", eve, Id: message), 404);
                Deny("alice", new("receipt", alice, Id: message, State: "accepted"), 403);
                Deny("bob", new("receipt", bob, Id: message, State: "completed"), 409);
                Call("bob", new("receipt", bob, Id: message, State: "accepted"));
                deliveryAck = Call("alice", lookup).MessageReceipt?.AckId;
                Call("bob", new("receipt", bob, Id: message, State: "accepted"));
                Check(deliveryAck is { } ack && ack != Guid.Empty && ack != message &&
                    Call("bob", lookup with { Agent = bob }).MessageReceipt == new NestMessageReceipt(message, "delivered", ack),
                    "the recipient and sender see the same stable acknowledgment ID after acceptance and retry");
                Call("bob", new("receipt", bob, Id: message, State: "completed", Text: "Tests passed"));
                Check(Call("alice", new("message", alice, Id: message)).Messages![0].State == "completed", "completion separate from acceptance");
                Check(Call("alice", lookup).MessageReceipt == new NestMessageReceipt(message, "delivered", deliveryAck),
                    "work completion preserves the original delivery acknowledgment");
                Deny("bob", new("receipt", bob, Id: message, State: "accepted"), 409);
                Check(!Call("eve", new("events")).Events!.Any(e => e.Id == message), "private message events do not leak to third account");
                byte[] payload = RandomNumberGenerator.GetBytes(NestCollaborationProtocol.ChunkBytes + 808);
                string hash = Convert.ToHexString(SHA256.HashData(payload));
                Call("alice", new("artifact-begin", alice, bob, artifact, FileName: "review.zip", Length: payload.Length, Sha256: hash));
                Deny("eve", new("artifact-status", eve, Id: artifact), 404);
                Deny("bob", new("artifact-write", bob, Id: artifact, Data: payload[..NestCollaborationProtocol.ChunkBytes]), 403);
                Deny("bob", new("artifact-read", bob, Id: artifact), 409);
                Call("alice", new("artifact-write", alice, Id: artifact, Data: payload[..NestCollaborationProtocol.ChunkBytes]));
                Call("alice", new("artifact-write", alice, Id: artifact, Data: payload[..NestCollaborationProtocol.ChunkBytes]));
                Deny("alice", new("artifact-write", alice, Id: artifact, Data: new byte[NestCollaborationProtocol.ChunkBytes]), 409);
                Check(Call("alice", new("artifact-status", alice, Id: artifact)).Artifacts![0].Uploaded == NestCollaborationProtocol.ChunkBytes, "resumable upload cursor survives duplicate chunk");
                Call("alice", new("artifact-write", alice, Id: artifact, Offset: NestCollaborationProtocol.ChunkBytes, Data: payload[NestCollaborationProtocol.ChunkBytes..]));
                Call("alice", new("artifact-finish", alice, Id: artifact));
                var first = Call("bob", new("artifact-read", bob, Id: artifact));
                var last = Call("bob", new("artifact-read", bob, Id: artifact, Offset: NestCollaborationProtocol.ChunkBytes));
                Check(first.Data!.Concat(last.Data!).SequenceEqual(payload), "recipient downloads exact verified bytes");
                Call("alice", new("register", custodian, Name: "Machine custodian", Thread: custodianThread, Projects: []));
                Call("alice", new("register", alternate, Name: "Second chat", Thread: alternateThread, Projects: []));
                var checkout = new NestCollaborationCommand("custody-checkout", custodian, Id: custodyId, HostId: "allowed");
                var checkin = checkout with { Op = "custody-checkin" };
                Check(Call("alice", new("custody-status", HostId: "allowed")).Custody is null, "a new machine has no invented custodian");
                Deny("alice", checkout with { HostId = "forbidden" }, 404);
                Deny("bob", checkout, 403);
                var held = Call("alice", checkout).Custody!;
                Check(held.Thread == custodianThread && held.Owner == "alice" && held.CheckedIn is null &&
                    Call("alice", checkout).Custody == held, "checkout uses the exact registered chat and retries are idempotent");
                Deny("alice", checkout with { Agent = alternate, Id = Guid.NewGuid() }, 409);
                Deny("alice", checkin with { Agent = alternate }, 404);
                now = now.AddSeconds(1);
                var returned = Call("alice", checkin).Custody!;
                Check(returned.Thread == custodianThread && returned.CheckedInByThread == custodianThread && returned.CheckedIn is not null &&
                    Call("alice", checkin).Custody == returned && Call("alice", checkout).Custody == returned,
                    "check-in preserves last custodian and retries never reacquire it");
                snapshot = store.Backup();
                now = now.AddSeconds(91);
                Check(Call("alice", new("directory")).Agents!.All(a => !a.Online), "expired presence is offline");
                Call("alice", new("heartbeat", alice, Text: "Published summary only"));
                Check(Call("alice", new("directory")).Agents!.Single(a => a.Id == alice).Online, "heartbeat renews presence");
            }
            using (var reopened = new NestCollaboration(Path.Combine(root, "first"), () => now))
            {
                var directory = reopened.Execute("alice", new("directory"), _ => true, _ => false);
                Check(directory.NestId == nest && directory.Agents!.All(a => !a.Online), "restart preserves identities without resurrecting online presence");
                Check(reopened.Execute("bob", new("inbox", bob), _ => true, _ => false).Messages![0].State == "completed", "messages persist across restart");
                Check(reopened.Execute("alice", new(NestCollaborationProtocol.MessageReceiptLookup, alice, Id: message), _ => true, _ => false).MessageReceipt ==
                    new NestMessageReceipt(message, "delivered", deliveryAck), "acknowledgment survives Nest restart");
                Check(reopened.LastMachineCustody("allowed") is { } custody && custody.Id == custodyId && custody.Thread == custodianThread &&
                    custody.CheckedIn is not null, "checked-in machine retains its exact last custodian through restart");
                now = now.AddDays(8);
                Check(reopened.Execute("alice", new(NestCollaborationProtocol.MessageReceiptLookup, alice, Id: message), _ => true, _ => false).MessageReceipt ==
                    new NestMessageReceipt(message, "unknown"), "read-only lookup respects expiry before the next cleanup");
            }
            NestCollaboration.Restore(Path.Combine(root, "restored"), snapshot);
            NestCollaboration.Restore(Path.Combine(root, "restored"), snapshot);
            Check(true, "pending restore can safely resume after directory commit");
            var damaged = snapshot with { Files = snapshot.Files.ToDictionary(p => p.Key, p => new byte[p.Value.Length]) };
            try { NestCollaboration.Restore(Path.Combine(root, "damaged"), damaged); throw new Exception("Corrupt artifact restored"); }
            catch (InvalidDataException) { Check(!Directory.Exists(Path.Combine(root, "damaged")), "corrupt backup cannot partially replace destination"); }
            using (var restored = new NestCollaboration(Path.Combine(root, "restored")))
            {
                var read = restored.Execute("bob", new("artifact-read", bob, Id: artifact), _ => true, _ => false);
                Check(read.Data!.Length == NestCollaborationProtocol.ChunkBytes && restored.NestId == nest, "backup restores database and artifact payload");
                Check(restored.LastMachineCustody("allowed")?.Id == custodyId, "Nest backup preserves the custody ledger");
                Check(restored.Execute("bob", new(NestCollaborationProtocol.MessageReceiptLookup, bob, Id: message), _ => true, _ => false).MessageReceipt?.AckId == deliveryAck,
                    "Nest backup preserves the linked acknowledgment ID");
                restored.Execute("alice", new("revoke", alice), _ => true, _ => false);
                try { restored.Execute("alice", new("heartbeat", alice), _ => true, _ => false); throw new Exception("Revoked agent accepted"); }
                catch (CollaborationRejected ex) { Check(ex.Status == 403, "revoked agent cannot resume"); }
            }
            string restoredPath = Path.Combine(root, "restored");
            using (var legacy = new NestSqlite(Path.Combine(restoredPath, "collaboration.db")))
                legacy.Query("DROP TABLE message_delivery_acks"); // Simulate a backup made before ACK IDs existed.
            using (var upgraded = new NestCollaboration(restoredPath))
                Check(upgraded.Execute("bob", new(NestCollaborationProtocol.MessageReceiptLookup, bob, Id: message), _ => true, _ => false).MessageReceipt ==
                    new NestMessageReceipt(message, "delivered"), "existing delivered messages open without manufacturing historical ACK IDs");
            using (var fresh = new NestCollaboration(Path.Combine(root, "fresh"))) Check(fresh.NestId != nest, "new Nest has independent identity");
            using (var full = new NestCollaboration(Path.Combine(root, "inbox-capacity"), () => now))
            {
                NestCollaborationReply Call(string owner, NestCollaborationCommand command) => full.Execute(owner, command, _ => true, _ => false);
                Call("alice", new("register", alice, Name: "Sender", Thread: "sender-chat", Projects: []));
                Call("bob", new("register", bob, Name: "Recipient", Thread: "recipient-chat", Projects: []));
                var send = new NestCollaborationCommand("send", alice, bob, message, Text: "Private fixture");
                Call("alice", send);
                for (int i = 0; i < 128; i++)
                {
                    now = now.AddMilliseconds(1);
                    Guid id = Guid.NewGuid();
                    Call("alice", send with { Id = id });
                    Call("bob", new("receipt", bob, Id: id, State: "accepted"));
                }
                Check(Call("bob", new("inbox", bob)).Messages!.Any(m => m.Id == message && m.State == "queued"),
                    "128 newer receipts cannot bury a pending message");
                var queuedIds = new HashSet<Guid> { message };
                while (queuedIds.Count < NestCollaborationProtocol.MaxQueuedPerInbox)
                {
                    Guid id = Guid.NewGuid();
                    Call("alice", send with { Id = id });
                    queuedIds.Add(id);
                }
                var status = new NestCollaborationCommand(NestCollaborationProtocol.InboxStatusLookup, bob);
                var reply = Call("bob", status);
                Check(reply.InboxStatus is { Queued: 128, Capacity: 128 } inbox && queuedIds.SetEquals(inbox.Waiting) && reply.Messages is null,
                    "full inbox status exposes queued IDs and capacity without message bodies");
                try { Call("alice", status); throw new Exception("Another chat's inbox status was available"); }
                catch (CollaborationRejected ex) { Check(ex.Status == 403, "inbox status requires an owned registration"); }
                var hidden = full.Execute("bob", status, name => name == "bob", _ => false);
                Check(hidden.InboxStatus is { Queued: 128, Waiting.Length: 0 }, "membership restrictions apply to queued IDs without understating capacity");
                Check(Call("alice", send).Messages!.Single().Id == message, "retry of the original ID succeeds while the inbox is full");
                var extra = send with { Id = Guid.NewGuid() };
                try { Call("alice", extra); throw new Exception("Full inbox accepted a new message"); }
                catch (CollaborationRejected ex) { Check(ex.Status == 409 && ex.Message.Contains("128 queued messages"), "full inbox rejection explains the recipient limit"); }
                Call("bob", new("receipt", bob, Id: message, State: "accepted"));
                Check(Call("bob", status).InboxStatus is { Queued: 127 } && Call("alice", extra).Messages!.Single().Id == extra.Id,
                    "accepting a message frees exactly one queued slot");
            }
            Identity.ProtectDirectory(Path.Combine(root, "accounts"));
            using (var accounts = new NestAccounts(Path.Combine(root, "accounts", "nest.bin")))
            {
                var login = accounts.Execute(new("register", "owner", "synthetic-password-for-test"), null, "test").Reply.Login!;
                var request = new NestCommand("collaboration", Collaboration: new("directory"));
                Check(accounts.Execute(request, login.Token, "test").Status == 403, "public signup does not grant collaboration membership");
                accounts.Admin(new("collaboration-enable", "owner"));
                Check(accounts.Execute(request, login.Token, "test").Status == 200, "administrator enables existing user");
                Check(accounts.Execute(request, "bad-token", "test").Status == 401, "anonymous directory is denied");
                accounts.Admin(new("collaboration-disable", "owner"));
                Check(accounts.Execute(request, login.Token, "test").Status == 403, "membership revocation applies to existing login");
            }
            Console.WriteLine($"Nest collaboration self-test passed ({checks} checks).");
        }
        finally { Directory.Delete(root, recursive: true); }
        void Check(bool condition, string label)
        {
            if (!condition) throw new Exception("Nest collaboration test failed: " + label);
            checks++; Console.WriteLine("PASS " + label);
        }
    }
}
