using System.Diagnostics;
using System.Globalization;

namespace BetterRemoteDesktop;

// Native Explorer-style BiRD Share Browser with 64-bit streaming transfers (no 50 MB / 4 GB limit),
// recursive folder download/upload, drag-and-drop, and optional unlimited CfApi drive-letter mounting.
public sealed class ShareBrowserForm : Form
{
    private readonly NestResourceDescriptor resource;
    private readonly BiRDShareClient client;
    private readonly bool readWrite;
    private readonly string brandName;

    private readonly TextBox pathBox;
    private readonly Button upBtn;
    private readonly Button refreshBtn;
    private readonly Button downloadBtn;
    private readonly Button uploadFilesBtn;
    private readonly Button uploadFolderBtn;
    private readonly Button newFolderBtn;
    private readonly Button renameBtn;
    private readonly Button deleteBtn;
    private readonly Button mountDriveBtn;
    private readonly Button openBrowserBtn;
    private readonly ListView listView;
    private readonly Label statusLabel;
    private readonly ProgressBar progressBar;
    private readonly Button cancelBtn;

    private string currentPath = "";
    private IReadOnlyList<BiRDShareEntry> currentEntries = [];
    private int sortColumn;
    private bool sortAscending = true;
    private CancellationTokenSource? transferCts;
    private bool busy;

    public ShareBrowserForm(NestResourceDescriptor resource, string brandName = "BiRD")
    {
        this.resource = resource;
        this.brandName = string.IsNullOrWhiteSpace(brandName) ? "BiRD" : brandName;
        readWrite = string.Equals(resource.AccessMode, HostResourceProtocol.AccessReadWrite, StringComparison.OrdinalIgnoreCase);
        client = new BiRDShareClient(resource.AccessUrl!, resource.Name, readWrite);

        Text = $"{resource.Name} — {resource.HostName} ({(readWrite ? "Read-Write" : "Read-Only")})";
        Size = new Size(980, 640);
        MinimumSize = new Size(760, 480);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(18, 22, 30);
        ForeColor = Color.FromArgb(234, 240, 248);
        Font = new Font("Segoe UI", 9.5f);
        AllowDrop = true;

        var topPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 82,
            BackColor = Color.FromArgb(24, 30, 42),
            Padding = new Padding(10, 8, 10, 6)
        };

        // Row 1: Navigation + Path bar
        var navRow = new Panel { Dock = DockStyle.Top, Height = 32, BackColor = Color.Transparent };
        upBtn = MakeButton("Up", 52);
        upBtn.Dock = DockStyle.Left;
        upBtn.Click += async (_, _) => await NavigateUpAsync();

        refreshBtn = MakeButton("Refresh", 72);
        refreshBtn.Dock = DockStyle.Left;
        refreshBtn.Click += async (_, _) => await LoadDirectoryAsync(currentPath);

        pathBox = new TextBox
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(14, 18, 26),
            ForeColor = Color.FromArgb(236, 242, 250),
            BorderStyle = BorderStyle.FixedSingle,
            Font = new Font("Consolas", 9.5f),
            Text = "/"
        };
        pathBox.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                await LoadDirectoryAsync(pathBox.Text);
            }
        };

        var navSpacer = new Panel { Dock = DockStyle.Left, Width = 8, BackColor = Color.Transparent };
        var navSpacer2 = new Panel { Dock = DockStyle.Left, Width = 6, BackColor = Color.Transparent };
        navRow.Controls.Add(pathBox);
        navRow.Controls.Add(navSpacer);
        navRow.Controls.Add(refreshBtn);
        navRow.Controls.Add(navSpacer2);
        navRow.Controls.Add(upBtn);

        // Row 2: Action toolbar
        var actionRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 32,
            BackColor = Color.Transparent,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Padding = new Padding(0, 4, 0, 0)
        };

        downloadBtn = MakeButton("Download", 86, accent: true);
        downloadBtn.Click += async (_, _) => await DownloadSelectedAsync();

        uploadFilesBtn = MakeButton("Upload Files", 96);
        uploadFilesBtn.Enabled = readWrite;
        uploadFilesBtn.Click += async (_, _) => await UploadFilesDialogAsync();

        uploadFolderBtn = MakeButton("Upload Folder", 104);
        uploadFolderBtn.Enabled = readWrite;
        uploadFolderBtn.Click += async (_, _) => await UploadFolderDialogAsync();

        newFolderBtn = MakeButton("New Folder", 90);
        newFolderBtn.Enabled = readWrite;
        newFolderBtn.Click += async (_, _) => await CreateFolderPromptAsync();

        renameBtn = MakeButton("Rename", 72);
        renameBtn.Enabled = readWrite;
        renameBtn.Click += async (_, _) => await RenameSelectedAsync();

        deleteBtn = MakeButton("Delete", 68);
        deleteBtn.Enabled = readWrite;
        deleteBtn.Click += async (_, _) => await DeleteSelectedAsync();

        mountDriveBtn = MakeButton("Mount Drive…", 118, accent: false);
        mountDriveBtn.Click += (_, _) => ToggleMountDrive();

        openBrowserBtn = MakeButton("Browser", 72);
        openBrowserBtn.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(client.BuildUri(currentPath).AbsoluteUri) { UseShellExecute = true }); }
            catch { }
        };

        actionRow.Controls.AddRange([
            downloadBtn, uploadFilesBtn, uploadFolderBtn, newFolderBtn, renameBtn, deleteBtn, mountDriveBtn, openBrowserBtn
        ]);

        topPanel.Controls.Add(navRow);
        topPanel.Controls.Add(actionRow);

        // Main file list
        listView = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = true,
            GridLines = false,
            HideSelection = false,
            BorderStyle = BorderStyle.None,
            BackColor = Color.FromArgb(16, 20, 28),
            ForeColor = Color.FromArgb(234, 240, 248),
            AllowDrop = true
        };
        listView.Columns.Add("Name", 440);
        listView.Columns.Add("Type", 120);
        listView.Columns.Add("Size", 120, HorizontalAlignment.Right);
        listView.Columns.Add("Modified", 180);

        listView.ColumnClick += (_, e) =>
        {
            if (sortColumn == e.Column) sortAscending = !sortAscending;
            else { sortColumn = e.Column; sortAscending = true; }
            RenderEntries();
        };
        listView.ItemActivate += async (_, _) => await ActivateSelectedAsync();
        listView.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Back) { e.SuppressKeyPress = true; await NavigateUpAsync(); }
            else if (e.KeyCode == Keys.F5) { e.SuppressKeyPress = true; await LoadDirectoryAsync(currentPath); }
            else if (e.KeyCode == Keys.F2 && readWrite) { e.SuppressKeyPress = true; await RenameSelectedAsync(); }
            else if (e.KeyCode == Keys.Delete && readWrite) { e.SuppressKeyPress = true; await DeleteSelectedAsync(); }
        };
        listView.DragEnter += OnDragEnterFiles;
        listView.DragDrop += OnDragDropFiles;
        DragEnter += OnDragEnterFiles;
        DragDrop += OnDragDropFiles;

        var ctxMenu = new ContextMenuStrip();
        ctxMenu.Items.Add("Download To…", null, async (_, _) => await DownloadSelectedAsync());
        ctxMenu.Items.Add("Open (Download to Temp)", null, async (_, _) => await ActivateSelectedAsync());
        if (readWrite)
        {
            ctxMenu.Items.Add(new ToolStripSeparator());
            ctxMenu.Items.Add("Rename", null, async (_, _) => await RenameSelectedAsync());
            ctxMenu.Items.Add("Delete", null, async (_, _) => await DeleteSelectedAsync());
        }
        listView.ContextMenuStrip = ctxMenu;

        // Bottom status + progress bar
        var bottomPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 36,
            BackColor = Color.FromArgb(24, 30, 42),
            Padding = new Padding(10, 6, 10, 6)
        };
        statusLabel = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(182, 196, 214),
            AutoEllipsis = true,
            Text = "Connecting to host share…"
        };
        progressBar = new ProgressBar
        {
            Dock = DockStyle.Right,
            Width = 200,
            Visible = false,
            Style = ProgressBarStyle.Continuous
        };
        cancelBtn = MakeButton("Cancel", 68);
        cancelBtn.Dock = DockStyle.Right;
        cancelBtn.Visible = false;
        cancelBtn.Click += (_, _) => { try { transferCts?.Cancel(); } catch { } };

        var progSpacer = new Panel { Dock = DockStyle.Right, Width = 8, BackColor = Color.Transparent };
        bottomPanel.Controls.Add(statusLabel);
        bottomPanel.Controls.Add(progSpacer);
        bottomPanel.Controls.Add(progressBar);
        bottomPanel.Controls.Add(cancelBtn);

        Controls.Add(listView);
        Controls.Add(topPanel);
        Controls.Add(bottomPanel);

        Shown += async (_, _) =>
        {
            RefreshMountButton();
            await LoadDirectoryAsync("");
        };
        FormClosed += (_, _) =>
        {
            try { transferCts?.Cancel(); } catch { }
            client.Dispose();
        };
    }

    private static Button MakeButton(string text, int width, bool accent = false)
    {
        var b = new Button
        {
            Text = text,
            Width = width,
            Height = 26,
            FlatStyle = FlatStyle.Flat,
            BackColor = accent ? Color.FromArgb(38, 114, 214) : Color.FromArgb(36, 44, 60),
            ForeColor = Color.FromArgb(240, 245, 252),
            Cursor = Cursors.Hand,
            Margin = new Padding(0, 0, 6, 0)
        };
        b.FlatAppearance.BorderColor = accent ? Color.FromArgb(66, 142, 240) : Color.FromArgb(58, 70, 92);
        b.FlatAppearance.BorderSize = 1;
        return b;
    }

    private void RefreshMountButton()
    {
        var mount = BiRDCloudDriveManager.GetMount(resource.Id);
        if (mount is not null)
        {
            mountDriveBtn.Text = $"Unmount {mount.DriveLetter}:";
            mountDriveBtn.BackColor = Color.FromArgb(42, 126, 86);
        }
        else
        {
            mountDriveBtn.Text = "Mount Drive…";
            mountDriveBtn.BackColor = Color.FromArgb(36, 44, 60);
        }
    }

    private void ToggleMountDrive()
    {
        var existing = BiRDCloudDriveManager.GetMount(resource.Id);
        if (existing is not null)
        {
            char oldLetter = existing.DriveLetter;
            BiRDCloudDriveManager.Unmount(resource.Id);
            RefreshMountButton();
            statusLabel.Text = $"Unmounted drive {oldLetter}:\\";
            return;
        }

        var available = CloudDriveMount.GetAvailableDriveLetters();
        if (available.Count == 0)
        {
            MessageBox.Show(this, "No free drive letters (D: through Z:) are available on this PC.", "Mount Drive", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        char? chosen = PromptDriveLetter(available);
        if (chosen is null) return;

        try
        {
            var mount = BiRDCloudDriveManager.MountOrGet(resource, chosen.Value);
            RefreshMountButton();
            statusLabel.Text = $"Mounted {mount.DriveRoot} (Unlimited 64-bit Explorer Drive — no 50 MB or 4 GB limit)";
            try { Process.Start(new ProcessStartInfo(mount.DriveRoot) { UseShellExecute = true }); } catch { }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not mount drive {chosen.Value}:\\\n\n{ex.Message}", "Mount Drive Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private char? PromptDriveLetter(IReadOnlyList<char> available)
    {
        using var dlg = new Form
        {
            Text = $"Mount {brandName} Unlimited Drive",
            Size = new Size(370, 175),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = BackColor,
            ForeColor = ForeColor,
            Font = Font
        };
        var lbl = new Label
        {
            Text = $"Mount \"{resource.Name}\" as a native Windows Explorer drive\n(streams on demand with no 50 MB or 4 GB file limit):",
            Location = new Point(14, 14),
            Size = new Size(330, 38)
        };
        var combo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Location = new Point(14, 60),
            Width = 110,
            BackColor = Color.FromArgb(26, 32, 44),
            ForeColor = ForeColor
        };
        foreach (char c in available) combo.Items.Add($"{c}:\\");
        combo.SelectedIndex = 0;

        var ok = MakeButton("Mount", 86, accent: true);
        ok.Location = new Point(164, 96);
        ok.DialogResult = DialogResult.OK;
        var cancel = MakeButton("Cancel", 80);
        cancel.Location = new Point(258, 96);
        cancel.DialogResult = DialogResult.Cancel;

        dlg.Controls.AddRange([lbl, combo, ok, cancel]);
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;
        return dlg.ShowDialog(this) == DialogResult.OK && combo.SelectedItem is string s && s.Length > 0 ? s[0] : null;
    }

    private async Task LoadDirectoryAsync(string relPath)
    {
        string normalized = BiRDShareClient.NormalizeRelativePath(relPath);
        statusLabel.Text = "Loading…";
        try
        {
            var listing = await client.ListDirectoryAsync(normalized, CancellationToken.None);
            currentPath = listing.Path;
            currentEntries = listing.Entries;
            pathBox.Text = string.IsNullOrEmpty(currentPath) ? "/" : "/" + currentPath;
            upBtn.Enabled = !string.IsNullOrEmpty(currentPath);
            RenderEntries();
            long totalBytes = currentEntries.Where(e => !e.IsDirectory).Sum(e => e.Size);
            int dirCount = currentEntries.Count(e => e.IsDirectory);
            int fileCount = currentEntries.Count - dirCount;
            var mount = BiRDCloudDriveManager.GetMount(resource.Id);
            string mountNote = mount is not null ? $" · Mounted at {mount.DriveRoot}" : "";
            statusLabel.Text = $"{dirCount} folder(s), {fileCount} file(s) · {FormatSize(totalBytes)}{(readWrite ? " · Drop files here to upload" : " · Read-only")}{mountNote}";
        }
        catch (Exception ex)
        {
            statusLabel.Text = "Error: " + ex.Message;
        }
    }

    private void RenderEntries()
    {
        IEnumerable<BiRDShareEntry> ordered = sortColumn switch
        {
            1 => sortAscending
                ? currentEntries.OrderBy(e => !e.IsDirectory).ThenBy(e => EntryType(e), StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : currentEntries.OrderBy(e => !e.IsDirectory).ThenByDescending(e => EntryType(e), StringComparer.OrdinalIgnoreCase).ThenByDescending(e => e.Name, StringComparer.OrdinalIgnoreCase),
            2 => sortAscending
                ? currentEntries.OrderBy(e => !e.IsDirectory).ThenBy(e => e.Size).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : currentEntries.OrderBy(e => !e.IsDirectory).ThenByDescending(e => e.Size).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
            3 => sortAscending
                ? currentEntries.OrderBy(e => !e.IsDirectory).ThenBy(e => e.ModifiedUtc)
                : currentEntries.OrderBy(e => !e.IsDirectory).ThenByDescending(e => e.ModifiedUtc),
            _ => sortAscending
                ? currentEntries.OrderBy(e => !e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : currentEntries.OrderBy(e => !e.IsDirectory).ThenByDescending(e => e.Name, StringComparer.OrdinalIgnoreCase)
        };

        listView.BeginUpdate();
        listView.Items.Clear();
        foreach (var e in ordered)
        {
            var item = new ListViewItem(e.IsDirectory ? $"[DIR]  {e.Name}" : e.Name) { Tag = e };
            item.SubItems.Add(EntryType(e));
            item.SubItems.Add(e.IsDirectory ? "" : FormatSize(e.Size));
            item.SubItems.Add(e.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            if (e.IsDirectory) item.ForeColor = Color.FromArgb(148, 206, 255);
            listView.Items.Add(item);
        }
        listView.EndUpdate();
    }

    private async Task NavigateUpAsync()
    {
        if (string.IsNullOrEmpty(currentPath)) return;
        int slash = currentPath.LastIndexOf('/');
        string parent = slash > 0 ? currentPath[..slash] : "";
        await LoadDirectoryAsync(parent);
    }

    private async Task ActivateSelectedAsync()
    {
        if (busy || listView.SelectedItems.Count == 0) return;
        if (listView.SelectedItems[0].Tag is not BiRDShareEntry entry) return;
        if (entry.IsDirectory)
        {
            await LoadDirectoryAsync(BiRDShareClient.CombineRelativePath(currentPath, entry.Name));
            return;
        }

        // Download file to a clean per-share temp folder and open it with Windows default handler
        string tempDir = Path.Combine(Path.GetTempPath(), "BiRDSharePreview");
        Directory.CreateDirectory(tempDir);
        string dest = Path.Combine(tempDir, entry.Name);
        string remote = BiRDShareClient.CombineRelativePath(currentPath, entry.Name);
        await RunTransferAsync($"Downloading {entry.Name}…", async (progress, ct) =>
        {
            await client.DownloadFileAsync(remote, dest, progress, ct);
        }, onSuccess: () =>
        {
            try { Process.Start(new ProcessStartInfo(dest) { UseShellExecute = true }); }
            catch (Exception ex) { statusLabel.Text = $"Saved to {dest} (could not auto-open: {ex.Message})"; }
        });
    }

    private async Task DownloadSelectedAsync()
    {
        if (busy) return;
        var selected = listView.SelectedItems.Cast<ListViewItem>()
            .Select(i => i.Tag as BiRDShareEntry)
            .Where(e => e is not null)
            .Cast<BiRDShareEntry>()
            .ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "Select one or more files or folders to download.", "Download", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (selected.Count == 1 && !selected[0].IsDirectory)
        {
            using var sfd = new SaveFileDialog { FileName = selected[0].Name, Title = "Save Remote File" };
            if (sfd.ShowDialog(this) != DialogResult.OK) return;
            string remote = BiRDShareClient.CombineRelativePath(currentPath, selected[0].Name);
            await RunTransferAsync($"Downloading {selected[0].Name}…",
                (progress, ct) => client.DownloadFileAsync(remote, sfd.FileName, progress, ct),
                onSuccess: () => statusLabel.Text = $"Downloaded to {sfd.FileName}");
            return;
        }

        using var fbd = new FolderBrowserDialog { Description = "Choose destination folder for download", UseDescriptionForTitle = true };
        if (fbd.ShowDialog(this) != DialogResult.OK) return;
        string destRoot = fbd.SelectedPath;

        await RunTransferAsync($"Downloading {selected.Count} item(s)…", async (progress, ct) =>
        {
            foreach (var entry in selected)
            {
                ct.ThrowIfCancellationRequested();
                string remote = BiRDShareClient.CombineRelativePath(currentPath, entry.Name);
                string local = Path.Combine(destRoot, entry.Name);
                if (entry.IsDirectory)
                    await client.DownloadDirectoryRecursiveAsync(remote, local, progress, ct);
                else
                    await client.DownloadFileAsync(remote, local, progress, ct);
            }
        }, onSuccess: () => statusLabel.Text = $"Downloaded {selected.Count} item(s) to {destRoot}");
    }

    private async Task UploadFilesDialogAsync()
    {
        if (busy || !readWrite) return;
        using var ofd = new OpenFileDialog { Multiselect = true, Title = "Select Files to Upload" };
        if (ofd.ShowDialog(this) != DialogResult.OK || ofd.FileNames.Length == 0) return;
        await UploadLocalPathsAsync(ofd.FileNames);
    }

    private async Task UploadFolderDialogAsync()
    {
        if (busy || !readWrite) return;
        using var fbd = new FolderBrowserDialog { Description = "Select Folder to Upload", UseDescriptionForTitle = true };
        if (fbd.ShowDialog(this) != DialogResult.OK) return;
        await UploadLocalPathsAsync([fbd.SelectedPath]);
    }

    private void OnDragEnterFiles(object? sender, DragEventArgs e)
    {
        if (readWrite && !busy && e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
            e.Effect = DragDropEffects.Copy;
        else
            e.Effect = DragDropEffects.None;
    }

    private async void OnDragDropFiles(object? sender, DragEventArgs e)
    {
        if (!readWrite || busy) return;
        if (e.Data?.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
            await UploadLocalPathsAsync(paths);
    }

    private async Task UploadLocalPathsAsync(string[] localPaths)
    {
        await RunTransferAsync($"Uploading {localPaths.Length} item(s)…", async (progress, ct) =>
        {
            foreach (string path in localPaths)
            {
                ct.ThrowIfCancellationRequested();
                if (Directory.Exists(path))
                {
                    await client.UploadDirectoryRecursiveAsync(path, currentPath, progress, ct);
                }
                else if (File.Exists(path))
                {
                    string remote = BiRDShareClient.CombineRelativePath(currentPath, Path.GetFileName(path));
                    await client.UploadFileAsync(path, remote, progress, ct);
                }
            }
        }, onSuccess: async () => await LoadDirectoryAsync(currentPath));
    }

    private async Task CreateFolderPromptAsync()
    {
        if (busy || !readWrite) return;
        string? name = PromptText("New Folder", "Folder name:", "");
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            await client.CreateDirectoryAsync(BiRDShareClient.CombineRelativePath(currentPath, name.Trim()), CancellationToken.None);
            await LoadDirectoryAsync(currentPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Create Folder Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task RenameSelectedAsync()
    {
        if (busy || !readWrite || listView.SelectedItems.Count != 1) return;
        if (listView.SelectedItems[0].Tag is not BiRDShareEntry entry) return;
        string? nextName = PromptText("Rename", "New name:", entry.Name);
        if (string.IsNullOrWhiteSpace(nextName) || string.Equals(nextName.Trim(), entry.Name, StringComparison.Ordinal)) return;
        try
        {
            string from = BiRDShareClient.CombineRelativePath(currentPath, entry.Name);
            string to = BiRDShareClient.CombineRelativePath(currentPath, nextName.Trim());
            await client.MoveAsync(from, to, CancellationToken.None);
            await LoadDirectoryAsync(currentPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Rename Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task DeleteSelectedAsync()
    {
        if (busy || !readWrite || listView.SelectedItems.Count == 0) return;
        var selected = listView.SelectedItems.Cast<ListViewItem>()
            .Select(i => i.Tag as BiRDShareEntry)
            .Where(e => e is not null)
            .Cast<BiRDShareEntry>()
            .ToList();
        string prompt = selected.Count == 1
            ? $"Delete \"{selected[0].Name}\" from {resource.HostName}?"
            : $"Delete {selected.Count} selected items from {resource.HostName}?";
        if (MessageBox.Show(this, prompt, "Confirm Delete", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            return;

        try
        {
            foreach (var entry in selected)
                await client.DeleteAsync(BiRDShareClient.CombineRelativePath(currentPath, entry.Name), CancellationToken.None);
            await LoadDirectoryAsync(currentPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Delete Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task RunTransferAsync(string initialStatus, Func<IProgress<BiRDTransferProgress>, CancellationToken, Task> work, Action? onSuccess = null)
    {
        if (busy) return;
        busy = true;
        SetActionsEnabled(false);
        progressBar.Value = 0;
        progressBar.Visible = true;
        cancelBtn.Visible = true;
        statusLabel.Text = initialStatus;

        transferCts = new CancellationTokenSource();
        var progress = new Progress<BiRDTransferProgress>(p =>
        {
            if (IsDisposed) return;
            if (p.TotalBytes > 0)
            {
                int pct = (int)Math.Clamp(p.BytesTransferred * 100L / p.TotalBytes, 0, 100);
                progressBar.Style = ProgressBarStyle.Continuous;
                progressBar.Value = pct;
            }
            else
            {
                progressBar.Style = ProgressBarStyle.Marquee;
            }
            string speed = p.BytesPerSecond > 0 ? $" · {FormatSize((long)p.BytesPerSecond)}/s" : "";
            string count = p.TotalFiles > 1 ? $" ({Math.Min(p.FilesCompleted + 1, p.TotalFiles)}/{p.TotalFiles})" : "";
            statusLabel.Text = $"{p.CurrentItem}{count} — {FormatSize(p.BytesTransferred)} / {FormatSize(p.TotalBytes)}{speed}";
        });

        try
        {
            await work(progress, transferCts.Token);
            onSuccess?.Invoke();
        }
        catch (OperationCanceledException)
        {
            statusLabel.Text = "Transfer canceled.";
        }
        catch (Exception ex)
        {
            statusLabel.Text = "Transfer failed: " + ex.Message;
            MessageBox.Show(this, ex.Message, "Transfer Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            busy = false;
            progressBar.Visible = false;
            cancelBtn.Visible = false;
            SetActionsEnabled(true);
            transferCts.Dispose();
            transferCts = null;
        }
    }

    private void SetActionsEnabled(bool enabled)
    {
        downloadBtn.Enabled = enabled;
        uploadFilesBtn.Enabled = enabled && readWrite;
        uploadFolderBtn.Enabled = enabled && readWrite;
        newFolderBtn.Enabled = enabled && readWrite;
        renameBtn.Enabled = enabled && readWrite;
        deleteBtn.Enabled = enabled && readWrite;
        refreshBtn.Enabled = enabled;
        upBtn.Enabled = enabled && !string.IsNullOrEmpty(currentPath);
    }

    private string? PromptText(string title, string label, string initial)
    {
        using var dlg = new Form
        {
            Text = title,
            Size = new Size(380, 145),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = BackColor,
            ForeColor = ForeColor,
            Font = Font
        };
        var lbl = new Label { Text = label, Location = new Point(14, 14), AutoSize = true };
        var tb = new TextBox
        {
            Text = initial,
            Location = new Point(14, 38),
            Width = 336,
            BackColor = Color.FromArgb(14, 18, 26),
            ForeColor = ForeColor,
            BorderStyle = BorderStyle.FixedSingle
        };
        var ok = MakeButton("OK", 76, accent: true);
        ok.Location = new Point(190, 72);
        ok.DialogResult = DialogResult.OK;
        var cancel = MakeButton("Cancel", 76);
        cancel.Location = new Point(274, 72);
        cancel.DialogResult = DialogResult.Cancel;

        dlg.Controls.AddRange([lbl, tb, ok, cancel]);
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;
        return dlg.ShowDialog(this) == DialogResult.OK ? tb.Text : null;
    }

    private static string EntryType(BiRDShareEntry e)
    {
        if (e.IsDirectory) return "Folder";
        string ext = Path.GetExtension(e.Name).TrimStart('.').ToUpperInvariant();
        return string.IsNullOrEmpty(ext) ? "File" : $"{ext} File";
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }
}
