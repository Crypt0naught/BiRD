using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestScopedMessageSelfTest
{
    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-scoped-message-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string tag = "review-windows194-first-observer-clr-build-provenance-source";
            Guid sender = Guid.NewGuid(), recipient = Guid.NewGuid(), outsider = Guid.NewGuid();
            using (var store = new NestCollaboration(Path.Combine(root, "current")))
            {
                NestCollaborationReply Call(string owner, NestCollaborationCommand c) => store.Execute(owner, c, _ => true, _ => false);
                foreach (var (owner, agent) in new[] { ("alice", sender), ("bob", recipient), ("eve", outsider) })
                    Call(owner, new("register", agent, Name: owner, Thread: Guid.NewGuid().ToString(), Projects: []));
                void Job(string name) => Call("alice", new("job-create", sender, Id: Guid.NewGuid(), JobTag: name,
                    Work: new(Guid.NewGuid(), Details: new("Scoped send fixture"), Project: "bird", Participants: ["bob"])));
                Job(tag); Job("OTHER-SCOPE");
                string longest = "A" + new string('x', 63); Job(longest);
                Check(Call("alice", new("send", sender, recipient, Guid.NewGuid(), Text: "Boundary length fixture", JobTag: longest)).Messages is [{ State: "queued" }],
                    "an existing 64-character job tag remains a valid scoped send");
                Guid id = Guid.NewGuid();
                Check(Call("alice", new("send", sender, recipient, id, Text: "Exact scoped fixture body", JobTag: tag)).Messages is
                    [{ State: "queued", JobTag: "REVIEW-WINDOWS194-FIRST-OBSERVER-CLR-BUILD-PROVENANCE-SOURCE" }],
                    "the 60-character tag sends successfully for existing scoped members and normalizes case");
                NestCollaborationCommand Lookup(string? scope) => new(NestCollaborationProtocol.MessageReceiptLookup, sender, Id: id, JobTag: scope);
                Check(Call("alice", Lookup(tag.ToUpperInvariant())).MessageReceipt == new NestMessageReceipt(id, "queued"),
                    "exact-ID receipt lookup accepts the same scope in upper case");
                Reject(() => Call("alice", Lookup(null)), 409, "Specify this message's job tag explicitly.");
                Reject(() => Call("alice", Lookup("OTHER-SCOPE")), 409, "Specify this message's job tag explicitly.");
                Reject(() => Call("alice", Lookup("UNKNOWN-SCOPE")), 404, "Job is unavailable to this account.");
                Reject(() => Call("alice", Lookup(tag + new string('x', 5))), 400, "An explicit job tag is required");
                Reject(() => Call("alice", Lookup(" " + tag)), 400, "An explicit job tag is required");
                Reject(() => Call("alice", new("send", sender, outsider, Guid.NewGuid(), Text: "Crossed job", JobTag: tag)), 404,
                    "Job is unavailable to this account.");
                Reject(() => Call("eve", new("send", outsider, recipient, Guid.NewGuid(), Text: "Not a member", JobTag: tag)), 404,
                    "Job is unavailable to this account.");
                Call("bob", new("receipt", recipient, Id: id, State: "accepted", ExpectedState: "queued", Text: "Actually read", JobTag: tag));
                Check(Call("alice", Lookup(tag)).MessageReceipt is { DeliveryState: "delivered", AckId: not null },
                    "actual recipient acceptance produces the compact exact-scope ACK receipt");
                Guid unscoped = Guid.NewGuid();
                Call("alice", new("send", sender, recipient, unscoped, Text: "An ordinary unscoped fixture"));
                Reject(() => Call("alice", new(NestCollaborationProtocol.MessageReceiptLookup, sender, Id: unscoped, JobTag: "UNKNOWN-INFERRED-TAG")),
                    404, "Job is unavailable to this account.");
                Check(Call("alice", new(NestCollaborationProtocol.MessageReceiptLookup, sender, Id: unscoped)).MessageReceipt?.DeliveryState == "queued",
                    "an unscoped envelope is reconciled without inferring a tag from its prose");
            }
            LegacyCase(root);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void LegacyCase(string root)
    {
        string path = Path.Combine(root, "legacy-case");
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), first = Guid.NewGuid(), next = Guid.NewGuid(), privateMessage = Guid.NewGuid();
        using (var original = new NestCollaboration(path))
        {
            original.Execute("alice", new("register", a, Name: "Alice", Thread: "a", Projects: []), _ => true, _ => false);
            original.Execute("bob", new("register", b, Name: "Bob", Thread: "b", Projects: []), _ => true, _ => false);
            original.Execute("alice", new("job-create", a, Id: Guid.NewGuid(), JobTag: "LEGACY-SCOPE",
                Work: new(Guid.NewGuid(), Details: new("Legacy case fixture"), Project: "bird", Participants: ["bob"])), _ => true, _ => false);
            original.Execute("alice", new("send", a, b, first, Text: "Legacy stored scope", JobTag: "LEGACY-SCOPE"), _ => true, _ => false);
            original.Execute("alice", new("job-create", a, Id: Guid.NewGuid(), JobTag: "LEGACY_SCOPE",
                Work: new(Guid.NewGuid(), Details: new("Different exact scope"), Project: "bird", Participants: ["bob"])), _ => true, _ => false);
            original.Execute("alice", new("send", a, b, privateMessage, Text: "Other scope remains private", JobTag: "LEGACY_SCOPE"), _ => true, _ => false);
        }
        // Disposable pre-existing store fixture, never a real Nest or Codex DB.
        using (var database = new NestSqlite(Path.Combine(path, "collaboration.db")))
        {
            database.Query("UPDATE development_jobs SET tag='legacy-scope' WHERE tag='LEGACY-SCOPE'");
            database.Query("UPDATE job_members SET job='legacy-scope' WHERE job='LEGACY-SCOPE'");
            database.Query("UPDATE messages SET job='legacy-scope' WHERE job='LEGACY-SCOPE'");
            database.Query("DELETE FROM job_members WHERE job='LEGACY_SCOPE' AND owner='bob'");
        }
        using var restored = new NestCollaboration(path);
        NestCollaborationReply Call(string owner, NestCollaborationCommand command) => restored.Execute(owner, command, _ => true, _ => false);
        Check(Call("alice", new(NestCollaborationProtocol.MessageReceiptLookup, a, Id: first, JobTag: "legacy-scope")).MessageReceipt?.DeliveryState == "queued",
            "a pre-existing differently-cased job scope supports exact message receipt lookup");
        Call("alice", new("send", a, b, next, Text: "New send under existing legacy scope", JobTag: "LEGACY-SCOPE"));
        Check(Call("bob", new("inbox", b)).Messages?.Length == 2 &&
            Call("bob", new("inbox", b, JobTag: "legacy-scope")).Messages?.Length == 2 &&
            Call("bob", new(NestCollaborationProtocol.InboxStatusLookup, b, JobTag: "legacy-scope")).InboxStatus?.Waiting.Length == 2,
            "existing legacy-case membership keeps both old and new scoped messages visible without changing grants");
        Reject(() => Call("bob", new(NestCollaborationProtocol.MessageReceiptLookup, b, Id: privateMessage, JobTag: "LEGACY_SCOPE")),
            404, "Job is unavailable to this account.");
        Reject(() => Call("alice", new("send", a, b, Guid.NewGuid(), Text: "No membership allocation", JobTag: "legacy_scope")),
            404, "Job is unavailable to this account.");
        Check(Call("alice", new(NestCollaborationProtocol.MessageReceiptLookup, a, Id: privateMessage, JobTag: "legacy_scope")).MessageReceipt?.DeliveryState == "queued",
            "case tolerance does not conflate distinct hyphen/underscore scopes or allocate another account membership");
    }

    private static void Reject(Action action, int status, string message)
    {
        try { action(); }
        catch (CollaborationRejected error) when (error.Status == status && error.Message.StartsWith(message, StringComparison.Ordinal))
        { Check(true, "exact scoped operation returns the expected HTTP " + status + " rejection"); return; }
        throw new InvalidOperationException("Expected scoped rejection HTTP " + status);
    }
    private static void Check(bool passed, string message)
    { if (!passed) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
}
