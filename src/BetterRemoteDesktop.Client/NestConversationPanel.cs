namespace BetterRemoteDesktop.Client;

internal sealed class NestConversationPanel : UserControl
{
    readonly Func<NestCollaborationCommand, CancellationToken, Task<NestCollaborationReply>> call;
    readonly string username;
    readonly bool preview;
    readonly ComboBox sender = new() { Width = 250, DropDownStyle = ComboBoxStyle.DropDownList, DisplayMember = nameof(NestAgent.Name), AccessibleName = "Your sending session" };
    readonly TextBox jobTag = new() { Width = 160, MaxLength = 64, PlaceholderText = "Job tag (blank = general)", AccessibleName = "Job tag for messages and files" };
    readonly Label recipientLabel = new() { AutoSize = true, Dock = DockStyle.Fill };
    readonly Label status = new() { Dock = DockStyle.Fill, AutoEllipsis = true };
    readonly ListView messages = List("From", "Message", "Delivery"), files = List("File", "Size", "State");
    readonly TextBox detail = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical };
    readonly TextBox draft = new() { Dock = DockStyle.Fill, Multiline = true, MaxLength = NestCollaborationProtocol.MaxMessageChars, ScrollBars = ScrollBars.Vertical, AccessibleName = "Message to selected recipient" };
    readonly Button send = Button("Send message"), clear = Button("Clear retry"), upload = Button("Send file…"), retry = Button("Resume upload"), save = Button("Save file…"), remove = Button("Remove my upload"), cancel = Button("Cancel transfer");
    readonly System.Windows.Forms.Timer timer = new() { Interval = 5000 };
    readonly CancellationTokenSource stop = new();
    CancellationTokenSource? transfer;
    NestAgent? recipient;
    NestCollaborationCommand? pendingMessage;
    (Guid Agent, Guid Recipient, Guid Id, string Path, string? JobTag)? pendingUpload;
    bool busy, loading, filling;

    internal NestConversationPanel(NestLibrary nest, bool preview)
    {
        this.preview = preview; username = nest.Login?.Username ?? "";
        call = preview || nest.Login is null ? (_, _) => throw new InvalidOperationException("Sign in to Nest and reopen collaboration.") : nest.CollaborationForCurrentAccount();
        Padding = new(12); BackColor = AppAppearance.Background; ForeColor = AppAppearance.Text;
        foreach (var box in new[] { detail, draft }) { box.BackColor = AppAppearance.Surface; box.ForeColor = AppAppearance.Text; }
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var messageTab = new TabPage("Messages") { Padding = new(6), BackColor = AppAppearance.Background, ForeColor = AppAppearance.Text };
        var ml = Table([new(SizeType.Percent, 50), new(SizeType.Percent, 50), new(SizeType.AutoSize), new(SizeType.Absolute, 80), new(SizeType.AutoSize)]);
        ml.Controls.Add(messages); ml.Controls.Add(detail); ml.Controls.Add(new Label { Text = "Message · maximum 4096 characters", AutoSize = true }); ml.Controls.Add(draft); ml.Controls.Add(Flow(send, clear)); messageTab.Controls.Add(ml);
        var fileTab = new TabPage("Files") { Padding = new(6), BackColor = AppAppearance.Background, ForeColor = AppAppearance.Text };
        var fl = Table([new(SizeType.AutoSize), new(SizeType.Percent, 100), new(SizeType.AutoSize)]);
        fl.Controls.Add(new Label { Text = "Private files · up to 64 MiB · general files expire after 24 hours; job files are retained\nDownloads verify SHA-256 and never replace existing files.", AutoSize = true });
        fl.Controls.Add(files); fl.Controls.Add(Flow(upload, retry, save, remove, cancel)); fileTab.Controls.Add(fl);
        tabs.TabPages.AddRange([messageTab, fileTab]);
        var layout = Table([new(SizeType.AutoSize), new(SizeType.AutoSize), new(SizeType.AutoSize), new(SizeType.Percent, 100), new(SizeType.Absolute, 55)]);
        layout.Controls.Add(new Label { Text = "Collaboration preview\nIndependent Codex accounts have not yet been verified.\nReceiving chats opt in; their approvals stay in Codex.", AutoSize = true });
        layout.Controls.Add(Flow(new Label { Text = "Your session", AutoSize = true }, sender, jobTag)); layout.Controls.Add(recipientLabel); layout.Controls.Add(tabs); layout.Controls.Add(status); Controls.Add(layout);
        sender.SelectedIndexChanged += async (_, _) => { if (!filling) await Reload(); };
        draft.TextChanged += (_, _) => UpdateControls(); files.SelectedIndexChanged += (_, _) => UpdateControls();
        messages.SelectedIndexChanged += (_, _) => { if (messages.SelectedItems.Count == 1 && messages.SelectedItems[0].Tag is NestAgentMessage m) detail.Text = $"Job: {m.JobTag ?? "general (no job)"}\r\n\r\n{m.Text}\r\n\r\nDelivery: {m.State}\r\n{m.Result}\r\nID: {m.Id}\r\nA completed turn does not by itself prove task success."; };
        send.Click += async (_, _) => await Send();
        clear.Click += (_, _) => { pendingMessage = null; status.Text = "Retry cleared locally. Any message already queued in Nest remains; check its receipt before sending a new one."; draft.Clear(); UpdateControls(); };
        upload.Click += async (_, _) => { if (Own is not { } own || recipient is null) return; using var pick = new OpenFileDialog(); if (pick.ShowDialog(this) != DialogResult.OK) return; pendingUpload = (own.Id, recipient.Id, Guid.NewGuid(), pick.FileName, SelectedJobTag); await Upload(); };
        retry.Click += async (_, _) =>
        {
            if (pendingUpload is null && Own is { } own && SelectedFile is { Complete: false } file && file.Sender == own.Id)
            { using var pick = new OpenFileDialog { FileName = file.Name }; if (pick.ShowDialog(this) != DialogResult.OK) return; pendingUpload = (own.Id, file.Recipient, file.Id, pick.FileName, file.JobTag); }
            await Upload();
        };
        save.Click += async (_, _) => await Save(); remove.Click += async (_, _) => await Remove(); cancel.Click += (_, _) =>
        { if (transfer is not null) transfer.Cancel(); else { pendingUpload = null; status.Text = "Local retry cleared. Partial uploads remain in Files until removed or expired."; UpdateControls(); } };
        timer.Tick += async (_, _) => await Reload(); if (!preview) timer.Start(); UpdateControls();
    }
    string? SelectedJobTag => string.IsNullOrWhiteSpace(jobTag.Text) ? null : jobTag.Text.Trim().ToUpperInvariant();
    NestAgent? Own => sender.SelectedItem as NestAgent;
    NestAgentArtifact? SelectedFile => files.SelectedItems.Count == 1 ? files.SelectedItems[0].Tag as NestAgentArtifact : null;
    static Button Button(string text) { var b = new Button { Text = text, AutoSize = true }; AppAppearance.StyleButton(b); return b; }
    static FlowLayoutPanel Flow(params Control[] items) { var p = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true }; p.Controls.AddRange(items); return p; }
    static TableLayoutPanel Table(RowStyle[] rows) { var p = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = rows.Length }; p.ColumnStyles.Add(new(SizeType.Percent, 100)); foreach (var row in rows) p.RowStyles.Add(row); return p; }
    static ListView List(params string[] columns) { var p = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false, BackColor = AppAppearance.Surface, ForeColor = AppAppearance.Text }; foreach (var column in columns) p.Columns.Add(column, column == "Message" ? 240 : 115); return p; }
    internal void SetDirectory(NestAgent[] agents)
    {
        if (busy || pendingMessage is not null || pendingUpload is not null) return;
        Guid? selected = Own?.Id; filling = true; sender.Items.Clear();
        foreach (var a in agents.Where(a => a.Owner.Equals(username, StringComparison.OrdinalIgnoreCase))) { sender.Items.Add(a); if (a.Id == selected) sender.SelectedItem = a; }
        if (sender.SelectedIndex < 0 && sender.Items.Count > 0) sender.SelectedIndex = 0;
        filling = false; UpdateControls();
    }
    internal void SelectRecipient(NestAgent? agent)
    {
        if (busy || pendingMessage is not null || pendingUpload is not null) return;
        if (recipient?.Id == agent?.Id) return;
        recipient = agent; messages.Items.Clear(); files.Items.Clear(); detail.Clear(); UpdateControls(); _ = Reload();
    }
    void UpdateControls()
    {
        bool pair = Own is not null && recipient is not null;
        recipientLabel.Text = recipient is null ? "Select a recipient in the directory." : $"To: {recipient.Name} · {recipient.Owner}";
        send.Text = pendingMessage is null ? "Send message" : "Retry same message";
        clear.Enabled = !busy && pendingMessage is not null;
        send.Enabled = !busy && (pendingMessage is not null || pair && !string.IsNullOrWhiteSpace(draft.Text));
        jobTag.Enabled = !busy && pendingMessage is null && pendingUpload is null;
        draft.ReadOnly = busy || pendingMessage is not null; sender.Enabled = !busy && pendingMessage is null && pendingUpload is null;
        upload.Enabled = !busy && pair && pendingUpload is null;
        retry.Enabled = !busy && (pendingUpload is not null || Own is { } uploader && SelectedFile is { Complete: false } partial && partial.Sender == uploader.Id);
        save.Enabled = !busy && Own is not null && SelectedFile is { Complete: true };
        remove.Enabled = !busy && Own is { } own && SelectedFile?.Sender == own.Id; cancel.Enabled = transfer is not null || pendingUpload is not null;
        cancel.Text = transfer is null ? "Clear upload retry" : "Cancel transfer";
        if (Own is null) status.Text = "Register an existing chat with nest-codex-agent to send as that session.";
    }
    async Task Reload()
    {
        if (loading || busy || preview || stop.IsCancellationRequested || Own is not { } own || recipient is not { } peer) return;
        loading = true;
        try
        {
            var conversation = await call(new("conversation", own.Id, peer.Id), stop.Token);
            var artifacts = await call(new("artifacts", own.Id), stop.Token);
            if (stop.IsCancellationRequested || Own?.Id != own.Id || recipient?.Id != peer.Id) return;
            Guid? selectedMessage = messages.SelectedItems.Count == 1 ? (messages.SelectedItems[0].Tag as NestAgentMessage)?.Id : null, selectedFile = SelectedFile?.Id;
            messages.BeginUpdate(); files.BeginUpdate(); messages.Items.Clear(); files.Items.Clear();
            foreach (var m in conversation.Messages ?? []) { var item = new ListViewItem([m.Sender == own.Id ? "You" : m.SenderOwner, (m.JobTag is null ? "" : "[" + m.JobTag + "] ") + m.Text.ReplaceLineEndings(" "), m.State]) { Tag = m }; messages.Items.Add(item); item.Selected = m.Id == selectedMessage; }
            foreach (var f in (artifacts.Artifacts ?? []).Where(f => f.Sender == own.Id && f.Recipient == peer.Id || f.Sender == peer.Id && f.Recipient == own.Id)) { var item = new ListViewItem([(f.JobTag is null ? "" : "[" + f.JobTag + "] ") + f.Name, $"{f.Length:N0} bytes", f.Complete ? "Ready" : $"{f.Uploaded:N0} uploaded"]) { Tag = f }; files.Items.Add(item); item.Selected = f.Id == selectedFile; }
            messages.EndUpdate(); files.EndUpdate();
            if (pendingMessage is { } pending && conversation.Messages?.Any(m => m.Id == pending.Id) == true) { pendingMessage = null; draft.Clear(); status.Text = "Nest confirmed the pending message."; }
        }
        catch (Exception ex) when (Expected(ex)) { if (!IsDisposed && !stop.IsCancellationRequested) { messages.Items.Clear(); files.Items.Clear(); detail.Clear(); status.Text = ex.Message; } }
        finally { loading = false; if (!IsDisposed) UpdateControls(); }
    }
    async Task Send()
    {
        if (!send.Enabled) return;
        pendingMessage ??= new("send", Own!.Id, recipient!.Id, Guid.NewGuid(), Text: draft.Text, JobTag: SelectedJobTag);
        busy = true; UpdateControls();
        try { await call(pendingMessage, stop.Token); pendingMessage = null; draft.Clear(); status.Text = "Queued. Watch delivery in the conversation."; }
        catch (Exception ex) when (Expected(ex)) { if (!IsDisposed && !stop.IsCancellationRequested) status.Text = "Delivery not confirmed. Retry keeps the same message ID. " + ex.Message; }
        finally { busy = false; if (!IsDisposed) { UpdateControls(); await Reload(); } }
    }
    async Task Upload()
    {
        if (busy || pendingUpload is not { } item) return;
        await Transfer(async ct => { await NestArtifactTransfer.Upload((request, token) => call(request with { JobTag = item.JobTag }, token), item.Agent, item.Recipient, item.Id, item.Path, Progress("Uploaded"), ct); pendingUpload = null; status.Text = "File ready for the recipient; SHA-256 verified by Nest."; });
    }
    async Task Save()
    {
        if (busy || Own is not { } own || SelectedFile is not { Complete: true } file) return;
        using var pick = new SaveFileDialog { FileName = file.Name, OverwritePrompt = true };
        if (pick.ShowDialog(this) != DialogResult.OK) return;
        await Transfer(async ct => { await NestArtifactTransfer.Download((request, token) => call(request with { JobTag = file.JobTag }, token), own.Id, file.Id, pick.FileName, Progress("Downloaded"), ct); status.Text = "Saved and SHA-256 verified."; });
    }
    async Task Remove()
    {
        if (busy || Own is not { } own || SelectedFile is not { } file || file.Sender != own.Id) return;
        await Transfer(async ct => { await call(new("artifact-delete", own.Id, Id: file.Id, JobTag: file.JobTag), ct); if (pendingUpload?.Id == file.Id) pendingUpload = null; status.Text = "Your upload was removed."; });
    }
    IProgress<long> Progress(string verb) => new Progress<long>(bytes => { if (!IsDisposed && transfer is not null) status.Text = $"{verb} {bytes:N0} bytes"; });
    async Task Transfer(Func<CancellationToken, Task> operation)
    {
        busy = true; transfer = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); UpdateControls();
        try { await operation(transfer.Token); }
        catch (Exception ex) when (Expected(ex)) { if (!IsDisposed && !stop.IsCancellationRequested) status.Text = ex is OperationCanceledException ? "Transfer stopped. Unfinished uploads can be resumed or removed." : ex.Message; }
        finally { transfer.Dispose(); transfer = null; busy = false; if (!IsDisposed) { UpdateControls(); await Reload(); } }
    }
    static bool Expected(Exception ex) => ex is IOException or HttpRequestException or OperationCanceledException or ArgumentException or InvalidOperationException or UnauthorizedAccessException;
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            try { stop.Cancel(); } catch (ObjectDisposedException) { }
            try { transfer?.Cancel(); } catch (ObjectDisposedException) { }
            stop.Dispose();
        }
        base.Dispose(disposing);
    }

    internal void PreviewConversation(bool showFiles)
    {
        if (!preview) throw new InvalidOperationException();
        sender.Items.Clear(); messages.Items.Clear(); files.Items.Clear();
        var own = new NestAgent(Guid.NewGuid(), "alex", "CRS review", "chat-a", ["crs"], null, "Reviewing tests", true, false, DateTimeOffset.UtcNow);
        recipient = own with { Id = Guid.NewGuid(), Owner = "morgan", Name = "CRS implementation", Thread = "chat-b" };
        sender.Items.Add(own); sender.SelectedItem = own;
        var message = new NestAgentMessage(Guid.NewGuid(), own.Id, "alex", recipient.Id, "Please verify the LabHost results.", "accepted", "The receiving Codex chat accepted the message.", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        messages.Items.Add(new ListViewItem(["You", message.Text, message.State]) { Tag = message, Selected = true });
        var file = new NestAgentArtifact(Guid.NewGuid(), own.Id, recipient.Id, "LabHost-results.zip", 240000, new string('A', 64), 240000, true, DateTimeOffset.UtcNow.AddDays(1));
        files.Items.Add(new ListViewItem([file.Name, "240,000 bytes", "Ready"]) { Tag = file, Selected = true });
        draft.Text = "The portable tests passed. Please review the handoff.";
        status.Text = "Signed in as alex · message accepted"; UpdateControls();
        var tabs = Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<TabControl>().Single(); tabs.SelectedIndex = showFiles ? 1 : 0;
        Application.DoEvents();
        if (showFiles) files.Items[0].Selected = true;
        UpdateControls();
        if (!send.Enabled || showFiles && (!save.Enabled || !remove.Enabled)) throw new Exception("Collaboration preview actions are unavailable.");
    }
}
