using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class WorkspaceFeedSelfTest
{
    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-feed-test-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        var now = DateTimeOffset.UtcNow;
        using var store = new NestCollaboration(Path.Combine(root, "collaboration"), () => now);
        Guid alice = Guid.NewGuid(), bob = Guid.NewGuid(), eve = Guid.NewGuid(), other = Guid.NewGuid();
        NestCollaborationReply Call(string owner, NestCollaborationCommand c) => store.Execute(owner, c, _ => true, _ => false);
        Call("alice", new("register", alice, Name: "Alice builder", Thread: "a", Projects: []));
        Call("bob", new("register", bob, Name: "Bob reviewer", Thread: "b", Projects: []));
        Call("eve", new("register", eve, Name: "Private worker", Thread: "e", Projects: []));
        Call("other", new("register", other, Name: "Other private worker", Thread: "o", Projects: []));
        var ids = new List<Guid>();
        for (int i = 0; i < 60; i++)
        {
            now = now.AddSeconds(1); Guid id = Guid.NewGuid(); ids.Add(id);
            Call("alice", new("send", alice, bob, id, Text: "Visible message " + i));
        }
        now = now.AddSeconds(1);
        Guid hidden = Guid.NewGuid(); Call("eve", new("send", eve, other, hidden, Text: "Unrelated private message"));
        var before = store.Backup().Database;
        var feed = store.MessageFeed("alice", false).MessageFeed!;
        Check(feed.Length == 50 && feed.All(e => e.Message.Sender == alice) && feed[0].Message.Id == ids[^1], "owner filtering happens before latest-50 bound");
        Check(feed.All(e => e.SenderName == "Alice builder" && e.RecipientName == "Bob reviewer"), "session names accompany every entry");
        Check(store.MessageFeed("bob", false).MessageFeed!.Length == 50, "recipient account sees incoming messages");
        Check(store.MessageFeed("unknown", false).MessageFeed!.Length == 0, "unrelated account sees no messages");
        Check(store.MessageFeed("eve", false).MessageFeed is [{ Message.Id: var privateId }] && privateId == hidden, "private messages remain scoped to their owners");
        Check(store.MessageFeed("admin", true).MessageFeed![0].Message.Id == hidden, "administrator sees all account messages");
        Check(before.SequenceEqual(store.Backup().Database), "monitoring leaves database bytes unchanged");
        Check(feed.All(e => e.AckId is null && e.Message.State == "queued"), "monitoring creates no receipts or state changes");
        Call("bob", new("inbox", bob));
        Check(store.MessageFeed("alice", false).MessageFeed![0].AckId is null, "fetching a queued inbox is not invented as a read receipt");
        Call("bob", new("receipt", bob, Id: ids[^1], State: "accepted", ExpectedState: "queued"));
        var accepted = store.MessageFeed("alice", false).MessageFeed![0];
        Check(accepted.AckId is not null && accepted.Message.State == "accepted", "next snapshot exposes the real acknowledgment");
        Call("bob", new("receipt", bob, Id: ids[^1], State: "completed", ExpectedState: "accepted", Text: "Reviewed"));
        var completed = store.MessageFeed("alice", false).MessageFeed![0];
        Check(completed.AckId == accepted.AckId && completed.Message.Result == "Reviewed" && completed.Message.State == "completed", "state-only updates preserve acknowledgment and expose result");
        now = now.AddDays(8); before = store.Backup().Database;
        Check(store.MessageFeed("admin", true).MessageFeed!.Length == 0, "feed observes existing retention boundary");
        Check(before.SequenceEqual(store.Backup().Database), "monitoring does not prune expired records");

        using var accounts = new NestAccounts(Path.Combine(root, "accounts.bin"));
        NestReply Execute(NestCommand c, string? token, int expected = 200)
        {
            var reply = accounts.Execute(c, token, "feed-test");
            Check(reply.Status == expected, c.Op + " account authorization"); return reply.Reply;
        }
        Execute(new("message-feed"), null, 401); Execute(new("activity-feed"), null, 401);
        var a = Execute(new("register", "feed-alice", "synthetic-feed-alice-password"), null).Login!;
        var b = Execute(new("register", "feed-bob", "synthetic-feed-bob-password"), null).Login!;
        var admin = Execute(new("register", "feed-admin", "synthetic-feed-admin-password"), null).Login!;
        accounts.Admin(new("role", admin.Username, "Admin"));
        accounts.Admin(new("collaboration-enable", a.Username)); accounts.Admin(new("collaboration-enable", b.Username));
        NestReply Collaborate(string token, NestCollaborationCommand c) => Execute(new("collaboration", Collaboration: c), token);
        Guid aa = Guid.NewGuid(), bb = Guid.NewGuid();
        Collaborate(a.Token, new("register", aa, Name: "Account A session", Thread: "a", Projects: []));
        Collaborate(b.Token, new("register", bb, Name: "Account B session", Thread: "b", Projects: []));
        Collaborate(a.Token, new("send", aa, bb, Guid.NewGuid(), Text: "Account authorization fixture"));
        Check(Execute(new("message-feed"), a.Token).Collaboration!.MessageFeed!.Length == 1, "ordinary account sees its messages");
        Check(Execute(new("message-feed"), b.Token).Collaboration!.MessageFeed!.Length == 1, "recipient account authorization");
        Check(Execute(new("message-feed"), admin.Token).Collaboration!.MessageFeed!.Length == 1, "Admin role needs no collaboration permission to monitor");
        var c = Execute(new("register", "feed-outsider", "synthetic-feed-outsider-password"), null).Login!;
        Check(Execute(new("message-feed"), c.Token).Collaboration!.MessageFeed!.Length == 0, "ordinary account cannot request administrator visibility");
        string toolId = Guid.NewGuid().ToString("N");
        Execute(new("list", ToolActivity: new(toolId, "mcp", "bird_status")), a.Token);
        Check(Execute(new("activity-feed"), a.Token).RecentCodexTriggers!.Length == 1, "own activity visible");
        Check(Execute(new("activity-feed"), c.Token).RecentCodexTriggers!.Length == 0, "other account tool activity remains private");
        Check(Execute(new("activity-feed"), admin.Token).RecentCodexTriggers!.Length == 1, "administrator activity visibility");
        Check(accounts.LocalViewer(new("message-feed")).Item2.Collaboration!.MessageFeed!.Length == 1, "authenticated loopback adapter provides administrator monitoring");
        Console.WriteLine("Workspace feed authorization and no-mutation checks passed.");
    }
    private static void Check(bool ok, string label) { if (!ok) throw new Exception(label); Console.WriteLine("PASS " + label); }
}

