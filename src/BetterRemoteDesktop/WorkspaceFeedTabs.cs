using System.Text.Json;

namespace BetterRemoteDesktop;

// Owns feed pages in the same TabControl as desktop connections in both applications.
public sealed class WorkspaceFeedTabs : IDisposable
{
    public const string BirdBox = "BirdBox", CodexActivity = "Agentic Activity";
    private readonly TabControl tabs;
    private readonly Func<CancellationToken, Task<NestMessageFeedEntry[]>> messages;
    private readonly Func<CancellationToken, Task<NestRecentTrigger[]>> activity;
    private readonly Dictionary<string, TabPage> pages = [];
    private readonly Func<Guid, Guid, Guid, string, CancellationToken, Task<NestMessageReceipt>>? sendReply;
    private readonly Func<Guid, CancellationToken, Task<NestMessageReceipt>>? lookupReply;
    private readonly Func<string>? replyIdentity;
    public event EventHandler? Changed;
    public TabPage[] Pages => pages.Values.ToArray();

    public WorkspaceFeedTabs(TabControl tabs, Func<CancellationToken, Task<NestMessageFeedEntry[]>> messages,
        Func<CancellationToken, Task<NestRecentTrigger[]>> activity,
        Func<Guid, Guid, Guid, string, CancellationToken, Task<NestMessageReceipt>>? sendReply = null,
        Func<Guid, CancellationToken, Task<NestMessageReceipt>>? lookupReply = null, Func<string>? replyIdentity = null)
    { this.tabs = tabs; this.messages = messages; this.activity = activity; this.sendReply = sendReply; this.lookupReply = lookupReply; this.replyIdentity = replyIdentity; }

    public void Open(string name)
    {
        if (name is not (BirdBox or CodexActivity)) throw new ArgumentException("Unknown workspace feed.", nameof(name));
        if (!pages.TryGetValue(name, out var page))
        {
            page = new TabPage(name) { BackColor = AppAppearance.Background };
            var feed = new WorkspaceFeedPanel(name, messages, activity, sendReply, lookupReply, replyIdentity);
            page.Controls.Add(feed); pages.Add(name, page); tabs.TabPages.Add(page);
        }
        tabs.SelectedTab = page; Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Close(TabPage page)
    {
        if (!pages.TryGetValue(page.Text, out var existing) || existing != page) return;
        pages.Remove(page.Text); tabs.TabPages.Remove(page); page.Dispose(); Changed?.Invoke(this, EventArgs.Empty);
    }
    public void Dispose() { foreach (var page in Pages) Close(page); }
}

public sealed class WorkspaceFeedPanel : UserControl
{
    private readonly DataGridView grid = new() { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, RowHeadersVisible = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        MultiSelect = false, BorderStyle = BorderStyle.None };
    private readonly Label status = new() { Dock = DockStyle.Top, Height = 46, Padding = new(12, 0, 12, 0), TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 2000 };
    private readonly CancellationTokenSource stop = new();
    private readonly string name;
    private readonly Func<CancellationToken, Task<NestMessageFeedEntry[]>> messages;
    private readonly Func<CancellationToken, Task<NestRecentTrigger[]>> activity;
    private bool polling;
    private string? snapshot;
    private readonly BirdBoxConversation? conversation;
    public WorkspaceFeedPanel(string name, Func<CancellationToken, Task<NestMessageFeedEntry[]>> messages,
        Func<CancellationToken, Task<NestRecentTrigger[]>> activity,
        Func<Guid, Guid, Guid, string, CancellationToken, Task<NestMessageReceipt>>? sendReply = null,
        Func<Guid, CancellationToken, Task<NestMessageReceipt>>? lookupReply = null, Func<string>? replyIdentity = null)
    {
        this.name = name; this.messages = messages; this.activity = activity;
        Dock = DockStyle.Fill; AccessibleName = name; BackColor = AppAppearance.Background; ForeColor = AppAppearance.Text;
        grid.BackgroundColor = AppAppearance.Background;
        grid.DefaultCellStyle = new() { BackColor = AppAppearance.Surface, ForeColor = AppAppearance.Text,
            SelectionBackColor = AppAppearance.Selection, SelectionForeColor = AppAppearance.SelectedText,
            WrapMode = DataGridViewTriState.True, Padding = new Padding(8), Font = new Font("Segoe UI", 10) };
        grid.ColumnHeadersDefaultCellStyle = new() { BackColor = AppAppearance.Background, ForeColor = AppAppearance.Text,
            Font = new Font("Segoe UI", 10, FontStyle.Bold), Padding = new Padding(6) };
        grid.EnableHeadersVisualStyles = false; grid.ColumnHeadersHeight = 38;
        string[] columns = name == WorkspaceFeedTabs.BirdBox ? ["From session", "To session", "Message", "Created", "Receipt / state"]
            : ["Session", "Machine", "Source", "Tool", "Date / time"];
        foreach (string column in columns) grid.Columns.Add(column, column);
        if (name == WorkspaceFeedTabs.BirdBox) { grid.Columns[2].FillWeight = 260; grid.Columns[4].FillWeight = 150; }
        if (name == WorkspaceFeedTabs.BirdBox)
        {
            conversation = new BirdBoxConversation();
            Controls.Add(conversation);
            if (sendReply is not null)
            {
                var composer = new BirdBoxReplyComposer(sendReply, lookupReply, replyIdentity ?? (() => "Signed-in Nest account"));
                conversation.ReplyRequested += composer.ReplyTo;
                composer.Sent += async (_, _) => await RefreshFeed();
                Controls.Add(composer);
            }
        }
        else Controls.Add(grid);
        Controls.Add(status);
        CanReply = sendReply is not null;
        status.Text = name + " · Latest 50 · Live";
        timer.Tick += async (_, _) => await RefreshFeed();
        VisibleChanged += async (_, _) => { timer.Enabled = Visible; if (Visible) await RefreshFeed(); };
        timer.Start();
    }
    private bool CanReply { get; }

    public static NestRecentTrigger[] LatestActivity(IEnumerable<NestRecentTrigger> items) => items
        .Where(item => item is not null && item.At != default && BirdsEyeRecentDetails.ToolLabel(item) is not null)
        .GroupBy(item => Guid.Parse(item.Id!)).Select(group => group.OrderByDescending(i => !string.IsNullOrWhiteSpace(i.MachineName))
            .ThenByDescending(i => i.At).First()).OrderByDescending(i => i.At).ThenBy(i => i.Id, StringComparer.Ordinal).Take(50).ToArray();

    internal async Task RefreshFeed()
    {
        if (polling || IsDisposed || !Visible) return;
        polling = true;
        try
        {
            object[][] rows;
            if (name == WorkspaceFeedTabs.BirdBox)
            {
                var entries = (await messages(stop.Token)).OrderByDescending(e => e.Message.Created).ThenBy(e => e.Message.Id).Take(50).ToArray();
                if (IsDisposed || stop.IsCancellationRequested) return;
                string nextMessages = JsonSerializer.Serialize(entries);
                if (snapshot != nextMessages) { conversation!.SetMessages(entries, CanReply); snapshot = nextMessages; }
                status.Text = name + $" · {entries.Length} messages · Latest 50 · Live · Updated {DateTime.Now:t}";
                return;
            }
            else rows = LatestActivity(await activity(stop.Token)).Select(e => new object[] { e.SessionName ?? "Session name unavailable",
                e.MachineName ?? "Nest", e.Source!.ToUpperInvariant(), e.Tool!, e.At.ToLocalTime().ToString("g") }).ToArray();
            if (IsDisposed || stop.IsCancellationRequested) return;
            string next = JsonSerializer.Serialize(rows);
            if (snapshot != next)
            {
                int first = grid.FirstDisplayedScrollingRowIndex;
                grid.Rows.Clear(); foreach (var row in rows) grid.Rows.Add(row);
                if (first > 0 && first < grid.Rows.Count) grid.FirstDisplayedScrollingRowIndex = first;
                snapshot = next;
            }
            status.Text = name + $" · {rows.Length} shown · Latest 50 · Live · Updated {DateTime.Now:t}";
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException or JsonException)
        {
            if (!IsDisposed) { grid.Rows.Clear(); conversation?.ClearMessages(); snapshot = null; status.Text = name + " · Could not refresh · " + ex.Message; }
        }
        finally { polling = false; }
    }
    protected override void Dispose(bool disposing)
    { if (disposing) { timer.Dispose(); stop.Cancel(); stop.Dispose(); grid.Dispose(); } base.Dispose(disposing); }
}
