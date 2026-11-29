namespace BetterRemoteDesktop;

internal sealed class BirdBoxReplyComposer : TableLayoutPanel
{
    private readonly Func<Guid, Guid, Guid, string, CancellationToken, Task<NestMessageReceipt>> sendReply;
    private readonly Func<Guid, CancellationToken, Task<NestMessageReceipt>>? lookupReply;
    private readonly Func<string> identity;
    private readonly Label heading = new() { AutoSize = true, Dock = DockStyle.Fill };
    private readonly TextBox text = new() { Multiline = true, Height = 86, Dock = DockStyle.Fill,
        MaxLength = NestCollaborationProtocol.MaxMessageChars, ScrollBars = ScrollBars.Vertical, AccessibleName = "Reply text" };
    private readonly Label result = new() { AutoSize = true, Dock = DockStyle.Fill };
    private readonly Button send = new() { Text = "Send reply", AutoSize = true, AccessibleName = "Send BirdBox reply" };
    private readonly Button check = new() { Text = "Check receipt", AutoSize = true, Visible = false };
    private readonly Button copyId = new() { Text = "Copy send ID", AutoSize = true, Visible = false };
    private readonly Button cancel = new() { Text = "Cancel", AutoSize = true };
    private readonly CancellationTokenSource stop = new();
    private NestMessageFeedEntry? original;
    private Guid recipient;
    private Guid? pending;
    private bool busy;
    internal event EventHandler? Sent;

    internal BirdBoxReplyComposer(Func<Guid, Guid, Guid, string, CancellationToken, Task<NestMessageReceipt>> sendReply,
        Func<Guid, CancellationToken, Task<NestMessageReceipt>>? lookupReply, Func<string> identity)
    {
        this.sendReply = sendReply; this.lookupReply = lookupReply; this.identity = identity;
        Dock = DockStyle.Bottom; AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        ColumnCount = 1; RowCount = 4; Padding = new Padding(16, 10, 16, 12); Visible = false;
        ColumnStyles.Add(new(SizeType.Percent, 100));
        for (int i = 0; i < 4; i++) RowStyles.Add(new(SizeType.AutoSize));
        BackColor = text.BackColor = AppAppearance.Surface; ForeColor = text.ForeColor = AppAppearance.Text;
        result.ForeColor = AppAppearance.Muted;
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Margin = new Padding(0, 6, 0, 0) };
        foreach (var button in new[] { send, check, copyId, cancel }) { AppAppearance.StyleButton(button); actions.Controls.Add(button); }
        Controls.Add(heading); Controls.Add(text); Controls.Add(actions); Controls.Add(result);
        send.Click += async (_, _) => await Send();
        check.Click += async (_, _) => await CheckReceipt();
        copyId.Click += (_, _) => { if (pending is { } id) Clipboard.SetText(id.ToString()); };
        cancel.Click += (_, _) => { if (pending is null && !busy) { text.Clear(); Visible = false; original = null; } };
    }

    internal void ReplyTo(NestMessageFeedEntry entry)
    {
        if (pending is not null || busy) { Visible = true; result.Text = "Resolve the pending send using Check receipt before starting another reply."; return; }
        original = entry;
        bool ownHuman = entry.Message.SenderKind == "human" &&
            string.Equals(entry.Message.SenderOwner, identity(), StringComparison.OrdinalIgnoreCase);
        recipient = ownHuman ? entry.Message.Recipient : entry.Message.Sender;
        string name = ownHuman ? entry.RecipientName : entry.SenderName;
        heading.Text = "Reply to " + name + " · Sending as " + identity() + " (human)";
        text.Clear(); result.Text = "Your reply goes to this session through BirdBox.";
        send.Enabled = text.Enabled = cancel.Enabled = true;
        check.Visible = copyId.Visible = false; Visible = true; text.Focus();
    }

    private async Task Send()
    {
        if (busy || pending is not null || original is null || string.IsNullOrWhiteSpace(text.Text)) return;
        pending = Guid.NewGuid(); busy = true;
        send.Enabled = text.Enabled = cancel.Enabled = false;
        result.Text = "Sending…";
        try { Observe(await sendReply(original.Message.Id, recipient, pending.Value, text.Text, stop.Token)); }
        catch (NestHumanReplyRejectedException ex)
        {
            if (!IsDisposed)
            {
                pending = null; send.Enabled = text.Enabled = cancel.Enabled = true;
                check.Visible = copyId.Visible = false;
                result.Text = "Reply was not sent: " + ex.Message;
            }
        }
        catch (Exception ex) when (Expected(ex)) { if (!IsDisposed) Uncertain(ex.Message); }
        finally { busy = false; }
    }

    private async Task CheckReceipt()
    {
        if (busy || pending is not { } id || lookupReply is null) return;
        busy = true; check.Enabled = false;
        try { Observe(await lookupReply(id, stop.Token)); }
        catch (Exception ex) when (Expected(ex)) { if (!IsDisposed) Uncertain(ex.Message); }
        finally { busy = false; if (!IsDisposed) check.Enabled = true; }
    }

    private void Observe(NestMessageReceipt receipt)
    {
        if (IsDisposed) return;
        if (receipt.MessageId != pending) throw new InvalidDataException("The receipt identifies a different send.");
        if (receipt.DeliveryState == "unknown") { Uncertain("Nest has not confirmed this send."); return; }
        result.Text = "Reply recorded · " + receipt.DeliveryState;
        pending = null; original = null; text.Clear(); Visible = false; Sent?.Invoke(this, EventArgs.Empty);
    }

    private void Uncertain(string error)
    {
        result.Text = "Delivery is unconfirmed. No resend was made. " + error + "\nSend ID: " + pending;
        check.Visible = lookupReply is not null; copyId.Visible = true;
    }
    private static bool Expected(Exception e) => e is IOException or HttpRequestException or InvalidOperationException or ArgumentException or OperationCanceledException or System.Text.Json.JsonException;
    protected override void Dispose(bool disposing)
    { if (disposing) { stop.Cancel(); stop.Dispose(); } base.Dispose(disposing); }
}
