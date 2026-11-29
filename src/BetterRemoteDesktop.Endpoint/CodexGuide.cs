using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class CodexGuide
{
    internal static string Resource(string name)
    {
        using var stream = typeof(CodexGuide).Assembly.GetManifestResourceStream("BiRD." + name)
            ?? throw new InvalidOperationException("Bundled Agentic instructions are missing.");
        using var reader = new StreamReader(stream); return reader.ReadToEnd().ReplaceLineEndings(Environment.NewLine);
    }
    internal static bool IsCodexAccount(NestAccountInfo account) =>
        NestProtocol.IsAgenticRole(account.Role) ||
        account.Username.Contains("codex", StringComparison.OrdinalIgnoreCase) ||
        account.Username.Contains("agentic", StringComparison.OrdinalIgnoreCase);
    internal static string AccessLabel(NestAccountInfo account, NestEnrollmentInfo machine)
    {
        bool assigned = machine.AssignedTo.Contains(account.Username, StringComparer.OrdinalIgnoreCase);
        if (account.Banned) return "Account banned";
        if (account.MustChange) return "Password change required";
        if (!machine.Allowed) return assigned ? "Assigned · machine blocked" : "Machine blocked";
        if (NestProtocol.IsAgenticRole(account.Role) && machine.NotForCodex) return assigned ? "Assigned · Not For Agentic" : "Not For Agentic";
        if (account.Role == "Admin") return "Inherited from Admin role";
        if (assigned) return machine.ReviewRequired ? "Assigned · certificate review required" : "Granted";
        return "Not granted";
    }
    internal static string Handoff(NestAccountInfo? account, string? relay, NestEnrollmentInfo? machine, bool audit = false)
    {
        string endpoint = "Not configured: configure this Nest’s deployment address first.";
        string download = "Not configured";
        if (Uri.TryCreate(relay, UriKind.Absolute, out var uri) && uri.Scheme is "wss" or "ws" && string.IsNullOrEmpty(uri.UserInfo))
        {
            endpoint = new UriBuilder(uri) { Query = "", Fragment = "" }.Uri.AbsoluteUri;
            download = new UriBuilder(uri) { Scheme = uri.Scheme == "wss" ? "https" : "http", Path = "/download/mcp/", Query = "", Fragment = "" }.Uri.AbsoluteUri;
        }
        string selection = account is null ? "Select the existing Nest account in the Accounts and machines tab."
            : $"Existing Nest username: {account.Username}\r\nRole: {NestProtocol.RoleDisplayName(account.Role)}\r\nMessaging: {(account.Collaboration ? "enabled" : "disabled; ask the Nest administrator to enable it for this account")}\r\n" +
              (machine is null ? "Select an assigned machine or discover assigned machines below." : $"Selected machine: {machine.Name}\r\nMachine ID: {machine.Id}\r\nAccess: {AccessLabel(account, machine)}");
        string title = audit ? "BiRD Agentic audit handoff" : "BiRD Agentic handoff";
        string instructions = audit ? Resource("CodexAuditGuide.txt") + "\r\n\r\n" : "";
        return $"{title}\r\nNest build: {typeof(CodexGuide).Assembly.GetName().Version}\r\nNest relay: {endpoint}\r\nMCP and CLI download from this Nest: {download}\r\n\r\n{selection}\r\n\r\n" +
            instructions + Resource("CodexGuide.txt");
    }
}
