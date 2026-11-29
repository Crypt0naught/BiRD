using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BetterRemoteDesktop;

// Supported UserPromptSubmit hook. This never consumes a receipt or changes a message.
// Only our exact, confirmed, locally journaled notification can be suppressed.
internal static class BirdboxAlertGuard
{
    internal sealed record Notice(Guid Alert, Guid Agent, Guid Thread, Guid[] Messages);
    private sealed record Binding(string Session, string Delivery, Guid Agent, Guid Thread);
    internal const string Block = "{\"decision\":\"block\",\"reason\":\"BiRD Call: this notification has no messages still waiting in its registered inbox.\"}";
    private static readonly Regex Header = new(@"\A\[BiRD Call alert ([0-9a-f-]{36}); registered agent ([0-9a-f-]{36}); existing chat ([0-9a-f-]{36})\] ([0-9]{1,3}) new Birdbox message\(s\): ([0-9a-f, -]+)\. ", RegexOptions.CultureInvariant);

    internal static async Task<int> Run()
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            // Console.In can synchronously block despite ReadAsync cancellation. Its reader
            // stays on a background thread; the owning hook always has a hard deadline.
            var input = Task.Run(async () =>
            {
                var value = new StringBuilder();
                var buffer = new char[4096];
                int count;
                while ((count = await Console.In.ReadAsync(buffer.AsMemory(), deadline.Token)) > 0)
                {
                    if (value.Length + count > 65536) return "";
                    value.Append(buffer, 0, count);
                }
                return value.ToString();
            });
            var decision = await WithinDeadline(input, NoLongerWaiting, deadline.Token);
            if (decision is not null) Console.WriteLine(decision);
        }
        catch (Exception) { /* Fail open, without logging hook text or protected session data. */ }
        return 0;
    }

    internal static async Task<string?> WithinDeadline(Task<string> input,
        Func<Notice, CancellationToken, Task<bool>> noLongerWaiting, CancellationToken ct)
    {
        try
        {
            string json = await input.WaitAsync(ct);
            return await Task.Run(() => Evaluate(json, noLongerWaiting, ct), ct).WaitAsync(ct);
        }
        catch (Exception) { return null; }
    }

    internal static async Task<string?> Evaluate(string input,
        Func<Notice, CancellationToken, Task<bool>> noLongerWaiting, CancellationToken ct)
    {
        try
        {
            if (input.Length > 65536) return null;
            using var document = JsonDocument.Parse(input);
            var root = document.RootElement;
            if (!root.TryGetProperty("hook_event_name", out var hook) || hook.GetString() != "UserPromptSubmit" ||
                !root.TryGetProperty("session_id", out var session) || !Guid.TryParse(session.GetString(), out var thread) ||
                !root.TryGetProperty("prompt", out var text) || text.ValueKind != JsonValueKind.String)
                return null;
            string prompt = text.GetString()!;
            var match = Header.Match(prompt);
            if (!match.Success || !Guid.TryParse(match.Groups[1].Value, out var alert) ||
                !Guid.TryParse(match.Groups[2].Value, out var agent) ||
                !Guid.TryParse(match.Groups[3].Value, out var registeredThread) || thread != registeredThread ||
                !int.TryParse(match.Groups[4].Value, out int count) || count is < 1 or > 128)
                return null;
            string[] ids = match.Groups[5].Value.Split(", ", StringSplitOptions.None);
            if (ids.Length != count || ids.Any(id => !Guid.TryParseExact(id, "D", out _))) return null;
            Guid[] messages = ids.Select(Guid.Parse).ToArray();
            if (messages.Distinct().Count() != count ||
                prompt != NativeCodexQueueAlertDelivery.NotificationText(alert, agent, thread, messages)) return null;
            return await noLongerWaiting(new(alert, agent, thread, messages), ct) ? Block : null;
        }
        catch (Exception) { return null; }
    }

    private static async Task<bool> NoLongerWaiting(Notice notice, CancellationToken ct)
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BiRD", "BirdboxAlerts", notice.Agent.ToString("N"), "configuration.json");
        var binding = JsonSerializer.Deserialize<Binding>(ReadBounded(path, 16384), Wire.Json);
        if (binding is null || binding.Delivery != "native-queue" || binding.Agent != notice.Agent || binding.Thread != notice.Thread)
            return false;
        var identity = NestCli.ReadAlertSession(binding.Session);
        Task<NestCollaborationReply> Call(NestCollaborationCommand command) =>
            NestCli.CollaborateForAlert(binding.Session, identity, command, ct);
        var directory = await Call(new("directory"));
        if (directory.Agents?.SingleOrDefault(a => a.Id == notice.Agent) is not { Revoked: false } registration ||
            !string.Equals(registration.Owner, identity.Account, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParse(registration.Thread, out var registeredThread) || registeredThread != notice.Thread) return false;
        string journalPath = NativeCodexQueueAlertDelivery.JournalPath(directory.NestId, identity.Account, notice.Agent);
        var journal = JsonSerializer.Deserialize<NativeCodexQueueAlertDelivery.Journal>(ReadBounded(journalPath, 1024 * 1024), Wire.Json);
        if (!Owns(journal, directory.NestId, identity.Account, notice)) return false;
        var status = await Call(new(NestCollaborationProtocol.InboxStatusLookup, notice.Agent));
        // Absence means no longer actionable (handled, expired or no longer visible), not proof of ACK.
        return status.NestId == directory.NestId && status.InboxStatus is { } inbox &&
            !notice.Messages.Intersect(inbox.Waiting).Any();
    }

    internal static bool Owns(NativeCodexQueueAlertDelivery.Journal? journal, string nestId, string account, Notice notice) =>
        journal is not null && journal.NestId == nestId && journal.Account == account &&
        journal.Agent == notice.Agent && journal.Thread == notice.Thread &&
        journal.Dispatches is { Length: <= 4096 } &&
        journal.Dispatches.Count(d => d.AlertId == notice.Alert) == 1 &&
        journal.Dispatches.Any(d => d.AlertId == notice.Alert && d.State == "queued" && d.QueueId is not null &&
            d.Messages is not null && d.Messages.SequenceEqual(notice.Messages));

    private static byte[] ReadBounded(string path, int maximum)
    {
        using var file = File.OpenRead(path);
        if (file.Length > maximum) throw new IOException("Oversized alert binding.");
        byte[] bytes = new byte[checked((int)file.Length)];
        file.ReadExactly(bytes);
        return bytes;
    }
}
