namespace BetterRemoteDesktop;

public sealed class FileWindow : Form
{
    private readonly Connection connection;
    private readonly ListView list = new() { Dock = DockStyle.Fill, View = View.Details, MultiSelect = false, FullRowSelect = true };
    private readonly Button refresh = new() { Text = "Refresh", AutoSize = true };
    private readonly Button send = new() { Text = "Send file…", AutoSize = true };
    private readonly Button save = new() { Text = "Save selected…", AutoSize = true };
    private readonly Button cancel = new() { Text = "Cancel transfer", AutoSize = true };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 30, AutoEllipsis = true };
    private CancellationTokenSource? operation;
    private bool closing;

    public FileWindow(Connection connection, string name)
    {
        this.connection = connection;
        Text = $"Files — {name}";
        Icon = AppBrand.WindowIcon;
        ClientSize = new Size(570, 390);
        MinimumSize = new Size(430, 290);
        StartPosition = FormStartPosition.CenterParent;
        list.Columns.Add("Shared file", 360);
        list.Columns.Add("Bytes", 120, HorizontalAlignment.Right);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(5) };
        actions.Controls.AddRange([refresh, send, save, cancel]);
        Controls.Add(list);
        Controls.Add(status);
        Controls.Add(actions);
        list.SelectedIndexChanged += (_, _) => UpdateButtons();
        refresh.Click += async (_, _) => await Run(RefreshFiles);
        send.Click += async (_, _) =>
        {
            using var file = new OpenFileDialog();
            if (file.ShowDialog(this) != DialogResult.OK) return;
            await Run(async ct =>
            {
                await using (var remote = await Open(ct))
                    await remote.UploadFile(file.FileName, Progress("Sent"), ct);
                await RefreshFiles(ct);
                status.Text = $"Sent {Path.GetFileName(file.FileName)}.";
            });
        };
        save.Click += async (_, _) =>
        {
            if (list.SelectedItems.Count != 1 || list.SelectedItems[0].Tag is not SharedFile selected) return;
            using var file = new SaveFileDialog { FileName = selected.Name, OverwritePrompt = false };
            if (file.ShowDialog(this) != DialogResult.OK) return;
            await Run(async ct =>
            {
                await using var remote = await Open(ct);
                await remote.DownloadFile(selected.Name, file.FileName, Progress("Received"), ct);
                status.Text = $"Saved {Path.GetFileName(file.FileName)}.";
            });
        };
        cancel.Click += (_, _) => operation?.Cancel();
        Shown += async (_, _) => await Run(RefreshFiles);
        FormClosing += (_, e) =>
        {
            if (operation is null) return;
            e.Cancel = true;
            closing = true;
            operation.Cancel();
        };
        UpdateButtons();
    }

    private async Task<Remote> Open(CancellationToken ct)
    {
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        setup.CancelAfter(TimeSpan.FromSeconds(8));
        return await Remote.Open(connection, setup.Token);
    }

    private async Task RefreshFiles(CancellationToken ct)
    {
        await using var remote = await Open(ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var entries = await remote.ListFiles(deadline.Token);
        list.Items.Clear();
        list.Items.AddRange(entries.Select(f => new ListViewItem([f.Name, f.Length.ToString("N0")]) { Tag = f }).ToArray());
        status.Text = entries.Length == 0 ? "The host’s transfer folder is empty." : $"{entries.Length} shared file(s).";
    }

    private IProgress<long> Progress(string verb) => new Progress<long>(count =>
    {
        if (operation is not null && !IsDisposed) status.Text = $"{verb} {count:N0} bytes…";
    });

    private async Task Run(Func<CancellationToken, Task> work)
    {
        if (operation is not null) return;
        using var stop = new CancellationTokenSource();
        operation = stop;
        status.Text = "Connecting…";
        UpdateButtons();
        try { await work(stop.Token); }
        catch (OperationCanceledException) { status.Text = stop.IsCancellationRequested ? "Canceled." : "The operation timed out."; }
        catch (Exception ex) { status.Text = ex.Message; }
        finally
        {
            operation = null;
            if (closing) Close();
            else UpdateButtons();
        }
    }

    private void UpdateButtons()
    {
        refresh.Enabled = send.Enabled = operation is null;
        save.Enabled = operation is null && list.SelectedItems.Count == 1;
        cancel.Enabled = operation is not null;
    }
}
