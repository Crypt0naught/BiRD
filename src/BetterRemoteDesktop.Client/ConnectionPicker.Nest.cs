namespace BetterRemoteDesktop.Client;

internal sealed partial class ConnectionPicker
{
    private readonly NestLibrary nest;
    private readonly NestRelayEntry? deploymentRelay = NestRelayEntry.ReadDeployment(AppContext.BaseDirectory);
    private readonly Button seedImport = new() { Text = "Add Bird Seed…", AutoSize = true };
    private readonly ToolStripDropDownButton nestButton = new("Nest")
    {
        DisplayStyle = ToolStripItemDisplayStyle.Image, AutoToolTip = false, ShowDropDownArrow = false,
        ImageScaling = ToolStripItemImageScaling.None, Overflow = ToolStripItemOverflow.Never, Padding = new Padding(3, 0, 3, 0)
    };
    private readonly ContextMenuStrip accountMenu = new();
    private readonly ToolStripMenuItem accountStatus = new() { Enabled = false };
    private readonly ToolStripMenuItem signIn = new("Sign in or create account…");
    private readonly ToolStripMenuItem mfaSettings = new("Two-factor authentication…");
    private readonly ToolStripMenuItem signOut = new("Sign out");
    private readonly ToolStripMenuItem birdBoxFeed = new("BirdBox"), codexActivityFeed = new("Agentic Activity");
    private ToolStripMenuItem? mcpDownloadItem;
    private readonly System.Windows.Forms.Timer nestTimer = new() { Interval = 15000 };
    private bool accountAction;
    internal string UpdateRelay => nest.Relay ?? deploymentRelay?.Url ?? NestProtocol.DefaultRelay;

    private void AddNestMenu()
    {
        AppAppearance.StyleStrip(accountMenu);
        var downloads = new ToolStripMenuItem("Download from this Nest");
        foreach (var package in new[] { "client", "viewer", "host", "mcp" })
        {
            string selected = package;
            var item = new ToolStripMenuItem(package, null, (_, _) =>
            {
                var origin = new UriBuilder(NestProtocol.AccountUri(UpdateRelay)) { Path = "/" }.Uri.AbsoluteUri;
                using var dialog = new PackageDownloadWindow(new(origin, selected)); dialog.ShowDialog(this);
            });
            if (package == "mcp") mcpDownloadItem = item;
            downloads.DropDownItems.Add(item);
        }
        var serverSettings = new ToolStripMenuItem("Server settings…");
        serverSettings.Click += (_, _) =>
        {
            try
            {
                if (serverTabAllowed) ShowWindowsServiceSettings();
                else ServerAccess.OpenAdministrator();
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            { MessageBox.Show(this, ex.Message, "Server settings", MessageBoxButtons.OK, MessageBoxIcon.Information); }
        };
        var installForUser = new ToolStripMenuItem("Install BiRD for this user…");
        installForUser.Click += async (_, _) =>
        {
            installForUser.Enabled = false;
            try { await ViewerInstall.RunAsync(this, ct: lifetime.Token); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!IsDisposed) MessageBox.Show(this, "BiRD could not finish installation. " + ex.Message, "BiRD", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { if (!IsDisposed) installForUser.Enabled = true; }
        };
        accountMenu.Items.AddRange([accountStatus, signIn, mfaSettings, birdBoxFeed, codexActivityFeed, signOut, birdsEye, downloads, new ToolStripSeparator(), serverSettings,
            new ToolStripMenuItem("Media Hub settings…", null, (_, _) => { using var dialog = new MediaHubSettingsDialog(UpdateRelay, Font); dialog.ShowDialog(this); }),
            installForUser,
            new ToolStripMenuItem("Switch light/dark theme", null, (_, _) => AppAppearance.SwitchTheme(this)) { Enabled = !SystemInformation.HighContrast },
            new ToolStripSeparator(),
            new ToolStripMenuItem("About BiRD…", null, (_, _) => ShowAbout())]);
        nestButton.DropDown = accountMenu;
        nestButton.DropDownOpening += (_, _) => AppAppearance.StyleStrip(accountMenu);
        var nestImage = DrawNestIcon();
        nestButton.Image = nestImage;
        nestButton.Disposed += (_, _) => nestImage.Dispose();
        workspaceToolbar.Items.Add(nestButton);
        signIn.Click += async (_, _) => await WithAccountAction(SignInToNest);
        mfaSettings.Click += async (_, _) => await WithAccountAction(ManageMfaAsync);
        signOut.Click += async (_, _) => await WithAccountAction(async () =>
        {
            await nest.SignOut(lifetime.Token);
            RefreshList();
        });
        birdBoxFeed.Click += (_, _) => { SetAdminChatVisible(false); feeds.Open(WorkspaceFeedTabs.BirdBox); };
        codexActivityFeed.Click += (_, _) => { SetAdminChatVisible(false); feeds.Open(WorkspaceFeedTabs.CodexActivity); };
        seedImport.Click += async (_, _) => await WithAccountAction(ImportSeed);
        nestTimer.Tick += async (_, _) => await RefreshNest();
        ShowNestState();
    }

    private async Task ImportSeed()
    {
        if (nest.Login is null) await SignInToNest();
        if (nest.Login is null) return;
        string code = Microsoft.VisualBasic.Interaction.InputBox("Enter the 12-character code from the BiRD server.", "Add Bird Seed");
        if (string.IsNullOrWhiteSpace(code)) return;
        var id = await nest.RedeemSeed(code, lifetime.Token);
        if (!IsDisposed && !closing) RefreshList(id);
    }

    private async Task SignInToNest()
    {
        if (nest.Login is not null) return;
        var activeRelay = (workspace.SelectedTab?.Controls.OfType<Viewer>().FirstOrDefault())?.RelayUrl;
        var endpoints = new[] { activeRelay }.OfType<string>()
            .Concat(Selected?.Endpoint.Cloud.Select(e => e.Url) ?? [])
            .Concat(library.Read().Profiles.SelectMany(p => p.Endpoint.Cloud).Select(e => e.Url));
        using var dialog = new NestSignIn(endpoints, library: nest, deployment: deploymentRelay);
        while (dialog.ShowDialog(this) == DialogResult.OK)
        {
            if (dialog.SignedInViaSso) break;
            try
            {
                await nest.SignIn(dialog.Relay, dialog.Username, dialog.Password, dialog.CreateAccount, lifetime.Token);
                break;
            }
            catch (NestRequestException ex) when (!lifetime.IsCancellationRequested && ex.Reply?.MfaRequired == true)
            {
                string? code = PromptMfaCode("Enter your 6-digit authenticator code or a recovery code:");
                if (string.IsNullOrWhiteSpace(code)) continue;
                try
                {
                    await nest.SignIn(dialog.Relay, dialog.Username, dialog.Password, false, lifetime.Token, code.Trim());
                    break;
                }
                catch (Exception mfaEx) when (!lifetime.IsCancellationRequested && AccountError(mfaEx))
                { MessageBox.Show(this, AccountMessage(mfaEx), "Nest sign-in", MessageBoxButtons.OK, MessageBoxIcon.Information); }
            }
            catch (Exception ex) when (!lifetime.IsCancellationRequested && AccountError(ex))
            { MessageBox.Show(this, AccountMessage(ex), "Nest sign-in", MessageBoxButtons.OK, MessageBoxIcon.Information); }
        }
        if (nest.Login is { MustChange: true })
        {
            using var change = new NestSignIn([], newPassword: true);
            while (true)
            {
                if (change.ShowDialog(this) != DialogResult.OK)
                {
                    await nest.SignOut(lifetime.Token);
                    break;
                }
                try { await nest.ChangePassword(change.Password, lifetime.Token); break; }
                catch (Exception ex) when (!lifetime.IsCancellationRequested && AccountError(ex))
                { MessageBox.Show(this, AccountMessage(ex), "Nest password", MessageBoxButtons.OK, MessageBoxIcon.Information); }
            }
        }
        await RefreshNest();
        if (!IsDisposed) RefreshList();
    }

    private async Task WithAccountAction(Func<Task> action)
    {
        if (accountAction || closing || IsDisposed) return;
        accountAction = true;
        ShowNestState();
        try { await action(); }
        catch (Exception ex) when (AccountError(ex))
        {
            if (!IsDisposed && !closing)
                MessageBox.Show(this, AccountMessage(ex), "Nest account", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        finally
        {
            accountAction = false;
            if (!IsDisposed) ShowNestState();
        }
    }

    private async Task RefreshNest()
    {
        if (closing || IsDisposed) return;
        try
        {
            if (await nest.Sync(lifetime.Token) && !IsDisposed && !closing)
                RefreshList(Selected?.Id);
        }
        catch (OperationCanceledException) { }
        if (!IsDisposed) ShowNestState();
    }

    private void ShowNestState()
    {
        ShowAdminRole();
        bool signedIn = nest.Login is not null;
        bool showAgentic = !signedIn || nest.AgenticEnabled;
        birdBoxFeed.Available = codexActivityFeed.Available = showAgentic;
        if (mcpDownloadItem is not null) mcpDownloadItem.Available = showAgentic;
        adminWorkspace?.Machines.SetAgenticVisible(showAgentic);
        birdBoxFeed.Enabled = codexActivityFeed.Enabled = signedIn && !accountAction && showAgentic;
        signIn.Enabled = !accountAction && !signedIn;
        mfaSettings.Enabled = !accountAction && signedIn;
        signOut.Enabled = !accountAction && signedIn;
        seedImport.Enabled = !accountAction;
        accountStatus.Text = nest.Warning ?? (nest.Login is { } login && nest.Relay is { } relay
            ? $"{login.Username}  ·  {new Uri(relay).Authority}" : "Guest");
        nestButton.ToolTipText = nestButton.AccessibleName = "Nest account · " + accountStatus.Text;
    }

    private static Bitmap DrawNestIcon()
    {
        var image = new Bitmap(32, 32);
        using var graphics = Graphics.FromImage(image);
        using var stream = typeof(ConnectionPicker).Assembly.GetManifestResourceStream("NestMark.png")!;
        using var logo = Image.FromStream(stream);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        float scale = Math.Min(32f / logo.Width, 32f / logo.Height);
        float width = logo.Width * scale, height = logo.Height * scale;
        graphics.DrawImage(logo, (32 - width) / 2, (32 - height) / 2, width, height);
        return image;
    }

    private string? PromptMfaCode(string prompt)
    {
        using var form = new Form { Text = "Two-factor authentication", StartPosition = FormStartPosition.CenterParent,
            AutoScaleMode = AutoScaleMode.Dpi, Font = Font, ClientSize = new Size(420, 175), FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false };
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1 };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var box = new TextBox { Dock = DockStyle.Top, MaxLength = 32, PlaceholderText = "123456 or XXXX-XXXX-XXXX" };
        var ok = new Button { Text = "Verify", AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var row = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        row.Controls.AddRange([ok, cancel]);
        panel.Controls.Add(new Label { Text = prompt, AutoSize = true, MaximumSize = new Size(380, 0) });
        panel.Controls.Add(box);
        panel.Controls.Add(row);
        form.Controls.Add(panel);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        return form.ShowDialog(this) == DialogResult.OK ? box.Text.Trim() : null;
    }

    private async Task ManageMfaAsync()
    {
        if (nest.Login is null) return;
        var status = await nest.MfaCommand("mfa-status", lifetime.Token);
        if (!status.Enabled)
        {
            if (MessageBox.Show(this,
                $"Two-factor authentication is currently disabled (policy: {status.Policy ?? "optional"}).\r\nSet up TOTP authenticator now?",
                "Two-factor authentication", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            var start = await nest.MfaCommand("mfa-enroll-start", lifetime.Token);
            string? code = PromptMfaCode($"Add this setup key to your authenticator app:\r\n\r\n{start.Secret}\r\n\r\nThen enter the 6-digit code:");
            if (string.IsNullOrWhiteSpace(code)) return;
            var confirmed = await nest.MfaCommand("mfa-enroll-confirm", lifetime.Token, code);
            string codesText = confirmed.RecoveryCodes is { Length: > 0 } ? string.Join("\r\n", confirmed.RecoveryCodes) : "(none)";
            MessageBox.Show(this, "Two-factor authentication enabled.\r\n\r\nSave these single-use recovery codes securely:\r\n\r\n" + codesText,
                "Recovery codes", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        else
        {
            if (MessageBox.Show(this,
                $"Two-factor authentication is enabled ({status.RemainingRecoveryCodes} recovery codes remaining, policy: {status.Policy ?? "optional"}).\r\n" +
                "Click Yes to disable MFA (if permitted by policy), or No to close.",
                "Two-factor authentication", MessageBoxButtons.YesNo, MessageBoxIcon.Information) != DialogResult.Yes) return;
            string? code = PromptMfaCode("Enter a current 6-digit authenticator code to disable two-factor authentication:");
            if (string.IsNullOrWhiteSpace(code)) return;
            await nest.MfaCommand("mfa-disable", lifetime.Token, code);
            MessageBox.Show(this, "Two-factor authentication has been disabled.", "Two-factor authentication", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private static bool AccountError(Exception ex) => NestLibrary.IsStorageError(ex) || NestLibrary.IsNetworkError(ex) ||
        ex is ArgumentException or FormatException or InvalidOperationException;
    private static string AccountMessage(Exception ex) => ex is NestRequestException or ArgumentException ? ex.Message : "Could not complete the Nest request.";
}
