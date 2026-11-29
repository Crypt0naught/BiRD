using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

public sealed partial class ResourcesForm
{
    // --- Dark/Light Themed Dialog Helpers (DPI-scaled via S()) ---

    private Form CreateThemedDialog(string title, int width, int height)
    {
        var dlg = new Form
        {
            Text = title,
            Icon = AppBrand.WindowIcon,
            AutoScaleMode = AutoScaleMode.None,
            ClientSize = new Size(S(width), S(height)),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterParent,
            BackColor = palette.Canvas,
            ForeColor = palette.TextPrimary,
            Font = new Font("Segoe UI", 9.3f)
        };
        if (palette.IsDark) ApplyDarkTitleBar(dlg);
        return dlg;
    }

    private TextBox CreateThemedTextBox(int left, int top, int width, string? text = null, string? placeholder = null) => new()
    {
        Left = S(left),
        Top = S(top),
        Width = S(width),
        Text = text ?? "",
        PlaceholderText = placeholder ?? "",
        BackColor = palette.Input,
        ForeColor = palette.TextPrimary,
        BorderStyle = BorderStyle.FixedSingle
    };

    private NumericUpDown CreateThemedPortBox(int left, int top, int width, int value) => new()
    {
        Left = S(left),
        Top = S(top),
        Width = S(width),
        Minimum = 1,
        Maximum = 65535,
        Value = Math.Clamp(value, 1, 65535),
        BackColor = palette.Input,
        ForeColor = palette.TextPrimary,
        BorderStyle = BorderStyle.FixedSingle
    };

    private Button CreateThemedButton(string text, int left, int top, int width, bool primary = false, DialogResult result = DialogResult.None)
    {
        var btn = new Button
        {
            Text = text,
            Left = S(left),
            Top = S(top),
            Width = S(width),
            Height = Math.Max(S(30), Font.Height + S(12)),
            DialogResult = result,
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? palette.AccentBlue : palette.SecondaryButton,
            ForeColor = primary ? palette.OnAccent : palette.TextPrimary,
            Cursor = Cursors.Hand
        };
        btn.FlatAppearance.BorderColor = primary ? palette.AccentBlue : palette.Border;
        btn.FlatAppearance.BorderSize = 1;
        return btn;
    }

    private Label CreateThemedLabel(string text, int left, int top, int width = 0, bool muted = false) => new()
    {
        Text = text,
        Left = S(left),
        Top = S(top),
        Width = width > 0 ? S(width) : S(360),
        Height = Math.Max(S(20), Font.Height + S(2)),
        AutoSize = width == 0,
        ForeColor = muted ? palette.TextSecondary : palette.TextPrimary,
        BackColor = Color.Transparent
    };

    // --- Add / Edit Local Web Page (with Custom Target Port & Custom WireGuard Port!) ---

    private async Task ShowLocalWebDialogAsync(LocalWorkstationResource? editing)
    {
        var parsed = editing is not null
            ? HostResourceProtocol.ParseLocalWebParts(editing.Target)
            : (Scheme: "http", Host: "", Port: 80, Path: "/");
        bool isEdit = editing is not null;

        using var dlg = CreateThemedDialog(isEdit ? "Edit Local Web Page" : "Add Local Web Page", 486, 336);

        var schemeCombo = new ComboBox
        {
            Left = S(16),
            Top = S(34),
            Width = S(86),
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = palette.Input,
            ForeColor = palette.TextPrimary,
            FlatStyle = FlatStyle.Flat
        };
        schemeCombo.Items.AddRange(["http://", "https://"]);
        schemeCombo.SelectedIndex = string.Equals(parsed.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        var hostBox = CreateThemedTextBox(108, 34, 248, parsed.Host, "localhost or 192.168.1.1 (or paste URL)");
        var portBox = CreateThemedPortBox(362, 34, 106, parsed.Port);

        var pathBox = CreateThemedTextBox(16, 86, 356, parsed.Path, "/ or /admin");
        var testBtn = CreateThemedButton("Test", 380, 84, 88, primary: false);

        var testStatus = CreateThemedLabel("", 16, 118, 452, muted: true);
        testStatus.Height = S(20);

        var nameBox = CreateThemedTextBox(16, 162, 452, editing?.Name ?? "", "e.g., Router UI, Proxmox, or Local Dashboard");

        bool hasCustomWgPort = editing is not null && editing.Port is > 0 and (< 52100 or > 52999);
        var customWgCheck = new CheckBox
        {
            Left = S(16),
            Top = S(204),
            Width = S(260),
            Height = Math.Max(S(24), Font.Height + S(6)),
            Checked = hasCustomWgPort,
            Text = "Use custom WireGuard port:",
            ForeColor = palette.TextPrimary,
            BackColor = Color.Transparent
        };
        int defaultWgPort = editing is not null && editing.Port > 0
            ? editing.Port
            : WorkstationResourceCatalog.PickAvailablePort(localResources);
        var wgPortBox = CreateThemedPortBox(280, 202, 100, defaultWgPort);
        wgPortBox.Enabled = customWgCheck.Checked;
        customWgCheck.CheckedChanged += (_, _) =>
        {
            wgPortBox.Enabled = customWgCheck.Checked;
            if (customWgCheck.Checked && !isEdit)
                wgPortBox.Value = portBox.Value;
        };

        var wgHint = CreateThemedLabel("Auto assigns an available port (52100–52999) on this host's VPN IP.", 16, 232, 452, muted: true);
        wgHint.Font = new Font("Segoe UI", 8.2f);

        if (IsCrsMode)
        {
            customWgCheck.Visible = false;
            customWgCheck.Checked = false;
            wgPortBox.Visible = false;
            wgHint.Visible = false;
        }

        bool suppressSync = false;
        schemeCombo.SelectedIndexChanged += (_, _) =>
        {
            if (suppressSync) return;
            int currentPort = (int)portBox.Value;
            if (schemeCombo.SelectedIndex == 1 && currentPort == 80) portBox.Value = 443;
            else if (schemeCombo.SelectedIndex == 0 && currentPort == 443) portBox.Value = 80;
        };

        hostBox.TextChanged += (_, _) =>
        {
            if (suppressSync) return;
            string raw = hostBox.Text.Trim();
            if (raw.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(raw, UriKind.Absolute, out var pasted) &&
                pasted.Scheme is "http" or "https" && !string.IsNullOrWhiteSpace(pasted.Host))
            {
                suppressSync = true;
                try
                {
                    schemeCombo.SelectedIndex = pasted.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                    hostBox.Text = pasted.Host;
                    hostBox.SelectionStart = hostBox.Text.Length;
                    portBox.Value = Math.Clamp(pasted.Port, 1, 65535);
                    if (!string.IsNullOrEmpty(pasted.PathAndQuery)) pathBox.Text = pasted.PathAndQuery;
                }
                finally { suppressSync = false; }
            }
        };

        bool TryBuildCurrent(out Uri? uri, out string? error)
        {
            string scheme = schemeCombo.SelectedIndex == 1 ? "https" : "http";
            return HostResourceProtocol.TryBuildLocalWebTarget(scheme, hostBox.Text, (int)portBox.Value, pathBox.Text, out uri, out error);
        }

        testBtn.Click += async (_, _) =>
        {
            if (!TryBuildCurrent(out var uri, out var err) || uri is null)
            {
                testStatus.ForeColor = palette.DangerRed;
                testStatus.Text = err ?? "Enter a valid local web host and port.";
                return;
            }
            testStatus.ForeColor = palette.TextSecondary;
            testStatus.Text = $"Checking {uri.AbsoluteUri}…";
            try
            {
                using var http = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true })
                {
                    Timeout = TimeSpan.FromSeconds(4)
                };
                using var resp = await http.GetAsync(uri);
                testStatus.ForeColor = palette.ConnectedGreen;
                testStatus.Text = $"Reachable (HTTP {(int)resp.StatusCode}) · {uri.AbsoluteUri}";
                if (string.IsNullOrWhiteSpace(nameBox.Text))
                    nameBox.Text = uri.Host + (uri.IsDefaultPort ? "" : ":" + uri.Port);
            }
            catch (Exception ex)
            {
                testStatus.ForeColor = palette.DangerRed;
                testStatus.Text = "Unreachable: " + ex.Message;
            }
        };

        var ok = CreateThemedButton(isEdit ? "Save" : "Add", 294, 286, 84, primary: true, DialogResult.OK);
        var cancel = CreateThemedButton("Cancel", 384, 286, 84, primary: false, DialogResult.Cancel);

        dlg.Controls.AddRange([
            CreateThemedLabel("Protocol", 16, 14, 86, muted: true),
            CreateThemedLabel("Host / IP (or paste full URL)", 108, 14, 248, muted: true),
            CreateThemedLabel("Port", 362, 14, 106, muted: true),
            schemeCombo, hostBox, portBox,
            CreateThemedLabel("Path (optional)", 16, 66, 356, muted: true),
            pathBox, testBtn, testStatus,
            CreateThemedLabel("Display name", 16, 142, 452, muted: true),
            nameBox,
            customWgCheck, wgPortBox, wgHint,
            ok, cancel
        ]);
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;

        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        if (!TryBuildCurrent(out var targetUri, out var buildErr) || targetUri is null)
        {
            MessageBox.Show(this, buildErr ?? "Enter a valid local web host and port.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        string name = string.IsNullOrWhiteSpace(nameBox.Text) ? targetUri.Authority : nameBox.Text.Trim();
        if (!HostResourceProtocol.ValidName(name))
        {
            MessageBox.Show(this, "Enter a display name between 1 and 80 characters.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        ushort wgPort;
        if (customWgCheck.Checked)
        {
            wgPort = (ushort)wgPortBox.Value;
            if (WorkstationResourceCatalog.IsPortConflict(localResources, wgPort, editing?.Id))
            {
                MessageBox.Show(this, $"WireGuard port {wgPort} is already used by another resource on this workstation.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }
        else
        {
            wgPort = editing is not null && editing.Port >= 52100 && editing.Port <= 52999
                ? editing.Port
                : WorkstationResourceCatalog.PickAvailablePort(localResources);
        }

        if (editing is not null)
        {
            int idx = localResources.FindIndex(x => x.Id == editing.Id);
            if (idx >= 0)
            {
                localResources[idx] = editing with
                {
                    Name = name,
                    Target = targetUri.AbsoluteUri,
                    Port = wgPort
                };
            }
            if (IsCrsMode)
            {
                await PublishCrsLocalResourcesAsync();
                UpdateTabLabels();
                RebuildFeed();
                await RefreshCrsAllAsync();
                return;
            }
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var syncReply = await WorkstationResourceRuntime.Shared.SaveAndSyncAsync(localResources, cts.Token);
            if (syncReply.Ok) hostStatus = syncReply;
            UpdateTabLabels();
            RebuildFeed();
            if (activeNestLogin is not null) await RefreshSharedToMeAsync(rebuild: true);
            return;
        }

        var added = new LocalWorkstationResource(
            Guid.NewGuid(),
            HostResourceProtocol.KindWeb,
            name,
            targetUri.AbsoluteUri,
            HostResourceProtocol.AccessWeb,
            HostResourceProtocol.ProtocolHttp,
            wgPort,
            [],
            Native: false);
        localResources.Add(added);
        WorkstationResourceCatalog.Save(localResources, CatalogPath);
        UpdateTabLabels();
        RebuildFeed();
        await OpenShareDialogAsync(added);
    }

    private async Task AddFileShareAsync()
    {
        using var folder = new FolderBrowserDialog { Description = "Choose a folder on this workstation to make available for sharing" };
        if (folder.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(folder.SelectedPath)) return;

        string defaultName = Path.GetFileName(folder.SelectedPath.TrimEnd('\\', '/'));
        if (string.IsNullOrWhiteSpace(defaultName)) defaultName = "Folder Share";

        using var dlg = CreateThemedDialog("Add File Share", 430, 188);
        var nameBox = CreateThemedTextBox(16, 34, 396, defaultName);
        var roRadio = new RadioButton { Left = S(16), Top = S(74), AutoSize = true, Text = "Read-Only (browse & download)", Checked = true, ForeColor = palette.TextPrimary, BackColor = Color.Transparent };
        var rwRadio = new RadioButton { Left = S(16), Top = S(100), AutoSize = true, Text = "Read / Write (browse, download, upload, delete)", ForeColor = palette.TextPrimary, BackColor = Color.Transparent };
        var ok = CreateThemedButton("Add", 242, 142, 82, primary: true, DialogResult.OK);
        var cancel = CreateThemedButton("Cancel", 330, 142, 82, primary: false, DialogResult.Cancel);
        dlg.Controls.AddRange([CreateThemedLabel("Share display name:", 16, 14, 396, muted: true), nameBox, roRadio, rwRadio, ok, cancel]);
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        string name = nameBox.Text.Trim();
        if (!HostResourceProtocol.ValidName(name))
        {
            MessageBox.Show(this, "Enter a name between 1 and 80 characters.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        bool useNativeSmb = !IsCrsMode;
        ushort port = useNativeSmb ? (ushort)0 : WorkstationResourceCatalog.PickAvailablePort(localResources);
        var added = new LocalWorkstationResource(
            Guid.NewGuid(),
            HostResourceProtocol.KindFileShare,
            name,
            Path.GetFullPath(folder.SelectedPath),
            rwRadio.Checked ? HostResourceProtocol.AccessReadWrite : HostResourceProtocol.AccessReadOnly,
            useNativeSmb ? HostResourceProtocol.ProtocolSmb : HostResourceProtocol.ProtocolWebDav,
            port,
            [],
            Native: false,
            ShareName: null);
        localResources.Add(added);
        WorkstationResourceCatalog.Save(localResources, CatalogPath);
        UpdateTabLabels();
        RebuildFeed();
        await OpenShareDialogAsync(added);
    }

    private async Task AddPrinterAsync()
    {
        var printers = WorkstationResourceCatalog.DiscoverInstalledPrinters();
        if (printers.Length == 0)
        {
            MessageBox.Show(this, "No installed Windows printers were found on this workstation.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var dlg = CreateThemedDialog("Add Printer", 430, 186);
        var combo = new ComboBox
        {
            Left = S(16),
            Top = S(34),
            Width = S(396),
            DropDownStyle = ComboBoxStyle.DropDownList,
            BackColor = palette.Input,
            ForeColor = palette.TextPrimary,
            FlatStyle = FlatStyle.Flat
        };
        combo.Items.AddRange(printers);
        combo.SelectedIndex = 0;
        var nameBox = CreateThemedTextBox(16, 90, 396, printers[0]);
        combo.SelectedIndexChanged += (_, _) => nameBox.Text = combo.SelectedItem?.ToString() ?? "";
        var ok = CreateThemedButton("Add", 242, 140, 82, primary: true, DialogResult.OK);
        var cancel = CreateThemedButton("Cancel", 330, 140, 82, primary: false, DialogResult.Cancel);
        dlg.Controls.AddRange([
            CreateThemedLabel("Installed Windows printer:", 16, 14, 396, muted: true), combo,
            CreateThemedLabel("Display name:", 16, 70, 396, muted: true), nameBox, ok, cancel
        ]);
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        string printer = combo.SelectedItem?.ToString() ?? "";
        string name = nameBox.Text.Trim();
        if (!HostResourceProtocol.ValidName(name)) return;
        ushort port = WorkstationResourceCatalog.PickAvailablePort(localResources);
        var added = new LocalWorkstationResource(
            Guid.NewGuid(),
            HostResourceProtocol.KindPrinter,
            name,
            printer,
            HostResourceProtocol.AccessPrint,
            HostResourceProtocol.ProtocolIpp,
            port,
            [],
            Native: false);
        localResources.Add(added);
        WorkstationResourceCatalog.Save(localResources, CatalogPath);
        UpdateTabLabels();
        RebuildFeed();
        await OpenShareDialogAsync(added);
    }

    private async Task OpenShareDialogAsync(LocalWorkstationResource resource)
    {
        var candidates = new List<string>();
        var displayLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (IsCrsMode)
        {
            if (crsSession?.Email is { Length: > 0 } myEmail)
            {
                candidates.Add(myEmail);
                displayLabels[myEmail] = $"{myEmail} (my account)";
            }
            foreach (var u in crsOrgUsers)
            {
                if (string.IsNullOrWhiteSpace(u.Email)) continue;
                if (!candidates.Any(c => c.Equals(u.Email, StringComparison.OrdinalIgnoreCase)))
                    candidates.Add(u.Email);
                if (!displayLabels.ContainsKey(u.Email))
                    displayLabels[u.Email] = string.IsNullOrWhiteSpace(u.Name) ? u.Email : $"{u.Name} ({u.Email})";
            }
        }
        else
        {
            if (activeNestLogin?.Username is { Length: > 0 } me)
            {
                candidates.Add(me);
                displayLabels[me] = $"{me} (my account)";
            }
            foreach (var u in hostStatus?.ShareableUsers ?? [])
                if (!candidates.Any(c => c.Equals(u, StringComparison.OrdinalIgnoreCase))) candidates.Add(u);
        }

        foreach (var u in resource.SharedWith)
            if (!candidates.Any(c => c.Equals(u, StringComparison.OrdinalIgnoreCase))) candidates.Add(u);

        using var dlg = CreateThemedDialog($"Share \"{resource.Name}\"", 440, 348);

        string infoText = IsCrsMode
            ? $"Choose which CRS users (Google OAuth) can access this {resource.Kind}:"
            : $"Choose which Nest accounts can access this {resource.Kind} over WireGuard:";
        var info = CreateThemedLabel(infoText, 16, 14, 408, muted: true);
        info.Height = S(36);

        var checklist = new CheckedListBox
        {
            Left = S(16),
            Top = S(54),
            Width = S(408),
            Height = S(176),
            CheckOnClick = true,
            BackColor = palette.Input,
            ForeColor = palette.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle
        };
        foreach (var user in candidates)
        {
            string label = displayLabels.TryGetValue(user, out var pretty) ? pretty : user;
            bool isShared = resource.SharedWith.Any(s => s.Equals(user, StringComparison.OrdinalIgnoreCase));
            checklist.Items.Add(label, isShared);
        }

        var customUserBox = CreateThemedTextBox(16, 244, 316, "", IsCrsMode ? "Or type another Google email…" : "Or type another Nest username…");
        var addUserBtn = CreateThemedButton("Add", 340, 242, 84, primary: false);
        addUserBtn.Click += (_, _) =>
        {
            string u = customUserBox.Text.Trim();
            if (u.Length == 0) return;
            if (IsCrsMode && (u == "*" || !u.Contains('@')))
            {
                MessageBox.Show(this, "Enter a valid CRS Google email address.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!candidates.Any(c => c.Equals(u, StringComparison.OrdinalIgnoreCase)))
            {
                candidates.Add(u);
                checklist.Items.Add(u, true);
            }
            customUserBox.Clear();
        };

        var saveBtn = CreateThemedButton("Save Sharing", 224, 298, 112, primary: true, DialogResult.OK);
        var cancelBtn = CreateThemedButton("Cancel", 342, 298, 82, primary: false, DialogResult.Cancel);
        dlg.Controls.AddRange([info, checklist, customUserBox, addUserBtn, saveBtn, cancelBtn]);
        dlg.AcceptButton = saveBtn;
        dlg.CancelButton = cancelBtn;

        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        var selectedUsers = new List<string>();
        for (int i = 0; i < checklist.Items.Count; i++)
        {
            if (checklist.GetItemChecked(i)) selectedUsers.Add(candidates[i]);
        }

        int idx = localResources.FindIndex(r => r.Id == resource.Id);
        if (IsCrsMode)
        {
            if (idx >= 0) localResources[idx] = resource with { SharedWith = selectedUsers.ToArray() };
            await PublishCrsLocalResourcesAsync();
            UpdateTabLabels();
            heroPanel.Invalidate();
            RebuildFeed();
            await RefreshCrsAllAsync();
            return;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        bool isSmbFileShare = resource.Kind == HostResourceProtocol.KindFileShare &&
                              resource.Protocol == HostResourceProtocol.ProtocolSmb;
        if (isSmbFileShare)
        {
            string? bridgeUserToken = activeNestLogin?.Token ?? WorkstationResourceRuntime.Shared.ActiveUserToken;
            HostResourceBridgeResponse smbReply;
            try
            {
                smbReply = selectedUsers.Count > 0
                    ? await HostResourceBridge.CallAsync(new HostResourceBridgeRequest(
                        "smb-upsert",
                        UserToken: bridgeUserToken,
                        ResourceId: resource.Id,
                        DisplayName: resource.Name,
                        LocalPath: resource.Native ? null : resource.Target,
                        AccessMode: resource.AccessMode,
                        SharedWith: selectedUsers.ToArray(),
                        SourceShareName: resource.Native ? resource.Target : null), cts.Token)
                    : await HostResourceBridge.CallAsync(new HostResourceBridgeRequest(
                        "smb-remove",
                        UserToken: bridgeUserToken,
                        ResourceId: resource.Id), cts.Token);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not configure native SMB share via BiRD Host service:\n\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!smbReply.Ok)
            {
                MessageBox.Show(this, smbReply.Error ?? "Could not configure native Windows SMB share.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (idx >= 0)
            {
                localResources[idx] = resource with
                {
                    SharedWith = selectedUsers.ToArray(),
                    ShareName = selectedUsers.Count > 0
                        ? (smbReply.EffectiveShareName ?? resource.ShareName)
                        : (resource.Native ? resource.Target : null),
                    ManagedSmb = selectedUsers.Count > 0
                };
            }
        }
        else if (idx >= 0)
        {
            localResources[idx] = resource with { SharedWith = selectedUsers.ToArray() };
        }

        var syncReply = await WorkstationResourceRuntime.Shared.SaveAndSyncAsync(localResources, cts.Token);
        if (!syncReply.Ok)
            MessageBox.Show(this, syncReply.Error ?? "Could not sync sharing to Nest.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        else
            hostStatus = syncReply;

        UpdateTabLabels();
        heroPanel.Invalidate();
        RebuildFeed();
        if (activeNestLogin is not null) await RefreshSharedToMeAsync(rebuild: true);
    }

    private async Task ToggleManagedSmbAccessModeAsync(LocalWorkstationResource resource)
    {
        string nextMode = resource.AccessMode == HostResourceProtocol.AccessReadWrite
            ? HostResourceProtocol.AccessReadOnly
            : HostResourceProtocol.AccessReadWrite;
        int idx = localResources.FindIndex(r => r.Id == resource.Id);
        if (idx < 0) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        if (resource.SharedWith.Length > 0)
        {
            string? bridgeUserToken = activeNestLogin?.Token ?? WorkstationResourceRuntime.Shared.ActiveUserToken;
            try
            {
                var smbReply = await HostResourceBridge.CallAsync(new HostResourceBridgeRequest(
                    "smb-upsert",
                    UserToken: bridgeUserToken,
                    ResourceId: resource.Id,
                    DisplayName: resource.Name,
                    LocalPath: resource.Native ? null : resource.Target,
                    AccessMode: nextMode,
                    SharedWith: resource.SharedWith,
                    SourceShareName: resource.Native ? resource.Target : null), cts.Token);
                if (!smbReply.Ok)
                {
                    MessageBox.Show(this, smbReply.Error ?? "Could not update SMB share permissions.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                localResources[idx] = resource with
                {
                    AccessMode = nextMode,
                    ShareName = smbReply.EffectiveShareName ?? resource.ShareName,
                    ManagedSmb = true
                };
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not update SMB share permissions: " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }
        else
        {
            localResources[idx] = resource with { AccessMode = nextMode };
        }

        var syncReply = await WorkstationResourceRuntime.Shared.SaveAndSyncAsync(localResources, cts.Token);
        if (syncReply.Ok) hostStatus = syncReply;
        footerNotice = $"Updated \"{resource.Name}\" to {nextMode}";
        footerBar.Invalidate();
        RebuildFeed();
        if (activeNestLogin is not null) await RefreshSharedToMeAsync(rebuild: true);
    }

    private async Task RemoveResourceAsync(LocalWorkstationResource selected, bool hideNative = false)
    {
        if (!IsCrsMode &&
            selected.Kind == HostResourceProtocol.KindFileShare &&
            selected.Protocol == HostResourceProtocol.ProtocolSmb &&
            (selected.ManagedSmb || !selected.Native))
        {
            try
            {
                string? bridgeUserToken = activeNestLogin?.Token ?? WorkstationResourceRuntime.Shared.ActiveUserToken;
                using var smbCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var smbReply = await HostResourceBridge.CallAsync(
                    new HostResourceBridgeRequest("smb-remove", UserToken: bridgeUserToken, ResourceId: selected.Id), smbCts.Token);
                if (!smbReply.Ok)
                {
                    MessageBox.Show(this, smbReply.Error ?? "Could not remove BiRD-managed SMB share.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not remove BiRD-managed SMB share: " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }

        if (selected.Native && !hideNative)
        {
            int idx = localResources.FindIndex(r => r.Id == selected.Id);
            if (idx >= 0) localResources[idx] = selected with { SharedWith = [], ShareName = selected.Target, ManagedSmb = false };
        }
        else
        {
            if (selected.Native && hideNative)
                hiddenNativeIds.Add(selected.Id);
            localResources.RemoveAll(r => r.Id == selected.Id);
            WorkstationResourceCatalog.Save(localResources, CatalogPath, hiddenNativeIds);
        }
        if (IsCrsMode)
        {
            await PublishCrsLocalResourcesAsync();
            UpdateTabLabels();
            RebuildFeed();
            await RefreshCrsAllAsync();
            return;
        }
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var syncReply = await WorkstationResourceRuntime.Shared.SaveAndSyncAsync(localResources, cts.Token);
        if (syncReply.Ok) hostStatus = syncReply;
        UpdateTabLabels();
        RebuildFeed();
        if (activeNestLogin is not null) await RefreshSharedToMeAsync(rebuild: true);
    }

    private async Task PromptNestSignInAsync()
    {
        using var dlg = CreateThemedDialog("Sign in to Nest", 430, 236);
        var relayBox = CreateThemedTextBox(16, 34, 396, activeNestRelay ?? hostStatus?.NestRelay ?? NestProtocol.DefaultRelay);
        var userBox = CreateThemedTextBox(16, 88, 396);
        var passBox = CreateThemedTextBox(16, 142, 396);
        passBox.UseSystemPasswordChar = true;
        var ok = CreateThemedButton("Sign in", 242, 188, 82, primary: true, DialogResult.OK);
        var cancel = CreateThemedButton("Cancel", 330, 188, 82, primary: false, DialogResult.Cancel);
        dlg.Controls.AddRange([
            CreateThemedLabel("Nest relay URL:", 16, 14, 396, muted: true), relayBox,
            CreateThemedLabel("Nest username:", 16, 68, 396, muted: true), userBox,
            CreateThemedLabel("Password:", 16, 122, 396, muted: true), passBox, ok, cancel
        ]);
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            string relay = relayBox.Text.Trim();
            var reply = await NestCli.Send(relay, new NestCommand("login", userBox.Text.Trim(), passBox.Text), null, cts.Token);
            if (reply.Login is not { } login) throw new InvalidOperationException(reply.Error ?? "Sign-in was not accepted.");
            activeNestRelay = relay;
            activeNestLogin = login;
            PrivateNestFile.Write(WorkstationResourceRuntime.LocalSessionPath, new WorkstationResourceRuntime.SavedResourceSession(relay, login), 32 * 1024);
            await WorkstationResourceRuntime.Shared.BindUserSessionAsync(login, cts.Token);
            await RefreshSharedToMeAsync(rebuild: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Nest sign-in failed: " + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private async Task RefreshSharedToMeAsync(bool rebuild)
    {
        if (activeNestLogin is not { } login || string.IsNullOrWhiteSpace(activeNestRelay)) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var reply = await NestCli.Send(activeNestRelay, new NestCommand("resources-shared-to-me"), login.Token, cts.Token);
            sharedToMe = reply.Resource?.Resources ?? [];
            RefreshMountedSmbDrives();
            UpdateTabLabels();
            if (rebuild) RebuildFeed();
        }
        catch (NestRequestFailed ex) when (ex.Status == HttpStatusCode.Unauthorized)
        {
            activeNestLogin = null;
            sharedToMe = [];
            WorkstationResourceRuntime.Shared.SetActiveUserSession(null);
            try { if (File.Exists(WorkstationResourceRuntime.LocalSessionPath)) File.Delete(WorkstationResourceRuntime.LocalSessionPath); } catch { }
            footerNotice = "Nest session expired — click Sign in to reconnect.";
            UpdateTabLabels();
            footerBar.Invalidate();
            if (rebuild) RebuildFeed();
        }
        catch (Exception ex)
        {
            footerNotice = "Remote refresh error: " + ex.Message;
            footerBar.Invalidate();
        }
    }

    private static bool IsLocalPrinterInstalled(NestResourceDescriptor r, out string localName)
    {
        localName = IppPrintServer.FormatLocalInstalledPrinterName(r.HostName, r.Name);
        try
        {
            foreach (string installed in System.Drawing.Printing.PrinterSettings.InstalledPrinters)
            {
                if (string.Equals(installed, localName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }
        return false;
    }

    private async Task InstallOrOpenPrinterAsync(NestResourceDescriptor selected)
    {
        if (string.IsNullOrWhiteSpace(selected.WireGuardIpv4) || selected.Port == 0)
        {
            MessageBox.Show(this, "This host does not currently have an active WireGuard IP address.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (IsLocalPrinterInstalled(selected, out string localName))
        {
            OpenWindowsPrinterQueue(localName);
            return;
        }

        footerNotice = $"Installing \"{localName}\"…";
        footerBar.Invalidate();
        UseWaitCursor = true;
        try
        {
            if (activeNestLogin is { } login)
            {
                try
                {
                    using var bindCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2000));
                    await WorkstationResourceRuntime.Shared.BindUserSessionAsync(login, bindCts.Token);
                }
                catch { }
            }

            string? bridgeUserToken = activeNestLogin?.Token ?? WorkstationResourceRuntime.Shared.ActiveUserToken;
            using var installCts = new CancellationTokenSource(TimeSpan.FromSeconds(28));
            var resp = await HostResourceBridge.CallAsync(
                new HostResourceBridgeRequest(
                    "install-printer",
                    UserToken: bridgeUserToken,
                    PrinterName: localName,
                    TargetIpv4: selected.WireGuardIpv4,
                    TargetPort: selected.Port),
                installCts.Token);

            if (!resp.Ok)
            {
                footerNotice = "Printer install failed";
                footerBar.Invalidate();
                MessageBox.Show(this, $"Could not install \"{localName}\":\n\n{resp.Error ?? "Unknown error"}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string finalName = resp.InstalledPrinterName ?? localName;
            footerNotice = $"Installed \"{finalName}\" — ready to print from any app";
            footerBar.Invalidate();
            RebuildFeed();
            OpenWindowsPrinterQueue(finalName);
        }
        catch (Exception ex)
        {
            footerNotice = "Printer install failed";
            footerBar.Invalidate();
            MessageBox.Show(this, $"Could not install \"{localName}\": {ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            UseWaitCursor = false;
        }
    }

    private async Task UninstallLocalPrinterAsync(string localName)
    {
        footerNotice = $"Removing \"{localName}\"…";
        footerBar.Invalidate();
        try
        {
            string? bridgeUserToken = activeNestLogin?.Token ?? WorkstationResourceRuntime.Shared.ActiveUserToken;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var resp = await HostResourceBridge.CallAsync(
                new HostResourceBridgeRequest("uninstall-printer", UserToken: bridgeUserToken, PrinterName: localName),
                cts.Token);
            if (!resp.Ok)
                MessageBox.Show(this, resp.Error ?? "Could not remove printer.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else
                footerNotice = $"Removed \"{localName}\"";
            footerBar.Invalidate();
            RebuildFeed();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not remove \"{localName}\": {ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static void OpenWindowsPrinterQueue(string printerName)
    {
        try
        {
            var psi = new ProcessStartInfo("rundll32.exe") { UseShellExecute = false };
            psi.ArgumentList.Add("printui.dll,PrintUIEntry");
            psi.ArgumentList.Add("/o");
            psi.ArgumentList.Add("/n");
            psi.ArgumentList.Add(printerName);
            Process.Start(psi);
        }
        catch { }
    }

    private static void PrintWindowsTestPage(string printerName)
    {
        try
        {
            var psi = new ProcessStartInfo("rundll32.exe") { UseShellExecute = false };
            psi.ArgumentList.Add("printui.dll,PrintUIEntry");
            psi.ArgumentList.Add("/k");
            psi.ArgumentList.Add("/n");
            psi.ArgumentList.Add(printerName);
            Process.Start(psi);
        }
        catch { }
    }

    private async Task EnsureUserSessionBoundAsync()
    {
        if (activeNestLogin is { } login)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                await WorkstationResourceRuntime.Shared.BindUserSessionAsync(login, cts.Token);
            }
            catch { }
        }
    }

    private async Task<NestResourceDescriptor?> EnsureCrsTunnelDescriptorAsync(NestResourceDescriptor selected)
    {
        if (crsApi is null || crsSession is null) return null;
        if (!crsRemoteResourceIds.TryGetValue(selected.Id, out string? rawId) || string.IsNullOrWhiteSpace(rawId))
            rawId = selected.Id.ToString("D");

        if (crsTunnels.TryGetValue(rawId, out var existing))
            return selected with { AccessUrl = existing.LocalBaseUrl };

        footerNotice = $"Connecting to {selected.Name}…";
        footerBar.Invalidate();
        UseWaitCursor = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var conn = await crsApi.ConnectAsync(rawId, cts.Token);
            if (string.IsNullOrWhiteSpace(conn.RelayUrl) || string.IsNullOrWhiteSpace(conn.HostId) ||
                string.IsNullOrWhiteSpace(conn.TicketKey) || string.IsNullOrWhiteSpace(conn.Fingerprint) ||
                string.IsNullOrWhiteSpace(conn.Capability))
            {
                throw new InvalidDataException("CRS returned incomplete resource tunnel capability.");
            }
            string capturedRawId = rawId;
            var tunnel = new CrsResourceTunnelClient(
                conn.RelayUrl,
                conn.HostId,
                conn.TicketKey,
                conn.Fingerprint,
                conn.Capability,
                conn.TicketId,
                refreshConnector: ct => crsApi.ConnectAsync(capturedRawId, ct));
            crsTunnels[rawId] = tunnel;
            footerNotice = null;
            footerBar.Invalidate();
            return selected with { AccessUrl = tunnel.LocalBaseUrl };
        }
        catch (Exception ex)
        {
            footerNotice = "Connect failed: " + ex.Message;
            footerBar.Invalidate();
            MessageBox.Show(this, $"Could not connect to \"{selected.Name}\": {ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return null;
        }
        finally
        {
            UseWaitCursor = false;
        }
    }

    private void ReleaseCrsTunnel(Guid resourceId)
    {
        if (!crsRemoteResourceIds.TryGetValue(resourceId, out string? rawId))
            rawId = resourceId.ToString("D");
        if (crsTunnels.Remove(rawId, out var tunnel))
        {
            string? ticketId = tunnel.TicketId;
            try { tunnel.Dispose(); } catch { }
            if (crsApi is not null && !string.IsNullOrWhiteSpace(ticketId))
                _ = crsApi.DisconnectAsync(ticketId);
        }
    }

    private void RefreshMountedSmbDrives()
    {
        mountedSmbDrives.Clear();
        if (IsCrsMode) return;
        foreach (var r in sharedToMe)
        {
            if (r.Kind != HostResourceProtocol.KindFileShare || r.Protocol != HostResourceProtocol.ProtocolSmb || string.IsNullOrWhiteSpace(r.AccessUrl))
                continue;
            try
            {
                char? letter = SmbShareClient.FindMountedDriveForUnc(r.AccessUrl);
                if (letter.HasValue) mountedSmbDrives[r.Id] = letter.Value;
            }
            catch { }
        }
    }

    private async Task OpenSmbShareAsync(NestResourceDescriptor selected, char? driveLetter)
    {
        if (string.IsNullOrWhiteSpace(selected.AccessUrl) || string.IsNullOrWhiteSpace(selected.WireGuardIpv4))
        {
            MessageBox.Show(this, "This host does not currently have an active WireGuard IP address.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (!driveLetter.HasValue && mountedSmbDrives.TryGetValue(selected.Id, out char existingDrive))
        {
            try { SmbShareClient.OpenInExplorer($"{existingDrive}:\\"); }
            catch (Exception ex) { MessageBox.Show(this, $"Could not open {existingDrive}:\\: {ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            return;
        }

        await EnsureUserSessionBoundAsync();

        // External (unbridged) SMB share: verify access first so Explorer never silently falls back to local Documents.
        if (!selected.ManagedSmb)
        {
            UseWaitCursor = true;
            try
            {
                if (driveLetter.HasValue)
                {
                    await Task.Run(() => SmbShareClient.Connect(selected.AccessUrl, selected.WireGuardIpv4, null, null, driveLetter));
                    RefreshMountedSmbDrives();
                    RebuildFeed();
                    SmbShareClient.OpenInExplorer($"{driveLetter.Value}:\\");
                }
                else
                {
                    bool reachable = await Task.Run(() => Directory.Exists(selected.AccessUrl));
                    if (!reachable)
                    {
                        MessageBox.Show(this,
                            $"Windows could not access \"{selected.AccessUrl}\" without credentials.\n\n" +
                            $"On {selected.HostName}, open BiRD Resources and re-save sharing on \"{selected.Name}\" so BiRD creates an automatic BiRD Share bridge for it.",
                            Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return;
                    }
                    SmbShareClient.OpenInExplorer(selected.AccessUrl);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not open '{selected.AccessUrl}': {ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                UseWaitCursor = false;
            }
            return;
        }

        if (activeNestLogin is not { } login || string.IsNullOrWhiteSpace(activeNestRelay))
        {
            MessageBox.Show(this, "Sign in to Nest to connect to BiRD-managed SMB shares.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        footerNotice = driveLetter.HasValue
            ? $"Mounting \"{selected.Name}\" as {driveLetter.Value}:\\…"
            : $"Connecting to \"{selected.Name}\" over native SMB…";
        footerBar.Invalidate();
        UseWaitCursor = true;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var brokerReply = await NestCli.Send(
                activeNestRelay,
                new NestCommand(
                    "resource-smb-connect",
                    Resource: new NestResourceCommand("smb-connect", ResourceId: selected.Id, TargetHostId: selected.HostId)),
                login.Token,
                cts.Token);

            var grant = brokerReply.Resource?.SmbConnect
                ?? throw new InvalidOperationException(brokerReply.Error ?? "Nest did not return SMB bridge credentials.");

            await Task.Run(() => SmbShareClient.Connect(
                grant.AccessUrl,
                grant.WireGuardIpv4,
                grant.WindowsUsername,
                grant.Password,
                driveLetter), cts.Token);

            RefreshMountedSmbDrives();
            footerNotice = driveLetter.HasValue
                ? $"Mounted \"{selected.Name}\" at {driveLetter.Value}:\\"
                : $"Connected to {grant.AccessUrl}";
            footerBar.Invalidate();
            RebuildFeed();

            SmbShareClient.OpenInExplorer(driveLetter.HasValue ? $"{driveLetter.Value}:\\" : grant.AccessUrl);
        }
        catch (Exception ex)
        {
            footerNotice = "SMB connect failed";
            footerBar.Invalidate();
            MessageBox.Show(this, $"Could not connect to \"{selected.Name}\":\n\n{ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            UseWaitCursor = false;
        }
    }

    private async Task MountSmbDrivePromptAsync(NestResourceDescriptor selected)
    {
        if (string.IsNullOrWhiteSpace(selected.AccessUrl) || string.IsNullOrWhiteSpace(selected.WireGuardIpv4))
        {
            MessageBox.Show(this, "This host does not currently have an active WireGuard IP address.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var available = SmbShareClient.GetAvailableDriveLetters();
        if (available.Count == 0)
        {
            MessageBox.Show(this, "No free drive letters (D: through Z:) are available.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        using var dlg = CreateThemedDialog("Mount SMB Share as Drive", 380, 168);
        var lbl = new Label
        {
            Left = S(16),
            Top = S(14),
            Width = S(346),
            Height = S(38),
            Text = $"Mount \"{selected.Name}\" natively over WireGuard SMB\n({selected.AccessUrl}):",
            BackColor = Color.Transparent,
            ForeColor = palette.TextPrimary
        };
        var combo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Left = S(16),
            Top = S(62),
            Width = S(110),
            BackColor = palette.Input,
            ForeColor = palette.TextPrimary
        };
        foreach (char c in available) combo.Items.Add($"{c}:\\");
        combo.SelectedIndex = 0;

        var okBtn = CreateThemedButton("Mount", 194, 116, 80, primary: true, result: DialogResult.OK);
        var cancelBtn = CreateThemedButton("Cancel", 282, 116, 80, primary: false, result: DialogResult.Cancel);
        dlg.Controls.AddRange([lbl, combo, okBtn, cancelBtn]);
        dlg.AcceptButton = okBtn;
        dlg.CancelButton = cancelBtn;

        if (dlg.ShowDialog(this) != DialogResult.OK || combo.SelectedItem is not string chosen || chosen.Length == 0)
            return;

        await OpenSmbShareAsync(selected, chosen[0]);
    }

    private void DisconnectSmbDrive(Guid resourceId, char driveLetter)
    {
        try
        {
            SmbShareClient.DisconnectDrive(driveLetter, force: true);
            mountedSmbDrives.Remove(resourceId);
            RefreshMountedSmbDrives();
            footerNotice = $"Disconnected drive {driveLetter}:";
            footerBar.Invalidate();
            RebuildFeed();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not disconnect drive {driveLetter}:: {ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private async Task OpenShareBrowserAsync(NestResourceDescriptor selected)
    {
        if (IsCrsMode)
        {
            var tunneled = await EnsureCrsTunnelDescriptorAsync(selected);
            if (tunneled is null) return;
            var crsForm = new ShareBrowserForm(tunneled, brandName: BrandName);
            if (palette.IsDark) ApplyDarkTitleBar(crsForm);
            crsForm.FormClosed += (_, _) => { if (!IsDisposed) RebuildFeed(); };
            crsForm.Show(this);
            return;
        }
        if (string.IsNullOrWhiteSpace(selected.AccessUrl))
        {
            MessageBox.Show(this, "This host does not currently have an active WireGuard IP address.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        await EnsureUserSessionBoundAsync();
        var form = new ShareBrowserForm(selected);
        if (palette.IsDark) ApplyDarkTitleBar(form);
        form.FormClosed += (_, _) => { if (!IsDisposed) RebuildFeed(); };
        form.Show(this);
    }

    private async Task MountDrivePromptAsync(NestResourceDescriptor selected)
    {
        if (!IsCrsMode && string.IsNullOrWhiteSpace(selected.AccessUrl))
        {
            MessageBox.Show(this, "This host does not currently have an active WireGuard IP address.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var available = CloudDriveMount.GetAvailableDriveLetters();
        if (available.Count == 0)
        {
            MessageBox.Show(this, "No free drive letters (D: through Z:) are available.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        using var dlg = CreateThemedDialog($"Mount {BrandName} Unlimited Drive", 370, 165);
        var lbl = new Label
        {
            Left = S(16),
            Top = S(14),
            Width = S(336),
            Height = S(38),
            Text = $"Mount \"{selected.Name}\" as a native Windows Explorer drive\n(unlimited file size — no 50 MB or 4 GB limit):",
            BackColor = Color.Transparent,
            ForeColor = palette.TextPrimary
        };
        var combo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Left = S(16),
            Top = S(60),
            Width = S(110),
            BackColor = palette.Input,
            ForeColor = palette.TextPrimary
        };
        foreach (char c in available) combo.Items.Add($"{c}:\\");
        combo.SelectedIndex = 0;

        var okBtn = CreateThemedButton("Mount", 184, 114, 80, primary: true, result: DialogResult.OK);
        var cancelBtn = CreateThemedButton("Cancel", 272, 114, 80, primary: false, result: DialogResult.Cancel);
        dlg.Controls.AddRange([lbl, combo, okBtn, cancelBtn]);
        dlg.AcceptButton = okBtn;
        dlg.CancelButton = cancelBtn;

        if (dlg.ShowDialog(this) != DialogResult.OK || combo.SelectedItem is not string chosen || chosen.Length == 0)
            return;

        NestResourceDescriptor target = selected;
        if (IsCrsMode)
        {
            var tunneled = await EnsureCrsTunnelDescriptorAsync(selected);
            if (tunneled is null) return;
            target = tunneled;
        }
        else
        {
            await EnsureUserSessionBoundAsync();
        }
        try
        {
            var mount = BiRDCloudDriveManager.MountOrGet(target, chosen[0]);
            RebuildFeed();
            try { Process.Start(new ProcessStartInfo(mount.DriveRoot) { UseShellExecute = true }); } catch { }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not mount drive {chosen}: {ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task OpenRemoteResourceAsync(NestResourceDescriptor selected, bool explorerWebDav)
    {
        if (IsCrsMode)
        {
            var tunneled = await EnsureCrsTunnelDescriptorAsync(selected);
            if (tunneled?.AccessUrl is not { Length: > 0 } localUrl) return;
            try { Process.Start(new ProcessStartInfo(localUrl) { UseShellExecute = true }); }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Could not open '{localUrl}': {ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            return;
        }
        string? target = explorerWebDav && selected.Protocol == HostResourceProtocol.ProtocolWebDav
            ? HostResourceProtocol.FormatExplorerWebDavPath(selected.WireGuardIpv4, selected.Port)
            : selected.AccessUrl;
        if (string.IsNullOrWhiteSpace(target))
        {
            MessageBox.Show(this, "This host does not currently have an active WireGuard IP address.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        // Ensure our workstation's WireGuard user binding is freshly registered on Nest before opening.
        if (activeNestLogin is { } login)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                await WorkstationResourceRuntime.Shared.BindUserSessionAsync(login, cts.Token);
            }
            catch { }
        }
        if (explorerWebDav && target.StartsWith(@"\\", StringComparison.Ordinal))
        {
            try
            {
                string? bridgeUserToken = activeNestLogin?.Token ?? WorkstationResourceRuntime.Shared.ActiveUserToken;
                using var webDavCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                _ = await HostResourceBridge.CallAsync(new HostResourceBridgeRequest("ensure-webdav", UserToken: bridgeUserToken), webDavCts.Token);
            }
            catch { }
        }
        try
        {
            if (target.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                psi.ArgumentList.Add(target);
                Process.Start(psi);
            }
            else
            {
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open '{target}': {ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static void EnableDoubleBuffer(Control control)
    {
        typeof(Control).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            ?.SetValue(control, true);
    }

    private static void ApplyDarkTitleBar(Form form)
    {
        form.HandleCreated += (_, _) =>
        {
            try
            {
                int value = 1;
                _ = DwmSetWindowAttribute(form.Handle, 20, ref value, sizeof(int));
            }
            catch { }
        };
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(nint hwnd, string? pszSubAppName, string? pszSubIdList);
}
