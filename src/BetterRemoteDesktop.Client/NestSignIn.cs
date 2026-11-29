namespace BetterRemoteDesktop.Client;

internal sealed class NestSignIn : Form
{
    private readonly ComboBox relay = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox username = new() { Dock = DockStyle.Fill, MaxLength = 32 };
    private readonly TextBox password = new() { Dock = DockStyle.Fill, MaxLength = 128, UseSystemPasswordChar = true };
    private readonly CheckBox create = new() { Text = "Create an account", AutoSize = true };
    private readonly Button ssoButton = new() { Text = "Sign in with Single Sign-On (Browser)…", AutoSize = true, Visible = false, Margin = new Padding(0, 8, 0, 0) };
    private CancellationTokenSource? authProbeCts;
    internal string Relay => ((NestRelayEntry)relay.SelectedItem!).Url;
    internal string Username => username.Text.Trim();
    internal string Password => password.Text;
    internal bool CreateAccount => create.Checked;
    internal bool SignedInViaSso { get; private set; }

    internal NestSignIn(IEnumerable<string> endpoints, bool newPassword = false, NestLibrary? library = null, NestRelayEntry? deployment = null)
    {
        Text = newPassword ? "Choose a new Nest password" : "Sign in to Nest";
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 10);
        ClientSize = new Size(550, newPassword ? 250 : 432);
        FormBorderStyle = FormBorderStyle.Sizable;
        AutoScroll = true;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        var grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(22), ColumnCount = 1 };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var description = new Label { AutoSize = true, Margin = new Padding(3, 0, 3, 14), UseMnemonic = false };
        grid.Controls.Add(description);
        grid.SizeChanged += (_, _) => description.MaximumSize = new Size(Math.Max(1, grid.ClientSize.Width - grid.Padding.Horizontal - description.Margin.Horizontal), 0);
        Controls.Add(grid);
        var availability = new Label { AutoSize = true, Margin = new Padding(3, 2, 3, 0), Visible = false };
        var addRelay = new Button { Text = "+", AccessibleName = "Add a Nest relay", AutoSize = true };
        if (!newPassword)
        {
            var choices = endpoints.Select(TryRelay).OfType<NestRelayEntry>().ToArray();
            NestRelayEntry[] saved = [];
            try { saved = library?.SavedRelays() ?? []; }
            catch (Exception ex) when (NestLibrary.IsStorageError(ex) || ex is ArgumentException)
            { availability.Text = "Saved relay names could not be loaded."; availability.Visible = true; }
            if (deployment is not null) saved = [.. saved, deployment];
            var available = saved.Concat(choices).Append(NestRelayEntry.FromAddress("BiRD Nest", NestProtocol.DefaultRelay))
                .DistinctBy(entry => entry.Url).ToArray();
            relay.Items.AddRange(available);
            var selected = choices.FirstOrDefault()?.Url ?? deployment?.Url ?? NestProtocol.DefaultRelay;
            relay.SelectedIndex = Array.FindIndex(available, entry => entry.Url == selected);
            var row = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Margin = Padding.Empty };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.Controls.Add(relay, 0, 0);
            if (library is not null) row.Controls.Add(addRelay, 1, 0);
            Add("Nest relay", row);
            grid.Controls.Add(availability);
            Add("Username", username);
        }
        var passwordLabel = Add("Password", password);
        if (!newPassword)
        {
            create.Margin = new Padding(3, 10, 3, 6);
            grid.Controls.Add(create);
        }
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft,
            Margin = new Padding(0, 12, 0, 0), WrapContents = false };
        var confirm = new Button { Text = newPassword ? "Set password" : "Sign in", AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        buttons.Controls.AddRange([confirm, cancel]);
        if (!newPassword && library is not null)
        {
            grid.Controls.Add(ssoButton);
            ssoButton.Click += async (_, _) =>
            {
                if (relay.SelectedItem is not NestRelayEntry) return;
                ssoButton.Enabled = confirm.Enabled = addRelay.Enabled = relay.Enabled = false;
                availability.Text = "Opening browser for Single Sign-On…";
                availability.Visible = true;
                using var oidcCts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                FormClosedEventHandler onClosed = (_, _) => oidcCts.Cancel();
                FormClosed += onClosed;
                try
                {
                    var link = await library.StartOidcSignIn(Relay, oidcCts.Token);
                    if (!string.IsNullOrWhiteSpace(link.AuthorizeUrl))
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link.AuthorizeUrl) { UseShellExecute = true });
                    availability.Text = "Waiting for SSO completion in browser…";
                    while (!oidcCts.IsCancellationRequested)
                    {
                        await Task.Delay(1200, oidcCts.Token);
                        if (await library.PollOidcSignIn(Relay, link, oidcCts.Token))
                        {
                            SignedInViaSso = true;
                            DialogResult = DialogResult.OK;
                            Close();
                            return;
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) when (NestLibrary.IsNetworkError(ex) || NestLibrary.IsStorageError(ex) || ex is InvalidOperationException)
                {
                    if (!IsDisposed) MessageBox.Show(this, ex.Message, "Single Sign-On", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                finally
                {
                    FormClosed -= onClosed;
                    if (!IsDisposed)
                    {
                        ssoButton.Enabled = confirm.Enabled = addRelay.Enabled = relay.Enabled = true;
                        availability.Visible = false;
                    }
                }
            };
        }
        grid.Controls.Add(buttons);
        AcceptButton = confirm; CancelButton = cancel;
        create.CheckedChanged += (_, _) => ShowMode();
        relay.SelectedIndexChanged += (_, _) => { availability.Visible = false; ProbeSso(); };
        Shown += (_, _) => { (newPassword ? (Control)password : username).Focus(); ProbeSso(); };
        FormClosed += (_, _) => { authProbeCts?.Cancel(); authProbeCts?.Dispose(); };

        async void ProbeSso()
        {
            if (newPassword || library is null || relay.SelectedItem is not NestRelayEntry)
            { ssoButton.Visible = false; return; }
            authProbeCts?.Cancel();
            authProbeCts?.Dispose();
            var cts = authProbeCts = new CancellationTokenSource();
            try
            {
                var methods = await library.AuthMethods(Relay, cts.Token);
                if (!IsDisposed && !cts.IsCancellationRequested && methods is { OidcEnabled: true })
                {
                    string label = string.IsNullOrWhiteSpace(methods.OidcProviderName) ? "Single Sign-On" : methods.OidcProviderName;
                    ssoButton.Text = $"Sign in with {label} (Browser)…";
                    ssoButton.Visible = !create.Checked;
                }
                else if (!IsDisposed && !cts.IsCancellationRequested)
                {
                    ssoButton.Visible = false;
                }
            }
            catch { if (!IsDisposed) ssoButton.Visible = false; }
        }
        if (library is not null) addRelay.Click += async (_, _) =>
        {
            if (EditRelay() is not { } added) return;
            try { library.SaveRelay(added); }
            catch (Exception ex) when (NestLibrary.IsStorageError(ex) || ex is InvalidOperationException or ArgumentException)
            { MessageBox.Show(this, "Could not save the Nest relay. " + ex.Message, "Nest relay", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            int index = relay.Items.Cast<NestRelayEntry>().ToList().FindIndex(item => item.Url == added.Url);
            if (index < 0) index = relay.Items.Add(added);
            else relay.Items[index] = added;
            relay.SelectedIndex = index;
            availability.Text = "Checking Nest relay…";
            availability.Visible = true;
            confirm.Enabled = addRelay.Enabled = relay.Enabled = false;
            using var check = new CancellationTokenSource();
            FormClosedEventHandler closed = (_, _) => check.Cancel();
            FormClosed += closed;
            try
            {
                bool online = await library.TestRelay(added.Url, check.Token);
                if (!IsDisposed) availability.Text = online ? "Available · Nest answered." : "Unavailable · The relay was saved for later.";
            }
            finally
            {
                FormClosed -= closed;
                if (!IsDisposed) confirm.Enabled = addRelay.Enabled = relay.Enabled = true;
            }
        };
        ShowMode();

        Label Add(string label, Control field)
        {
            var caption = new Label { Text = label, AutoSize = true, Margin = new Padding(3, 8, 3, 0) };
            grid.Controls.Add(caption);
            grid.Controls.Add(field);
            return caption;
        }

        void ShowMode()
        {
            description.Text = newPassword ? "Choose a new password for your existing Nest account."
                : create.Checked ? "Create a Nest account on the relay below. It can sync your saved connections and receive access to machines an admin shares with you."
                : "Sign in to your BiRD Nest account to sync your saved connections and open machines shared with you.";
            passwordLabel.Text = newPassword ? "New password (12 characters or more)"
                : create.Checked ? "Password (12 characters or more)" : "Password";
            if (!newPassword) confirm.Text = create.Checked ? "Create account" : "Sign in";
        }

        NestRelayEntry? TryRelay(string endpoint)
        {
            try { return NestRelayEntry.FromAddress(endpoint == NestProtocol.DefaultRelay ? "BiRD Nest" : "", endpoint); }
            catch (ArgumentException) { return null; }
        }
    }

    private NestRelayEntry? EditRelay()
    {
        using var form = new Form { Text = "Add a Nest relay", StartPosition = FormStartPosition.CenterParent,
            AutoScaleMode = AutoScaleMode.Dpi, Font = Font, ClientSize = new Size(470, 210), FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false };
        var fields = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1 };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var name = new TextBox { Dock = DockStyle.Top, MaxLength = 80 };
        var address = new TextBox { Dock = DockStyle.Top, MaxLength = 2048, PlaceholderText = "nest.example.com" };
        var save = new Button { Text = "Add relay", AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        actions.Controls.AddRange([save, cancel]);
        fields.Controls.Add(new Label { Text = "Name (optional)", AutoSize = true });
        fields.Controls.Add(name);
        fields.Controls.Add(new Label { Text = "Domain name, IP address, or relay URL", AutoSize = true });
        fields.Controls.Add(address);
        fields.Controls.Add(actions);
        form.Controls.Add(fields);
        form.AcceptButton = save;
        form.CancelButton = cancel;
        while (form.ShowDialog(this) == DialogResult.OK)
        {
            try { return NestRelayEntry.FromAddress(name.Text, address.Text); }
            catch (ArgumentException ex) { MessageBox.Show(form, ex.Message, form.Text, MessageBoxButtons.OK, MessageBoxIcon.Information); }
        }
        return null;
    }
}
