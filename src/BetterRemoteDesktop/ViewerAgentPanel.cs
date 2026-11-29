using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed partial class Viewer
{
    AgentActivityPanel? agentPanel;
    readonly Action<string>? openCollaboration;
    public void ToggleAgentPanel()
    {
        if (agentPanel is not null && agentPanel.Visible) { agentPanel.Hide(); viewport.Show(); return; }
        if (Presence?.Controller is not { ClientKind: "codex", AgentThread: not null } owner)
        {
            MessageBox.Show(this, "This agent has not linked a live Agentic chat. Start a BiRD agent-session connected to its owning server.",
                "Agentic activity", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (agentPanel is not null && agentPanel.SessionId != owner.Id)
        { Controls.Remove(agentPanel); agentPanel.Dispose(); agentPanel = null; }
        if (agentPanel is null)
        {
            agentPanel = new AgentActivityPanel(connection, name, owner.Id, owner.AgentThread, controlProofProvider,
                () => Presence?.Controller) { Dock = DockStyle.Fill };
            if (openCollaboration is not null) agentPanel.EnableCollaboration(() => openCollaboration(owner.AgentThread));
            Controls.Add(agentPanel);
            Controls.SetChildIndex(agentPanel, Controls.GetChildIndex(viewport) + 1);
            agentPanel.CloseRequested += (_, _) => { agentPanel.Hide(); viewport.Show(); };
        }
        viewport.Hide();
        agentPanel.Show();
    }
}

public sealed class AgentActivityPanel : UserControl
{
    public event EventHandler? CloseRequested;
    readonly Connection connection;
    readonly string threadId;
    readonly Func<NestControlChallenge, CancellationToken, Task<NestControlProof?>>? proof;
    readonly Func<ConnectedViewer?> controller;
    readonly bool offline;
    readonly Label heading = new() { AutoSize = true, Dock = DockStyle.Fill };
    readonly Label state = new() { AutoSize = true, Dock = DockStyle.Fill };
    readonly AgentChatTranscript transcript = new();
    readonly TextBox prompt = new() { Multiline = true, Dock = DockStyle.Fill, MaxLength = 8000, ScrollBars = ScrollBars.Vertical,
        AccessibleName = "Prompt the controlling Agentic chat" };
    readonly Button send = new() { Text = "Send ↑", AutoSize = true, Enabled = false };
    readonly Button collaborate = new() { Text = "Messages && files…", AutoSize = true, Visible = false };
    public void EnableCollaboration(Action open) { collaborate.Visible = true; collaborate.Click += (_, _) => open(); }
    readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    readonly CancellationTokenSource stop = new();
    readonly SemaphoreSlim serial = new(1);
    Remote? remote;
    bool polling, signedIn, validTarget;
    string lastText = "", delivery = "";
    public string SessionId { get; }

    public AgentActivityPanel(Connection connection, string name, string sessionId, string threadId,
        Func<NestControlChallenge, CancellationToken, Task<NestControlProof?>>? proof, Func<ConnectedViewer?> controller)
        : this(connection, name, sessionId, threadId, proof, controller, false) { }

    internal AgentActivityPanel(Connection connection, string name, string sessionId, string threadId,
        Func<NestControlChallenge, CancellationToken, Task<NestControlProof?>>? proof, Func<ConnectedViewer?> controller, bool offline)
    {
        this.connection = connection; this.threadId = threadId; this.proof = proof; this.controller = controller; SessionId = sessionId;
        this.offline = offline;
        Font = new Font("Segoe UI", 11); Padding = new Padding(20, 14, 20, 14); BackColor = AppAppearance.Surface; ForeColor = AppAppearance.Text;
        heading.Text = $"Agentic · {name}"; heading.Font = new Font(Font.FontFamily, 13, FontStyle.Bold);
        state.Text = "Connecting to the controlling session…";
        transcript.BackColor = AppAppearance.Surface; transcript.ForeColor = AppAppearance.Text;
        prompt.BackColor = AppAppearance.Background; prompt.ForeColor = AppAppearance.Text;
        prompt.BorderStyle = BorderStyle.None; prompt.PlaceholderText = "Message this Agentic session";
        state.ForeColor = AppAppearance.Muted;
        var close = new Button { Text = "Back to desktop", AutoSize = true };
        close.Click += (_, _) => { if (CloseRequested is null) Hide(); else CloseRequested.Invoke(this, EventArgs.Empty); };
        AppAppearance.StyleButton(send, primary: true); AppAppearance.StyleButton(close); AppAppearance.StyleButton(collaborate);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, FlowDirection = FlowDirection.RightToLeft };
        actions.Controls.Add(send); actions.Controls.Add(collaborate); actions.Controls.Add(close);
        var composer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
            Padding = new Padding(16, 14, 16, 10), BackColor = AppAppearance.Background, Height = 150 };
        composer.ColumnStyles.Add(new(SizeType.Percent, 100));
        composer.RowStyles.Add(new(SizeType.Percent, 100)); composer.RowStyles.Add(new(SizeType.AutoSize));
        composer.Controls.Add(prompt, 0, 0); composer.Controls.Add(actions, 0, 1); AppAppearance.RoundCorners(composer, 16);
        var composerArea = new Panel { Dock = DockStyle.Fill, Height = 150 };
        composerArea.Controls.Add(composer);
        composerArea.Resize += (_, _) =>
        {
            int inset = Math.Max(0, (composerArea.Width - 860) / 2);
            composerArea.Padding = new Padding(inset, 0, inset, 0);
        };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize)); layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent, 100)); layout.RowStyles.Add(new(SizeType.Absolute, 150));
        layout.Controls.Add(heading, 0, 0); layout.Controls.Add(state, 0, 1); layout.Controls.Add(transcript, 0, 2);
        layout.Controls.Add(composerArea, 0, 3); Controls.Add(layout);
        FontChanged += (_, _) => layout.RowStyles[3].Height = Math.Max(150, Font.Height * 7);
        layout.RowStyles[3].Height = Math.Max(150, Font.Height * 7);
        send.Click += async (_, _) => await SendPrompt();
        prompt.TextChanged += (_, _) => UpdateSend();
        prompt.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter || e.Shift) return;
            e.Handled = e.SuppressKeyPress = true;
            await SendPrompt();
        };
        timer.Tick += async (_, _) => await RefreshPanel();
        VisibleChanged += async (_, _) => { timer.Enabled = Visible; if (Visible) await RefreshPanel(); };
        timer.Start();
    }
    bool MatchesController => controller() is not { ClientKind: "codex" } current || current.Id == SessionId;
    void UpdateSend() => send.Enabled = !polling && signedIn && validTarget && MatchesController && !string.IsNullOrWhiteSpace(prompt.Text);
    async Task<NestControlProof?> FreshProof(CancellationToken ct) =>
        remote?.ControlChallenge is { } challenge && proof is not null && !NestProtocol.IsPresentationKey(connection.Token)
            ? await proof(challenge, ct) : null;
    async Task RefreshPanel()
    {
        if (offline || polling || IsDisposed || stop.IsCancellationRequested) return;
        polling = true; UpdateSend();
        await serial.WaitAsync();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            remote ??= await Remote.Open(connection, deadline.Token);
            if (!remote.SupportsAgentSessions) throw new InvalidOperationException("This host needs the agent panel update.");
            if (!MatchesController) throw new InvalidOperationException("A different agent has control. Close this panel and open its badge.");
            var snapshot = (await remote.Call(new Request(AgentProtocol.Read, Token: SessionId), deadline.Token)).Deserialize<AgentPanelState>(Wire.Json)
                ?? throw new InvalidDataException("Invalid agent panel response.");
            AgentProtocol.Validate(snapshot);
            if (snapshot.SessionId != SessionId || snapshot.ThreadId != threadId) throw new InvalidDataException("The agent session changed.");
            signedIn = await FreshProof(deadline.Token) is not null;
            if (stop.IsCancellationRequested || IsDisposed) return;
            validTarget = snapshot.AcceptingPrompts;
            Render(snapshot);
        }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException or InvalidOperationException or ArgumentException or JsonException or OperationCanceledException or System.Net.Sockets.SocketException)
        {
            validTarget = signedIn = false;
            if (!IsDisposed && !stop.IsCancellationRequested) state.Text = ex.Message;
            if (remote is not null) { await remote.DisposeAsync(); remote = null; }
        }
        finally { serial.Release(); polling = false; if (!IsDisposed) UpdateSend(); }
    }
    internal void Render(AgentPanelState snapshot)
    {
        heading.Text = $"Agentic · {snapshot.Title}";
        state.Text = $"{(!snapshot.AcceptingPrompts ? "Agentic bridge unavailable" : snapshot.Controlling ? "Controlling this connection" : "Paused / observing")}" +
            $" · {(signedIn ? "Connected to the live session" : "Read-only: sign in to Nest to prompt")}" + (delivery.Length == 0 ? "" : $"\n{delivery}");
        var text = string.Join("\n\n", snapshot.Items.Select(i => $"{i.Kind.ToUpperInvariant()}\n{i.Text}"));
        if (snapshot.Prompts.Length > 0) text += "\n\nPROMPT DELIVERY\n" + string.Join("\n", snapshot.Prompts.Select(p => $"{p.Sender}: {p.State} · {p.Text}"));
        if (text != lastText)
        {
            lastText = text;
            transcript.Render(snapshot);
        }
    }
    async Task SendPrompt()
    {
        if (!send.Enabled) return;
        string text = prompt.Text, id = Guid.NewGuid().ToString("N");
        polling = true; UpdateSend();
        await serial.WaitAsync();
        bool attempted = false;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            if (!validTarget || !MatchesController || remote is null) throw new InvalidOperationException("The controlling session changed. Reopen its badge.");
            var currentProof = await FreshProof(deadline.Token) ?? throw new InvalidOperationException("Sign in to Nest before sending a prompt.");
            attempted = true;
            await remote.Call(new Request(AgentProtocol.Prompt, Token: SessionId, ControlProof: currentProof,
                Text: JsonSerializer.Serialize(new AgentPrompt(id, text), Wire.Json)), deadline.Token);
            delivery = "Prompt queued for this Agentic chat.";
            if (prompt.Text == text) prompt.Clear();
        }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException or InvalidOperationException or ArgumentException or JsonException or OperationCanceledException or System.Net.Sockets.SocketException)
        {
            delivery = attempted && ex is not InvalidOperationException ? "Delivery uncertain. Check prompt delivery before sending again." : ex.Message;
            validTarget = false;
            if (remote is not null) { await remote.DisposeAsync(); remote = null; }
        }
        finally
        {
            serial.Release(); polling = false;
            if (!IsDisposed) { state.Text = delivery; UpdateSend(); }
        }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) { timer.Stop(); timer.Dispose(); stop.Cancel(); _ = CloseRemote(); }
        base.Dispose(disposing);
    }
    async Task CloseRemote()
    {
        await serial.WaitAsync();
        try { if (remote is not null) await remote.DisposeAsync(); remote = null; }
        finally { serial.Release(); }
    }
#if INCLUDE_SELF_TESTS
    internal static void RenderPreview(string output)
    {
        Directory.CreateDirectory(output);
        foreach (float fontSize in new[] { 10f, 15f, 20f })
        {
            using var window = new Form { Text = "BiRD · Workstation", ShowInTaskbar = false, StartPosition = FormStartPosition.Manual,
                Location = new(-20000, -20000), ClientSize = new(1200, 800), BackColor = AppAppearance.Background };
            using var panel = new AgentActivityPanel(new("127.0.0.1", 1, "", ""), "Workstation", Guid.NewGuid().ToString("N"),
                Guid.NewGuid().ToString(), null, () => null, offline: true) { Dock = DockStyle.Fill, Font = new Font("Segoe UI", fontSize) };
            window.Controls.Add(panel);
            panel.EnableCollaboration(() => { });
            window.Show(); Application.DoEvents();
            var snapshot = new AgentPanelState(panel.SessionId, panel.threadId, "Investigate clipboard sync", false,
                [new("a", "assistant", "Checking how copied files reach the remote desktop. I will pause while you have control."),
                 new("b", "tool", "Command execution · completed"), new("c", "user", "Please test copying to the desktop before updating.")],
                [new(Guid.NewGuid().ToString("N"), "Please test copying to the desktop before updating.", "tester", "accepted")]);
            panel.validTarget = true; panel.Render(snapshot); panel.prompt.Text = "Continue with the clipboard test."; panel.UpdateSend();
            AgentSelfTest.Check(!panel.send.Enabled, "unsigned preview cannot send prompts");
            panel.signedIn = true; panel.Render(snapshot); panel.UpdateSend();
            AgentSelfTest.Check(panel.send.Enabled, "signed-in preview exposes prompt action");
            Application.DoEvents();
            AgentSelfTest.Check(panel.prompt.Height >= 60 && panel.transcript.Height >= 120 && panel.send.Bottom <= panel.send.Parent!.Height,
                $"panel layout remains usable at {fontSize} pt");
            using var image = new Bitmap(window.Width, window.Height);
            window.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
            image.Save(Path.Combine(output, $"agent-panel-{fontSize}.png"));
            window.Close();
        }
    }
#endif
}
