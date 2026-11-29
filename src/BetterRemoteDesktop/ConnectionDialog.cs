using System.Text.Json;

namespace BetterRemoteDesktop;

public sealed class ConnectionDialog : Form
{
    public static string AgentInstructions(Connection connection)
    {
        string target = connection.Route == "cloud" ? "through Nest using Cloud only" : $"at {connection.Host}:{connection.Port}";
        return $"""
BRD DEVELOPER HANDOFF
Connect {target} using the BRD app and the private pairing file from the owner.

1. Extract the Windows developer ZIP.
2. Open brd-client.exe, choose Connections, and import the pairing file.
3. For command-line access, check the endpoint first.
   .\brd-dev.exe status --connection .\connection.json
4. Use the session's approved network route to this endpoint. Keep the pairing
   file out of chat, command output, and source control.
""";
    }
    public ConnectionDialog(Connection connection) : this(connection, "Connection handoff", null) { }

    internal ConnectionDialog(Connection connection, string title, Func<IWin32Window, Task>? createSeed = null, string? guidance = null)
    {
        Text = AppBrand.Name + " — " + title;
        Icon = AppBrand.WindowIcon;
        ClientSize = new Size(1100, 760);
        MinimumSize = new Size(760, 360);
        StartPosition = FormStartPosition.CenterParent;
        string json = JsonSerializer.Serialize(connection, new JsonSerializerOptions(Wire.Json) { WriteIndented = true });
        string instructions = AgentInstructions(connection);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 3 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 60));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        var note = new Label { Dock = DockStyle.Fill, AutoSize = false,
            Text = guidance ?? (createSeed is null ? "Send the pairing file privately because it grants remote control."
                : "Verified Windows service via Nest. On the other computer, choose Add Bird Seed for revocable access, or Paste JSON / Import connection for a private pairing.") };
        var content = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, WordWrap = true,
            ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 10), Text = instructions, BackColor = Color.White, ForeColor = Color.Black };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(0, 8, 0, 0) };
        bool administrator = ServerAccess.IsAdministrator;
        var copy = new Button { Text = "Copy JSON", AutoSize = true, Enabled = administrator };
        var copyInstructions = new Button { Text = "Copy agent instructions", AutoSize = true };
        var toggle = new Button { Text = "Show JSON only", AutoSize = true, Enabled = administrator };
        var saveInstructions = new Button { Text = "Save handoff…", AutoSize = true };
        var save = new Button { Text = "Save connection.json…", AutoSize = true, Enabled = administrator };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
        copy.Click += (_, _) => { try { Clipboard.SetText(json); copy.Text = "Copied"; } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not copy"); } };
        copyInstructions.Click += (_, _) => { try { Clipboard.SetText(instructions); copyInstructions.Text = "Instructions copied"; } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not copy"); } };
        toggle.Click += (_, _) => { bool showJson = content.Text == instructions; content.Text = showJson ? json : instructions; toggle.Text = showJson ? "Show agent instructions" : "Show JSON only"; content.Select(0, 0); };
        saveInstructions.Click += (_, _) =>
        {
            using var picker = new SaveFileDialog { FileName = "BRD-DEVELOPER-HANDOFF.txt", Filter = "BRD handoff|*.txt", OverwritePrompt = true };
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            try { using var output = new StreamWriter(new FileStream(picker.FileName, FileMode.CreateNew, FileAccess.Write)); output.Write(instructions); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not save; choose a new filename"); }
        };
        save.Click += (_, _) =>
        {
            using var picker = new SaveFileDialog { FileName = "connection.json", Filter = "Connection JSON|*.json", OverwritePrompt = true };
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            try { Identity.ExportConnection(connection, picker.FileName); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not save; choose a new filename"); }
        };
        if (createSeed is not null)
        {
            var seed = new Button { Text = "Create Bird Seed…", AutoSize = true, Enabled = administrator };
            AppAppearance.StyleButton(seed, primary: true);
            seed.Click += async (_, _) =>
            {
                seed.Enabled = false;
                try { await createSeed(this); }
                catch (Exception ex) when (ex is IOException or HttpRequestException or ArgumentException or UnauthorizedAccessException
                    or InvalidOperationException or OperationCanceledException or JsonException)
                { if (!IsDisposed) MessageBox.Show(this, ex.Message, "Could not create Bird Seed"); }
                finally { if (!IsDisposed) seed.Enabled = true; }
            };
            buttons.Controls.Add(seed);
        }
        buttons.Controls.AddRange([copyInstructions, saveInstructions, toggle, copy, save, close]);
        layout.Controls.Add(note, 0, 0); layout.Controls.Add(content, 0, 1); layout.Controls.Add(buttons, 0, 2);
        Controls.Add(layout); CancelButton = close;
        Shown += (_, _) => { content.Select(0, 0); close.Focus(); };
    }
    public static void RenderPreview(string path)
    {
        // Public dummy values only: never render a real credential for package previews.
        using var dialog = new ConnectionDialog(new Connection("192.0.2.10", 47990, new string('A', 64), new string('B', 64)));
        dialog.Show(); Application.DoEvents();
        foreach (var box in dialog.Controls.OfType<TableLayoutPanel>().SelectMany(p => p.Controls.OfType<TextBox>())) box.Select(0, 0);
        dialog.Refresh();
        using var bitmap = new Bitmap(dialog.Width, dialog.Height);
        dialog.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        dialog.Close();
    }
}
