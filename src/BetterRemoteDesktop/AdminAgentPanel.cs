namespace BetterRemoteDesktop;

// Both Nest's local administrator and the client's Admin sidebar use this exact panel.
public sealed class AdminAgentPanel : UserControl
{
    private readonly CancellationTokenSource stop = new();
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 3000 };
    private ConnectedViewer? current;
    private bool polling;
    public event EventHandler? CloseRequested;

    private AdminAgentPanel() { Dock = DockStyle.Fill; }

    public static async Task<AdminAgentPanel> Open(string hostId, string name,
        Func<NestCommand, CancellationToken, Task<NestReply>> send,
        Func<CancellationToken, Task<ConnectedViewer?>> readController, CancellationToken ct,
        Action<string>? openCollaboration = null)
    {
        if (await readController(ct) is not { ClientKind: "codex", AgentThread: not null } controller)
            throw new IOException("This machine has no current linked Agentic session. Refresh its status and try again.");
        var reply = await send(new("admin-panel-open", HostId: hostId), ct);
        if (reply.Profiles is not [var profile] || !NestProtocol.IsAdminPanelKey(profile.Endpoint.Token) || !NestProtocol.ValidProfile(profile))
            throw new IOException("Nest did not return an administrator panel connection.");
        var wrapper = new AdminAgentPanel { current = controller };
        var panel = new AgentActivityPanel(profile.Endpoint, name, controller.Id, controller.AgentThread,
            async (challenge, token) =>
            {
                var active = await readController(token);
                wrapper.current = active;
                if (active?.Id != controller.Id || active.AgentThread != controller.AgentThread)
                    throw new IOException("The controlling session changed. Reopen the current machine’s Agentic badge.");
                if (!challenge.Enrollments.Any(e => e.HostId == hostId && NestProtocol.AccountUri(e.Url) == NestProtocol.AccountUri(profile.Endpoint.Cloud[0].Url)))
                    throw new IOException("This control challenge belongs to a different host or Nest.");
                return (await send(new("admin-panel-proof", HostId: hostId, Challenge: challenge.Nonce), token)).ControlProof;
            }, () => wrapper.current) { Dock = DockStyle.Fill };
        wrapper.Controls.Add(panel);
        if (openCollaboration is not null) panel.EnableCollaboration(() => openCollaboration(controller.AgentThread));
        panel.CloseRequested += (_, _) => wrapper.CloseRequested?.Invoke(wrapper, EventArgs.Empty);
        wrapper.timer.Tick += async (_, _) =>
        {
            if (wrapper.polling || wrapper.IsDisposed || !wrapper.Visible) return;
            wrapper.polling = true;
            try { wrapper.current = await readController(wrapper.stop.Token); }
            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException) { wrapper.current = null; }
            finally { wrapper.polling = false; }
        };
        wrapper.timer.Start();
        return wrapper;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { timer.Dispose(); stop.Cancel(); stop.Dispose(); }
        base.Dispose(disposing);
    }
}
