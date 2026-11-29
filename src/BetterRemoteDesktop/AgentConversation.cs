using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed record AgentChatItem(string Id, string Kind, string Text);
public sealed record AgentPrompt(string Id, string Text, string? Sender = null, string State = "queued");
public sealed record AgentPanelState(string SessionId, string ThreadId, string Title, bool Controlling,
    AgentChatItem[] Items, AgentPrompt[] Prompts, bool AcceptingPrompts = true);
internal sealed record AgentBind(string ThreadId, string Title);
internal sealed record AgentPublication(AgentChatItem[] Items, bool AcceptingPrompts = true);
internal sealed record AgentPromptResult(string Id, string State);

internal static class AgentProtocol
{
    internal const string Bind = "agent-bind", Publish = "agent-publish", Read = "agent-read",
        Prompt = "agent-prompt", Inbox = "agent-inbox", Result = "agent-prompt-result";
    internal static bool IsOperation(string op) => op is Bind or Publish or Read or Prompt or Inbox or Result;
    internal static string ReadBindingSessionId(JsonElement binding)
    {
        if (binding.ValueKind != JsonValueKind.Object || !binding.TryGetProperty("sessionId", out var value) ||
            value.ValueKind != JsonValueKind.String || !Guid.TryParseExact(value.GetString(), "N", out _))
            throw new InvalidDataException("Invalid agent binding session ID.");
        return value.GetString()!;
    }
    internal static bool ValidText(string? value, int maximum, bool empty = false) => value is not null &&
        value.Length <= maximum && (empty || !string.IsNullOrWhiteSpace(value)) && !value.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'));
    internal static void Validate(AgentPanelState value)
    {
        if (!Guid.TryParseExact(value.SessionId, "N", out _) || !Guid.TryParse(value.ThreadId, out _) ||
            !ValidText(value.Title, 160) || value.Items is null || value.Prompts is null || value.Items.Length > 64 || value.Prompts.Length > 32)
            throw new InvalidDataException("Invalid agent panel data.");
        ValidateItems(value.Items);
        foreach (var prompt in value.Prompts)
            if (prompt is null || !Guid.TryParse(prompt.Id, out _) || !ValidText(prompt.Text, 8000) ||
                !ValidText(prompt.Sender, 80) || prompt.State is not ("queued" or "accepted" or "failed" or "uncertain"))
                throw new InvalidDataException("Invalid agent prompt data.");
    }
    internal static void ValidateItems(AgentChatItem[]? items)
    {
        if (items is null || items.Length > 64 || items.Sum(i => i?.Text?.Length ?? 0) > 24000 ||
            items.Any(i => i is null || !ValidText(i.Id, 160) || !ValidText(i.Text, 16000, true) ||
                i.Kind is not ("user" or "assistant" or "tool" or "status")) || items.Select(i => i.Id).Distinct().Count() != items.Length)
            throw new ArgumentException("Invalid agent transcript publication.");
    }
}

internal sealed class AgentConversation(string threadId, string title)
{
    internal string ThreadId { get; } = threadId;
    internal string Title { get; } = title;
    internal bool HasControlled;
    internal bool AcceptingPrompts;
    internal AgentChatItem[] Items = [];
    internal readonly List<AgentPrompt> Prompts = [];
    readonly Dictionary<string, ControlAccount> senders = [];

    internal AgentPanelState Snapshot(ControlLease.Session session, ControlLease.Session? owner) =>
        new(session.PublicId, ThreadId, Title, owner == session, Items.ToArray(), Prompts.ToArray(), AcceptingPrompts);

    internal AgentPrompt Enqueue(AgentPrompt prompt, ControlAccount account)
    {
        if (!Guid.TryParse(prompt.Id, out _) || !AgentProtocol.ValidText(prompt.Text, 8000))
            throw new ArgumentException("A prompt needs a unique identifier and 1–8000 characters.");
        if (Prompts.FirstOrDefault(p => p.Id == prompt.Id) is { } previous)
        {
            if (previous.Text != prompt.Text || senders.GetValueOrDefault(prompt.Id) != account) throw new InvalidOperationException("Prompt identifier already used.");
            return previous;
        }
        if (Prompts.Count(p => p.State == "queued") >= 8) throw new InvalidOperationException("The agent prompt queue is full. Wait for delivery.");
        while (Prompts.Count >= 32)
        {
            int completed = Prompts.FindIndex(p => p.State != "queued");
            if (completed < 0) throw new InvalidOperationException("The agent prompt queue is full.");
            senders.Remove(Prompts[completed].Id); Prompts.RemoveAt(completed);
        }
        var accepted = new AgentPrompt(prompt.Id, prompt.Text, account.Name);
        Prompts.Add(accepted);
        senders[prompt.Id] = account;
        return accepted;
    }
}

public sealed partial class Host
{
    private object HandleAgent(Request request, ControlLease.Session session, ControlAccount? verified)
    {
        if (request.Op == AgentProtocol.Bind)
        {
            if (session.ClientKind != "codex") throw new InvalidOperationException("Register the Codex session first.");
            var bind = JsonSerializer.Deserialize<AgentBind>(request.Text, Wire.Json) ?? throw new ArgumentException("Missing agent binding.");
            if (!Guid.TryParse(bind.ThreadId, out _) || !AgentProtocol.ValidText(bind.Title, 160)) throw new ArgumentException("Invalid Codex session binding.");
            if (session.Agent is { } existing && existing.ThreadId != bind.ThreadId) throw new InvalidOperationException("A connection cannot change its Codex session.");
            session.Agent ??= new(bind.ThreadId, bind.Title);
            if (control.Owner == session) session.Agent.HasControlled = true;
            return session.Agent.Snapshot(session, control.Owner);
        }
        if (request.Op is AgentProtocol.Read or AgentProtocol.Prompt)
        {
            var target = viewerRegistry.FindAgent(request.Token ?? "") ?? throw new InvalidOperationException("That agent session has disconnected.");
            if (!target.Agent!.HasControlled || (control.Owner?.Agent is not null && control.Owner != target))
                throw new InvalidOperationException("The controlling agent changed. Reopen its badge before continuing.");
            if (request.Op == AgentProtocol.Read) return target.Agent.Snapshot(target, control.Owner);
            // A device label or a cached login flag is not proof of a current Nest sign-in.
            if (verified is null) throw new InvalidOperationException("Sign in to Nest to send prompts to this agent.");
            if (!target.Agent.AcceptingPrompts) throw new InvalidOperationException("The Codex bridge is unavailable. Wait for it to reconnect.");
            var prompt = JsonSerializer.Deserialize<AgentPrompt>(request.Text, Wire.Json) ?? throw new ArgumentException("Missing prompt.");
            return target.Agent.Enqueue(prompt, verified);
        }
        var agent = session.Agent ?? throw new InvalidOperationException("Bind the Codex session first.");
        if (request.Op == AgentProtocol.Publish)
        {
            var publication = JsonSerializer.Deserialize<AgentPublication>(request.Text, Wire.Json) ?? throw new ArgumentException("Missing publication.");
            AgentProtocol.ValidateItems(publication.Items);
            agent.Items = publication.Items;
            agent.AcceptingPrompts = publication.AcceptingPrompts;
            return new { published = true };
        }
        if (request.Op == AgentProtocol.Inbox) return agent.Prompts.Where(p => p.State == "queued").ToArray();
        if (request.Op == AgentProtocol.Result)
        {
            var result = JsonSerializer.Deserialize<AgentPromptResult>(request.Text, Wire.Json) ?? throw new ArgumentException("Missing prompt result.");
            if (result.State is not ("accepted" or "failed" or "uncertain")) throw new ArgumentException("Invalid prompt result.");
            int index = agent.Prompts.FindIndex(p => p.Id == result.Id);
            if (index < 0) throw new InvalidOperationException("Unknown prompt.");
            if (agent.Prompts[index].State == "queued") agent.Prompts[index] = agent.Prompts[index] with { State = result.State };
            return agent.Prompts[index];
        }
        throw new ArgumentException("Unknown agent operation.");
    }
}
