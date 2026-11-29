using System.Net.Http.Json;
using System.Text;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private readonly Label backupStatus = new() { AutoSize = true, ForeColor = AppAppearance.Text, Margin = new Padding(3, 12, 3, 3) };
    private Panel BackupPage()
    {
        var summary = new Label { AutoSize = true, ForeColor = Muted,
            Text = "Preserve accounts, enrollments, job history, reviews, reports, collaboration files, and deployment settings." };
        var tools = Toolbar();
        tools.Controls.AddRange([Action("Export backup…", () => RunRequest(ExportBackup), primary: true),
            Action("Import backup…", () => RunRequest(ImportBackup)),
            Action("Backup settings…", () => RunRequest(EditBackupSettings)),
            Action("Back up now", () => RunRequest(async () =>
            {
                await Post<NestBackupSettingsCommand, NestBackupSettings>("/admin/backup/run-now", new("run-now"));
                await ReadBackupSettings();
            }))]);
        var help = new Label { AutoSize = true, ForeColor = Ink, Margin = new Padding(3, 8, 3, 3),
            Text = "Keep the backup file and its passphrase separately. Import into an empty Nest, then restart the Nest service." };
        var content = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
        content.Controls.Add(help); content.Controls.Add(backupStatus);
        return Page("Backup", "Nest backup and restore", summary, tools, content);
    }

    private async Task ReadBackupSettings()
    {
        var settings = await Post<NestBackupSettingsCommand, NestBackupSettings>("/admin/backup/settings", new("status"));
        if (IsDisposed) return;
        backupStatus.Text = $"Schedule: {(settings.Enabled ? $"Daily at {settings.Hour:00}:{settings.Minute:00} ({settings.TimeZone}) · keep {settings.Keep}" : "Disabled")}\n" +
            $"Folder: {(settings.Folder.Length == 0 ? "Not selected" : settings.Folder)}\n" +
            $"Next: {settings.NextRun?.ToLocalTime().ToString("g") ?? "Not scheduled"}\n" +
            $"Last success: {settings.LastSuccess?.ToLocalTime().ToString("g") ?? "None"}\n" +
            (settings.Running ? "Backup running…\n" : "") + (settings.LastError ?? "");
    }

    private async Task EditBackupSettings()
    {
        var settings = await Post<NestBackupSettingsCommand, NestBackupSettings>("/admin/backup/settings", new("status"));
        using var dialog = BackupSettingsDialog(settings, async command =>
            { await Post<NestBackupSettingsCommand, NestBackupSettings>("/admin/backup/settings", command); });
        dialog.ShowDialog(this); await ReadBackupSettings();
    }

    private static Form BackupSettingsDialog(NestBackupSettings settings, Func<NestBackupSettingsCommand, Task> persist)
    {
        var dialog = DeploymentDialog("Nest backup settings", out var grid);
        dialog.ClientSize = new Size(620, 580);
        var enabled = new CheckBox { Text = "Enable daily local backups", Checked = settings.Enabled, AutoSize = true };
        var folder = new TextBox { Text = settings.Folder, Dock = DockStyle.Fill, MaxLength = 1024, AccessibleName = "Local backup folder" };
        var browse = new Button { Text = "Choose folder…", AutoSize = true }; AppAppearance.StyleButton(browse);
        browse.Click += (_, _) => { using var picker = new FolderBrowserDialog { Description = "Choose the local Nest backup folder", UseDescriptionForTitle = true, SelectedPath = folder.Text }; if (picker.ShowDialog(dialog) == DialogResult.OK) folder.Text = picker.SelectedPath; };
        var time = new DateTimePicker { Format = DateTimePickerFormat.Custom, CustomFormat = "HH:mm", ShowUpDown = true,
            Value = DateTime.Today.AddHours(settings.Hour).AddMinutes(settings.Minute), Width = 110 };
        var keep = new NumericUpDown { Minimum = 1, Maximum = 365, Value = settings.Keep, Width = 100 };
        var phrase = new TextBox { Dock = DockStyle.Fill, MaxLength = 128, UseSystemPasswordChar = true };
        var confirm = new TextBox { Dock = DockStyle.Fill, MaxLength = 128, UseSystemPasswordChar = true };
        var validation = new Label { AutoSize = true, MaximumSize = new Size(540, 0) };
        grid.Controls.Add(enabled); DeploymentField(grid, "Local destination", folder); grid.Controls.Add(browse);
        DeploymentField(grid, "Daily time · " + settings.TimeZone, time); DeploymentField(grid, "Backups to keep", keep);
        DeploymentField(grid, settings.HasPassphrase ? "New passphrase (leave blank to keep existing)" : "Encryption passphrase (12+ characters)", phrase);
        DeploymentField(grid, "Confirm new passphrase", confirm);
        grid.Controls.Add(new Label { Text = "Keep the passphrase separately so backups can be restored on a new Nest.\nScheduled settings and the saved secret are local to this Nest installation.", AutoSize = true });
        grid.Controls.Add(validation);
        var save = DeploymentButtons(dialog, grid, "Save settings"); save.DialogResult = DialogResult.None;
        bool saving = false;
        dialog.FormClosing += (_, e) => { if (saving) e.Cancel = true; };
        save.Click += async (_, _) =>
        {
            if (saving) return;
            if (phrase.Text != confirm.Text) { validation.Text = "The passphrases must match."; return; }
            saving = true; save.Enabled = false;
            try
            {
                await persist(new("save", enabled.Checked, folder.Text, time.Value.Hour, time.Value.Minute, (int)keep.Value, phrase.Text.Length == 0 ? null : phrase.Text));
                saving = false; dialog.DialogResult = DialogResult.OK;
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
            { validation.Text = ex.Message; }
            finally { saving = false; save.Enabled = true; }
        };
        return dialog;
    }

    internal static void RenderBackupPreview(string output)
    {
        Directory.CreateDirectory(output);
        NestBackupSettingsCommand? submitted = null;
        using var dialog = BackupSettingsDialog(new(Folder: @"C:\NestBackups", TimeZone: "Eastern Standard Time"),
            command => { submitted = command; return Task.CompletedTask; });
        dialog.StartPosition = FormStartPosition.Manual; dialog.Location = new Point(-20000, -20000);
        dialog.Show(); Application.DoEvents();
        using (var bitmap = new Bitmap(dialog.Width, dialog.Height))
        { dialog.DrawToBitmap(bitmap, new(Point.Empty, bitmap.Size)); bitmap.Save(Path.Combine(output, "nest-backup-settings.png")); }
        var controls = Descendants(dialog).ToArray();
        var time = controls.OfType<DateTimePicker>().Single();
        var keep = controls.OfType<NumericUpDown>().Single();
        if (time.Value.Hour != 2 || time.Value.Minute != 0 || keep.Value != 14)
            throw new Exception("Backup settings defaults did not render correctly.");
        controls.OfType<CheckBox>().Single().Checked = true;
        controls.OfType<TextBox>().Single(t => t.AccessibleName == "Local backup folder").Text = @"C:\SelectedBackups";
        time.Value = DateTime.Today.AddHours(6).AddMinutes(30); keep.Value = 21;
        foreach (var password in controls.OfType<TextBox>().Where(t => t.UseSystemPasswordChar)) password.Text = "synthetic backup passphrase";
        ((Button)dialog.AcceptButton!).PerformClick();
        if (submitted is not { Enabled: true, Hour: 6, Minute: 30, Keep: 21, Folder: @"C:\SelectedBackups" }) throw new Exception("Backup settings controls did not submit the selected values.");
        dialog.Close(); Console.WriteLine("PASS native backup settings dialog shows 2 AM / keep 14 defaults and submits edited folder, time and retention");
        static IEnumerable<Control> Descendants(Control parent) => parent.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Descendants(c)));
    }

    private async Task ExportBackup()
    {
        using var picker = new SaveFileDialog { Filter = "Nest backup (*.birdbackup)|*.birdbackup",
            AddExtension = true, FileName = "BiRD-Nest.birdbackup" };
        if (picker.ShowDialog(this) != DialogResult.OK || BackupPassphrase(import: false) is not { } phrase) return;
        string temporary = picker.FileName + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            using var request = BackupRequest("export", phrase, new ByteArrayContent([]));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            await VerifyBackupResponse(response);
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await response.Content.CopyToAsync(output);
            File.Move(temporary, picker.FileName, overwrite: true);
            feedback.Text = "Encrypted Nest backup saved.";
        }
        finally { File.Delete(temporary); }
    }

    private async Task ImportBackup()
    {
        using var picker = new OpenFileDialog { Filter = "Nest backup (*.birdbackup)|*.birdbackup", CheckFileExists = true };
        if (picker.ShowDialog(this) != DialogResult.OK || BackupPassphrase(import: true) is not { } phrase) return;
        await using var input = File.OpenRead(picker.FileName);
        using var request = BackupRequest("import", phrase, new StreamContent(input));
        using var response = await client.SendAsync(request);
        await VerifyBackupResponse(response);
        feedback.Text = "Backup staged. Restart the Nest service to apply it.";
        MessageBox.Show(this, feedback.Text, "Import Nest backup", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static HttpRequestMessage BackupRequest(string operation, string phrase, HttpContent content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/admin/backup/" + operation) { Content = content };
        byte[] bytes = Encoding.UTF8.GetBytes(phrase);
        try { request.Headers.Add(NestBackup.PassphraseHeader, Convert.ToBase64String(bytes)); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
        return request;
    }

    private static async Task VerifyBackupResponse(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "application/json" &&
            await response.Content.ReadFromJsonAsync<NestReply>(Wire.Json) is { Error: { Length: > 0 and <= 200 } error })
            throw new NestAdminRequestException(error);
        response.EnsureSuccessStatusCode();
    }

    private string? BackupPassphrase(bool import)
    {
        using var dialog = DeploymentDialog(import ? "Import encrypted Nest backup" : "Encrypt Nest backup", out var grid);
        var password = new TextBox { Dock = DockStyle.Fill, MaxLength = 128, UseSystemPasswordChar = true };
        var confirm = new TextBox { Dock = DockStyle.Fill, MaxLength = 128, UseSystemPasswordChar = true };
        var validation = new Label { AutoSize = true };
        DeploymentField(grid, "Passphrase (12 characters or more)", password);
        if (!import) DeploymentField(grid, "Confirm passphrase", confirm);
        grid.Controls.Add(validation);
        var next = DeploymentButtons(dialog, grid, import ? "Stage import" : "Export");
        next.DialogResult = DialogResult.None;
        next.Click += (_, _) =>
        {
            if (password.Text.Length < 12) validation.Text = "Use at least 12 characters.";
            else if (!import && password.Text != confirm.Text) validation.Text = "The passphrases must match.";
            else dialog.DialogResult = DialogResult.OK;
        };
        return dialog.ShowDialog(this) == DialogResult.OK ? password.Text : null;
    }
}
