using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestHumanReplySelfTest
{
    internal static async Task Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-human-replies-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        string path = Path.Combine(root, "accounts.bin");
        using var accounts = new NestAccounts(path);
        NestReply Execute(NestCommand command, string? token, int expected = 200)
        {
            var result = accounts.Execute(command, token, "human-reply-test");
            Check(result.Status == expected, command.Op + " returns " + expected); return result.Reply;
        }
        NestLogin Register(string name, string role = "User")
        {
            var login = Execute(new("register", name, "synthetic-human-reply-password"), null).Login!;
            if (role != "User") accounts.Admin(new("role", name, role));
            accounts.Admin(new("collaboration-enable", name)); return login;
        }
        NestLogin alice = Register("reply-alice"), bob = Register("reply-bob", "Codex"), eve = Register("reply-eve"), admin = Register("reply-admin", "Admin");
        Guid aa = Guid.NewGuid(), bb = Guid.NewGuid(), ee = Guid.NewGuid(), dd = Guid.NewGuid();
        NestCollaborationReply C(NestLogin login, NestCollaborationCommand command, int expected = 200) => Execute(new("collaboration", Collaboration: command), login.Token, expected).Collaboration!;
        void Agent(NestLogin login, Guid id) => C(login, new("register", id, Name: login.Username + " Codex session", Thread: Guid.NewGuid().ToString(), Projects: []));
        Agent(alice, aa); Agent(bob, bb); Agent(eve, ee); Agent(admin, dd);
        Guid original = Guid.NewGuid(); C(alice, new("send", aa, bb, original, Text: "Original account-scoped message"));
        var request = new NestHumanReply(original, bb, Guid.NewGuid(), "Human reply to the selected session.");
        NestMessageReceipt Reply(NestLogin login, NestHumanReply r, int expected = 200) => Execute(new("message-reply", HumanReply: r), login.Token, expected).Collaboration?.MessageReceipt!;
        NestMessageReceipt Lookup(NestLogin login, Guid id) => Execute(new("message-reply-receipt", Id: id), login.Token).Collaboration!.MessageReceipt!;
        Execute(new("message-reply", HumanReply: request), null, 401);
        Execute(new("message-reply-receipt", Id: request.RequestId), null, 401);
        Reply(eve, request, 404); Reply(bob, request, 403);
        Reply(alice, request with { Recipient = ee }, 403);
        Reply(alice, request with { OriginalMessage = Guid.NewGuid() }, 404);
        Reply(alice, request with { RequestId = Guid.Empty }, 400);
        Reply(alice, request with { Text = " " }, 400);
        Check(Lookup(alice, request.RequestId).DeliveryState == "unknown", "read-only unknown lookup creates no reply");
        // Feed visibility, rather than collaboration enrollment or a selected Codex session, authorizes the human reply.
        accounts.Admin(new("collaboration-disable", alice.Username));
        Check(Reply(alice, request) == new NestMessageReceipt(request.RequestId, "queued"), "human sends using existing account without registering or impersonating a chat");
        var feed = Execute(new("message-feed"), alice.Token).Collaboration!.MessageFeed!;
        var sent = feed.Single(e => e.Message.Id == request.RequestId);
        Check(sent.SenderName == "Human · " + alice.Username && sent.Message.SenderOwner == alice.Username && sent.Message.SenderKind == "human" && sent.Message.InReplyTo == original && sent.Message.Sender != aa,
            "reply has authoritative human identity and original-message link");
        Check(feed.Single(e => e.Message.Id == original).Message.State == "queued" && feed.Single(e => e.Message.Id == original).AckId is null,
            "replying never marks the original read or acknowledged");
        var inbox = C(bob, new("inbox", bb)).Messages!;
        Check(inbox.Any(m => m.Id == request.RequestId && m.SenderKind == "human"), "existing recipient receives the human reply even when author has no Codex collaboration enrollment");
        Check(C(bob, new(NestCollaborationProtocol.InboxStatusLookup, bb)).InboxStatus!.Waiting.Contains(request.RequestId), "human reply is visible to normal inbox alert polling");
        Check(Reply(alice, request).DeliveryState == "queued" && Execute(new("message-feed"), alice.Token).Collaboration!.MessageFeed!.Count(e => e.Message.Id == request.RequestId) == 1,
            "exact UUID retry is idempotent");
        Reply(alice, request with { Text = "Changed content" }, 409);
        Reply(admin, request, 409);
        accounts.Admin(new("collaboration-enable", alice.Username));
        var anotherOriginal = Guid.NewGuid(); C(bob, new("send", bb, aa, anotherOriginal, Text: "Other original"));
        Reply(alice, request with { OriginalMessage = anotherOriginal }, 409);
        Check(Lookup(eve, request.RequestId).DeliveryState == "unknown" && Lookup(admin, request.RequestId).DeliveryState == "unknown", "even administrators cannot inspect another author's reply-send receipt");
        Check(Execute(new("message-feed"), eve.Token).Collaboration!.MessageFeed!.Length == 0, "reply operation never broadens ordinary message visibility");
        C(bob, new("receipt", bb, Id: request.RequestId, State: "accepted", ExpectedState: "queued"));
        var ack = Lookup(alice, request.RequestId);
        Check(ack.DeliveryState == "delivered" && ack.AckId is not null, "read-only lookup reports only a real recipient acknowledgment");
        accounts.Admin(new("collaboration-enable", alice.Username));
        C(alice, new("send", sent.Message.Sender, bb, Guid.NewGuid(), Text: "Impersonated human"), 403);
        C(alice, new("register", aa, Name: "Spoof", Thread: "@human/spoof", Projects: []), 403);
        Check(C(bob, new("directory")).Agents!.Single(a => a.Id == sent.Message.Sender).Kind == "human", "directory distinguishes managed human senders from Codex sessions");
        // Bots can answer the actual human sender, without selecting or impersonating one of that user's chats.
        Guid response = Guid.NewGuid(); C(bob, new("send", bb, sent.Message.Sender, response, Text: "Reply to the human"));
        Check(Execute(new("message-feed"), alice.Token).Collaboration!.MessageFeed!.Any(e => e.Message.Id == response), "agent responses reach the human account's existing feed");
        Guid localId = Guid.NewGuid(); var local = accounts.LocalViewer(new("message-reply", HumanReply: request with { RequestId = localId }));
        Check(local.Item1 == 200 && local.Item2.Collaboration!.MessageReceipt!.MessageId == localId, "explicit local administration context may send a general reply");
        var localMessage = Execute(new("message-feed"), admin.Token).Collaboration!.MessageFeed!.Single(e => e.Message.Id == localId);
        Check(localMessage.SenderName == "Human · local Nest administrator" && localMessage.Message.SenderOwner == NestCollaboration.LocalHumanOwner && localMessage.Message.SenderKind == "human",
            "local administrator is clearly attributed without inventing a Nest login");
        Check(C(bob, new("inbox", bb)).Messages!.Any(m => m.Id == localId), "local-administration human reply reaches the recipient");
        TestJobs(alice, bob, eve, admin, aa, bb, dd);
        // Simulate a lost reply after the server committed it: caller adapter sends only once, then uses lookup.
        int sends = 0, reads = 0; Guid uncertain = Guid.NewGuid();
        Task<NestReply> LostResponse(NestCommand c, CancellationToken ct)
        {
            var result = Execute(c, alice.Token);
            if (c.Op == "message-reply") { sends++; throw new IOException("Simulated lost response"); }
            reads++; return Task.FromResult(result);
        }
        try { await NestHumanReplyClient.Send(LostResponse, original, bb, uncertain, "Uncertain send fixture", default); throw new Exception("Expected lost response"); }
        catch (IOException) { }
        Check((await NestHumanReplyClient.Lookup(LostResponse, uncertain, default)).DeliveryState == "queued" && sends == 1 && reads == 1,
            "uncertain client send never auto-resends and resolves through read-only UUID lookup");
        string databasePath = Path.Combine(root, "Collaboration", "collaboration.db");
        using (var db = new NestSqlite(databasePath))
        {
            string[] before = db.Query("SELECT state,updated FROM messages ORDER BY id").Select(r => string.Join("|", r)).ToArray();
            long cursor = db.Number("SELECT COALESCE(MAX(cursor),0) FROM events");
            Lookup(alice, uncertain); Lookup(alice, Guid.NewGuid());
            Check(before.SequenceEqual(db.Query("SELECT state,updated FROM messages ORDER BY id").Select(r => string.Join("|", r))) && cursor == db.Number("SELECT COALESCE(MAX(cursor),0) FROM events"),
                "known and unknown receipt queries mutate neither message state nor events");
        }
        using (var restarted = new NestCollaboration(Path.Combine(root, "Collaboration")))
        {
            Check(restarted.HumanReplyReceipt(alice.Username, uncertain).DeliveryState == "queued", "reply request receipts survive collaboration-store restart");
            var restored = restarted.MessageFeed(alice.Username, false).MessageFeed!.Single(e => e.Message.Id == uncertain);
            Check(restored.Message.SenderKind == "human" && restored.Message.InReplyTo == original, "human identity and reply relation survive restart");
        }
        Console.WriteLine("Human reply authorization, scope, identity and idempotency tests passed.");

        void TestJobs(NestLogin a, NestLogin b, NestLogin outsider, NestLogin administrator, Guid aAgent, Guid bAgent, Guid adminAgent)
        {
            var tag = "HUMAN-REPLY-JOB";
            var details = new NestWorkDetails("Human reply scope", Repository: "https://github.com/example/bird", BaseCommit: new string('A', 40));
            var job = C(a, new("job-create", aAgent, Id: Guid.NewGuid(), JobTag: tag, Work: new(Guid.NewGuid(), Details: details, Participants: [b.Username], Project: "bird"))).Jobs!.Single();
            Guid scoped = Guid.NewGuid(); C(a, new("send", aAgent, bAgent, scoped, Text: "Scoped original", JobTag: tag));
            Guid replyId = Guid.NewGuid(); Reply(a, new(scoped, bAgent, replyId, "Scoped human reply"));
            Check(Execute(new("message-feed"), a.Token).Collaboration!.MessageFeed!.Single(e => e.Message.Id == replyId).Message.JobTag == tag,
                "server preserves the original job scope without a caller override");
            Reply(administrator, new(scoped, bAgent, Guid.NewGuid(), "Admin without job membership"), 404);
            Reply(outsider, new(scoped, bAgent, Guid.NewGuid(), "Outsider"), 404);
            Check(accounts.LocalViewer(new("message-reply", HumanReply: new(scoped, bAgent, Guid.NewGuid(), "Local administrator without job membership"))).Item1 == 404,
                "local administrator visibility grants no implicit job access");
            C(b, new("receipt", bAgent, Id: replyId, State: "accepted", ExpectedState: "queued", JobTag: tag));
            Check(Lookup(a, replyId).AckId is not null, "scoped reply receipt honors existing author job membership");
            C(a, new("job-members", aAgent, Id: job.Id, JobTag: tag, Work: new(Guid.NewGuid(), job.Revision, Participants: [])));
            Reply(a, new(scoped, bAgent, Guid.NewGuid(), "Recipient removed from job"), 404);
        }
    }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); Console.WriteLine("PASS " + message); }
}
