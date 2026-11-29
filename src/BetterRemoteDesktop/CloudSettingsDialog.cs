using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed class CloudSettingsDialog : Form
{
    private readonly List<CloudEndpoint> endpoints;
    private readonly List<CloudEndpoint> importedViewers = [];
    private readonly ListBox list = new() { Dock = DockStyle.Fill, DisplayMember = "Name" };
    private readonly ComboBox route = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    public CloudEndpoint[] Endpoints => endpoints.ToArray();
    public string Route => route.SelectedIndex switch { 1 => "local-first", 2 => "cloud", _ => "direct" };
    public CloudSettingsDialog(CloudEndpoint[] existing, string mode, bool host = false, bool managed = false)
    {
        endpoints = existing.ToList();
        Text = host ? "Host cloud endpoints" : "Connection routing";
        Icon = AppBrand.WindowIcon;
        ClientSize = new Size(650, 360);
        Font = new Font("Segoe UI", 10);
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 75, Padding = new Padding(8) };
        route.Items.AddRange(["Direct only", "Local first, then Cloud automatically", "Cloud only"]);
        route.SelectedIndex = mode == "cloud" ? 2 : mode == "local-first" ? 1 : 0;
        route.Visible = !host;
        top.Controls.Add(route);
        top.Controls.Add(new Label { Text = host ? "Changes apply after restarting the host. Import host enrollment files privately." : "Cloud endpoints are tried in list order. Direct TLS authentication failures never trigger fallback.", AutoSize = true, MaximumSize = new Size(620, 0) });
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 90, Padding = new Padding(8) };
        void AddButton(string text, Action action)
        {
            if (managed) return;
            var button = new Button { Text = text, AutoSize = true };
            button.Click += (_, _) => { try { action(); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Cloud settings"); } };
            buttons.Controls.Add(button);
        }
        void Reload() { list.DataSource = null; list.DataSource = endpoints.ToArray(); }
        AddButton("Import endpoints…", () =>
        {
            using var file = new OpenFileDialog { Filter = "Cloud enrollment (*.json)|*.json" };
            if (file.ShowDialog(this) != DialogResult.OK) return;
            var settings = JsonSerializer.Deserialize<CloudHostSettings>(File.ReadAllText(file.FileName), Wire.Json) ?? throw new IOException("Invalid enrollment file.");
            foreach (var endpoint in settings.Endpoints) endpoint.Validate();
            if (host)
            {
                string viewerPath = Path.Combine(Path.GetDirectoryName(file.FileName)!, "cloud-viewers.json");
                if (Path.GetFileName(file.FileName) != "cloud.json" || !File.Exists(viewerPath))
                    throw new IOException("Import cloud.json with its matching cloud-viewers.json in the same folder.");
                var viewers = JsonSerializer.Deserialize<CloudHostSettings>(File.ReadAllText(viewerPath), Wire.Json)!.Endpoints;
                foreach (var viewer in viewers)
                {
                    viewer.Validate();
                    if (!settings.Endpoints.Any(e => e.HostId == viewer.HostId && e.Url == viewer.Url && e.Key != viewer.Key))
                        throw new IOException("Host and viewer enrollment files do not match.");
                }
                importedViewers.AddRange(viewers);
            }
            foreach (var endpoint in settings.Endpoints)
            {
                endpoints.RemoveAll(e => e.Url == endpoint.Url && e.HostId == endpoint.HostId);
                endpoints.Add(endpoint);
            }
            Reload();
        });
        AddButton("Add…", () => Edit(-1));
        AddButton("Edit…", () => { if (list.SelectedIndex >= 0) Edit(list.SelectedIndex); });
        AddButton("Remove", () => { if (list.SelectedIndex >= 0) { endpoints.RemoveAt(list.SelectedIndex); Reload(); } });
        var save = new Button { Text = "Save", AutoSize = true };
        save.Click += (_, _) =>
        {
            if (!host && Route != "direct" && endpoints.Count == 0) { MessageBox.Show(this, "Add a cloud endpoint first."); return; }
            DialogResult = DialogResult.OK;
        };
        buttons.Controls.Add(save);
        buttons.Controls.Add(new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true });
        Controls.Add(list); Controls.Add(top); Controls.Add(buttons); Reload();

        void Edit(int index)
        {
            var current = index >= 0 ? endpoints[index] : new CloudEndpoint("BiRD Nest", NestProtocol.DefaultRelay, "", "");
            using var dialog = new Form { Text = "Cloud endpoint", ClientSize = new Size(610, 260), StartPosition = FormStartPosition.CenterParent, Font = Font };
            var fields = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(12) };
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110)); fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            var values = new[] { current.Name, current.Url, current.HostId, current.Key };
            var labels = new[] { "Name", "WSS URL", "Host ID", "Enrollment key" };
            var boxes = values.Select((value, i) => new TextBox { Text = value, Dock = DockStyle.Fill, UseSystemPasswordChar = i == 3 }).ToArray();
            for (int i = 0; i < 4; i++) { fields.Controls.Add(new Label { Text = labels[i], AutoSize = true }, 0, i); fields.Controls.Add(boxes[i], 1, i); }
            var ok = new Button { Text = "Save", AutoSize = true };
            ok.Click += (_, _) =>
            {
                try
                {
                    var changed = new CloudEndpoint(boxes[0].Text.Trim(), boxes[1].Text.Trim(), boxes[2].Text.Trim(), boxes[3].Text.Trim());
                    changed.Validate();
                    if (index >= 0) endpoints[index] = changed; else endpoints.Add(changed);
                    dialog.DialogResult = DialogResult.OK;
                }
                catch (ArgumentException ex) { MessageBox.Show(dialog, ex.Message); }
            };
            fields.Controls.Add(ok, 1, 4); dialog.Controls.Add(fields); dialog.ShowDialog(this); Reload();
        }
    }

    public static void ConfigureHost(IWin32Window owner, string directory)
    {
        if (!ServerAccess.IsAdministrator) throw new InvalidOperationException("Elevate to edit host endpoints.");
        // Initialize the protected host identity before writing enrollment files.
        Identity.Create(directory, 47990);
        using var dialog = new CloudSettingsDialog(CloudTransport.ReadHostEndpoints(directory), "cloud", host: true);
        if (dialog.ShowDialog(owner) != DialogResult.OK) return;
        CloudTransport.RequireSeparateHostEnrollments(directory, dialog.Endpoints);
        string viewerPath = Path.Combine(directory, "cloud-viewers.json");
        var viewers = File.Exists(viewerPath) ? JsonSerializer.Deserialize<CloudHostSettings>(File.ReadAllText(viewerPath), Wire.Json)!.Endpoints.ToList() : [];
        foreach (var viewer in dialog.importedViewers)
        {
            viewers.RemoveAll(e => e.HostId == viewer.HostId && e.Url == viewer.Url);
            viewers.Add(viewer);
        }
        viewers = viewers.Where(v => dialog.Endpoints.Any(e => e.HostId == v.HostId && e.Url == v.Url)).ToList();
        File.WriteAllText(viewerPath, JsonSerializer.Serialize(new CloudHostSettings(viewers.ToArray()), Wire.Json));
        File.WriteAllText(CloudTransport.SettingsPath(directory), JsonSerializer.Serialize(new CloudHostSettings(dialog.Endpoints), Wire.Json));
        MessageBox.Show(owner, "Host endpoints saved. Imported viewer enrollment will be included in new pairings. Restart the host to apply changes. Manually added endpoints also need their separate viewer enrollment in cloud-viewers.json.");
    }
}
