using System.Security.Cryptography;
using System.Text;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    private sealed record RecentAccountActivity(string Owner, NestRecentTrigger[] Triggers, string[] Ids);
    private readonly Dictionary<string, RecentAccountActivity> accountToolHistory = new(StringComparer.OrdinalIgnoreCase);

    private RecentAccountActivity[] SnapshotAccountTools() => accountToolHistory.Values
        .Where(value => accounts?.Any(account => SameName(account.Username, value.Owner)) == true).ToArray();

    private void LoadAccountToolHistory(RecentAccountActivity[]? saved)
    {
        accountToolHistory.Clear();
        foreach (var item in saved?.Take(MaxAccounts) ?? [])
        {
            if (item is null || item.Owner is not { Length: >= 3 and <= 32 } ||
                accounts?.Any(account => SameName(account.Username, item.Owner)) != true ||
                item.Triggers is not { Length: <= NestRecentTrigger.MaximumCodexHistory } || !item.Triggers.All(NestHostReport.ValidToolActivity) ||
                item.Triggers.Any(trigger => !SameName(trigger.Actor!.Name, item.Owner)) ||
                item.Ids is not { Length: <= 256 } || item.Ids.Any(id => !Guid.TryParse(id, out _))) continue;
            accountToolHistory[item.Owner] = item;
        }
    }

    private DateTimeOffset NextActivityTime(DateTimeOffset? previous = null)
    {
        DateTimeOffset latest = previous ?? DateTimeOffset.UnixEpoch;
        foreach (var value in recentActivity.Values)
            if (value.At > latest) latest = value.At.Value;
        foreach (var value in accountToolHistory.Values)
            foreach (var trigger in value.Triggers)
                if (trigger.At > latest) latest = trigger.At;
        return SessionNow > latest ? SessionNow : latest.AddTicks(1);
    }

    private string? ToolMachineName(Account account, NestCommand command)
    {
        if (account.MustChange || command.Op is not ("admin-connect" or "control-proof" or "reservation-acquire" or "reservation-release"))
            return null;
        var host = findHost?.Invoke(command.HostId);
        if (host is null || host.PreviewUntil is not null) return null;
        return command.Op switch
        {
            "admin-connect" when account.Role == "Admin" => host.Name,
            "control-proof" when (account.Role == "Admin" || HasHostAssignment(account, host)) &&
                (account.Role != "Codex" || !host.NotForCodex) => host.Name,
            "reservation-acquire" or "reservation-release" when CanReserve(account, host) => host.Name,
            _ => null
        };
    }

    private void RecordAccountTool(Account account, CodexToolCall call, string? machineName = null)
    {
        var previous = accountToolHistory.GetValueOrDefault(account.Username);
        if (previous?.Ids.Contains(call.Id, StringComparer.Ordinal) == true) return;
        string actorId = "nest-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account.Username.ToLowerInvariant())))[..32];
        var actor = new ConnectedViewer(actorId, account.Username, true, false, call.Source == "mcp" ? "codex" : "cli", call.Thread);
        if (machineName is not { Length: > 0 and <= 128 } || machineName.Any(char.IsControl)) machineName = null;
        var trigger = new NestRecentTrigger("codex-tool", NextActivityTime(), actor, call.Source, call.Tool, call.Id, machineName);
        var next = new RecentAccountActivity(account.Username,
            new[] { trigger }.Concat(previous?.Triggers ?? []).Take(NestRecentTrigger.MaximumCodexHistory).ToArray(),
            (previous?.Ids ?? []).Append(call.Id).TakeLast(256).ToArray());
        accountToolHistory[account.Username] = next;
        try { Save(Accounts); }
        catch (Exception ex)
        {
            if (previous is null) accountToolHistory.Remove(account.Username);
            else accountToolHistory[account.Username] = previous;
            if (ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException)
            {
                System.Diagnostics.Trace.TraceWarning("Nest could not persist recent tool activity: " + ex.GetType().Name);
                return;
            }
            throw;
        }
    }

    // Account history is visible only to its account and Nest administrators.
    private NestRecentTrigger[] AccountToolHistory(Account? viewer, ActivitySessionLookup names) =>
        WithActivitySessionNames(accountToolHistory.Values
        .Where(value => viewer is null || viewer.Role == "Admin" || SameName(value.Owner, viewer.Username))
        .SelectMany(value => value.Triggers).OrderByDescending(value => value.At).Take(NestRecentTrigger.MaximumCodexHistory).ToArray(), names)!;
}
