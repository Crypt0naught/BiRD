using System.Reflection;

namespace BetterRemoteDesktop.Client;

internal sealed partial class ConnectionPicker
{
    internal ViewerUpdates? ManualUpdates;
    private void ShowAbout(Action<Form, TableLayoutPanel>? preview = null,
        Func<CancellationToken, Task<BrdUpdateStatus>>? viewerCheck = null, bool previewUpdate = true, Action<Image>? copyImage = null)
    {
        var viewer = ActiveViewer;
        string relay = UpdateRelay;
        var assembly = typeof(ConnectionPicker).Assembly;
        string version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString() ?? "Unknown";
        using var dialog = new Form
        {
            Text = "About BiRD", Icon = AppBrand.WindowIcon, StartPosition = FormStartPosition.CenterParent, Font = Font,
            AutoScaleMode = AutoScaleMode.Dpi, AutoScaleDimensions = new SizeF(96, 96),
            ClientSize = new Size(640, 360), FormBorderStyle = FormBorderStyle.Sizable,
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, BackColor = AppAppearance.Surface,
            ForeColor = AppAppearance.Text
        };
        using var check = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        using var actions = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var details = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(16), ColumnCount = 2, RowCount = 4 };
        details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38));
        details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62));
        Add(0, "Viewer version", version);
        var viewerUpdate = Add(1, "Viewer updates", "Click Check for Update to check this viewer with Nest.");
        string? local = null;
        if (viewer is null)
        {
            try { local = ServerAccess.InstalledHostVersion; }
            catch (Exception ex) when (ex is IOException or BadImageFormatException) { local = null; }
        }
        var hostVersion = Add(2, viewer is null ? "Local host version" : "Connected host version",
            viewer is null ? local ?? "No local host version reported." : "Reading host version…");
        var hostUpdate = Add(3, "Host updates", viewer is null ? "Connect to a host to check its updates." : "Checking with host…");
        if (viewer is not null)
        {
            Add(4, "Connected machine", viewer.MachineName);
            Add(5, "Connection route", viewer.RouteDescription);
            Add(6, "Saved direct address", viewer.SavedDirectAddress);
        }
        var progressText = new Label { Dock = DockStyle.Top, AutoSize = true, Visible = false };
        var progress = new ProgressBar { Dock = DockStyle.Top, Height = 22, Minimum = 0, Maximum = 100, Visible = false };
        var progressPanel = new Panel { Dock = DockStyle.Bottom, Height = 60, Visible = false, Padding = new Padding(16, 4, 16, 4) };
        progressPanel.Controls.Add(progress);
        progressPanel.Controls.Add(progressText);
        var checkUpdates = new Button { Name = "checkViewerUpdates", Text = "Check for Update", AutoSize = true };
        AppAppearance.StyleButton(checkUpdates);
        var updateViewer = new Button { Name = "updateViewer", Text = "Update viewer", AutoSize = true, Visible = false };
        var updateHost = new Button { Text = "Update host", AutoSize = true, Visible = false };
        long? hostUpdateSequence = null;
        AppAppearance.StyleButton(updateViewer, primary: true);
        AppAppearance.StyleButton(updateHost);
        var close = new Button { Text = "Close", DialogResult = DialogResult.OK, AutoSize = true, Anchor = AnchorStyles.Right };
        AppAppearance.StyleButton(close);
        var screenshot = new Button { Name = "copyAboutScreenshot", Text = "Copy screenshot", AutoSize = true,
            AccessibleDescription = "Copy this About dialog as an image to paste into a troubleshooting chat." };
        AppAppearance.StyleButton(screenshot);
        screenshot.Click += (_, _) =>
        {
            try
            {
                using var image = new Bitmap(dialog.Width, dialog.Height);
                dialog.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
                if (copyImage is not null) copyImage(image); else Clipboard.SetImage(image);
                screenshot.Text = "Screenshot copied";
            }
            catch (System.Runtime.InteropServices.ExternalException)
            { MessageBox.Show(dialog, "The clipboard is busy. Try Copy screenshot again.", "About BiRD"); }
        };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true,
            FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(12) };
        buttons.Controls.Add(close);
        buttons.Controls.Add(updateViewer);
        buttons.Controls.Add(updateHost);
        buttons.Controls.Add(checkUpdates);
        buttons.Controls.Add(screenshot);
        scroll.Controls.Add(details);
        dialog.Controls.Add(scroll);
        dialog.Controls.Add(progressPanel);
        dialog.Controls.Add(buttons);
        dialog.AcceptButton = dialog.CancelButton = close;
        dialog.Shown += async (_, _) =>
        {
            Fit();
            if (preview is null) await CheckHost();
            Fit();
            if (preview is not null)
            {
                // Offline preview supplies long host metadata without contacting a computer.
                hostVersion.Text = version;
                hostUpdate.Text = UpdateText(new(BrdUpdateState.Disabled));
                if (previewUpdate)
                {
                    updateViewer.Visible = updateHost.Visible = true;
                    viewerUpdate.Text = hostUpdate.Text = UpdateText(new(BrdUpdateState.Available, 123));
                    ShowProgress(new("Downloading", 75 * 1048576, 150 * 1048576, 123));
                }
                Fit();
                preview(dialog, details);
                dialog.Close();
            }
        };
        dialog.Resize += (_, _) => Wrap();
        dialog.FormClosed += (_, _) => { check.Cancel(); actions.Cancel(); };
        checkUpdates.Click += async (_, _) =>
        {
            checkUpdates.Enabled = updateViewer.Enabled = updateHost.Enabled = false;
            checkUpdates.Text = "Checking…";
            updateViewer.Visible = false;
            viewerUpdate.Text = "Checking with Nest…";
            Fit();
            try { await Task.WhenAll(CheckViewer(), CheckHost()); }
            finally
            {
                if (!dialog.IsDisposed)
                {
                    checkUpdates.Text = "Check for Update";
                    checkUpdates.Enabled = updateViewer.Enabled = updateHost.Enabled = true;
                    Fit();
                }
            }
        };
        updateViewer.Click += async (_, _) =>
        {
            if (ManualUpdates is null) { viewerUpdate.Text = "The viewer updater is unavailable in this session."; Fit(); return; }
            checkUpdates.Enabled = updateViewer.Enabled = updateHost.Enabled = false;
            try
            {
                if (!await ManualUpdates.PrepareNow(ShowProgress, actions.Token))
                    throw new InvalidOperationException("No newer verified viewer update is available.");
                ShowProgress(new("Installing"));
                ManualUpdates.StartManualRestart();
                viewerUpdate.Text = "Restarting BiRD to install the verified update…";
                dialog.Close();
                BeginInvoke(exitViewer);
            }
            catch (Exception ex) when (ViewerUpdates.Expected(ex))
            {
                if (!dialog.IsDisposed && dialog.Visible)
                { ShowProgress(new("Failed", Error: ex.Message)); checkUpdates.Enabled = updateViewer.Enabled = updateHost.Enabled = true; }
            }
        };
        updateHost.Click += async (_, _) =>
        {
            if (viewer is null) return;
            checkUpdates.Enabled = updateHost.Enabled = updateViewer.Enabled = false;
            try
            {
                ShowProgress(new("Checking"));
                await viewer.RequestHostUpdate(actions.Token);
                hostUpdate.Text = "Updating the host. Its viewers will reconnect after the service restarts.";
                bool finished = false;
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                while (elapsed.Elapsed < TimeSpan.FromMinutes(10))
                {
                    await Task.Delay(1000, actions.Token);
                    BrdHostAbout? info = null;
                    using var poll = CancellationTokenSource.CreateLinkedTokenSource(actions.Token);
                    poll.CancelAfter(TimeSpan.FromSeconds(5));
                    try { info = await viewer.ReadHostAbout(poll.Token); }
                    catch (Exception ex) when (!actions.IsCancellationRequested && ex is IOException or OperationCanceledException or
                        System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException) { }
                    if (info?.Progress is { } value)
                    {
                        if (value.Sequence > 0 && value.Sequence < hostUpdateSequence) continue;
                        ShowProgress(value);
                        if (value.Stage is "Complete" or "Failed") { finished = true; break; }
                    }
                    else ShowProgress(new("Reconnecting"));
                }
                if (!finished) throw new InvalidOperationException("Update monitoring timed out. Reopen About to check the host.");
                await CheckHost();
            }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or
                System.Net.WebSockets.WebSocketException or System.Net.Http.HttpRequestException or
                InvalidOperationException or ObjectDisposedException or OperationCanceledException or
                System.Text.Json.JsonException or ArgumentException or System.Security.Authentication.AuthenticationException)
            {
                if (!dialog.IsDisposed && dialog.Visible) ShowProgress(new("Failed", Error: ex.Message));
            }
            finally { if (!dialog.IsDisposed) { checkUpdates.Enabled = updateHost.Enabled = updateViewer.Enabled = true; } }
        };
        if (preview is not null) { dialog.StartPosition = FormStartPosition.Manual; dialog.Location = new Point(-20000, -20000); }
        dialog.ShowDialog(this);

        Label Add(int row, string title, string text)
        {
            details.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            details.Controls.Add(new Label { Text = title, AutoSize = true, Margin = new Padding(3, 6, 14, 9) }, 0, row);
            var label = new Label { Text = text, AutoSize = true, MaximumSize = new Size(338, 0),
                Margin = new Padding(3, 6, 3, 9) };
            details.Controls.Add(label, 1, row);
            return label;
        }

        void Wrap()
        {
            int available = Math.Max(160, scroll.ClientSize.Width - details.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth);
            foreach (Label label in details.Controls.OfType<Label>())
            {
                float fraction = details.GetColumn(label) == 0 ? .38f : .62f;
                label.MaximumSize = new Size(Math.Max(60, (int)(available * fraction) - label.Margin.Horizontal), 0);
            }
        }

        void Fit()
        {
            if (dialog.IsDisposed) return;
            Wrap();
            details.PerformLayout();
            if (progressPanel.Visible) progressPanel.Height = progressText.GetPreferredSize(new Size(
                Math.Max(100, dialog.ClientSize.Width - progressPanel.Padding.Horizontal), 0)).Height + progress.Height + progressPanel.Padding.Vertical + 8;
            int height = details.GetPreferredSize(new Size(scroll.ClientSize.Width, 0)).Height + buttons.Height + (progressPanel.Visible ? progressPanel.Height : 0);
            var area = Screen.FromControl(dialog).WorkingArea;
            dialog.ClientSize = new Size(dialog.ClientSize.Width,
                Math.Min(height, area.Height - (dialog.Height - dialog.ClientSize.Height) - 24));
        }

        void ShowProgress(BrdUpdateProgress value)
        {
            if (dialog.IsDisposed || !dialog.Visible) return;
            progressPanel.Visible = progress.Visible = progressText.Visible = true;
            progress.Style = value.Stage == "Downloading" && value.Percent.HasValue ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
            if (value.Percent is { } percent) progress.Value = percent;
            progressText.Text = value.Stage == "Failed" ? "Update failed: " + value.Error : value.Stage == "Downloading"
                ? value.Percent is { } downloaded
                    ? $"Downloading… {downloaded}% · {value.Received / 1048576d:0.0} / {value.Total / 1048576d:0.0} MB"
                    : $"Downloading… {value.Received / 1048576d:0.0} MB received"
                : value.Stage + (value.Stage == "Complete" ? " · 100%" : "…");
            if (value.Stage is "Complete" or "Failed") { progress.Style = ProgressBarStyle.Continuous; if (value.Stage == "Complete") progress.Value = 100; }
            Fit();
        }

        async Task CheckViewer()
        {
            BrdUpdateStatus availability;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(check.Token);
            attempt.CancelAfter(TimeSpan.FromSeconds(15));
            try { availability = await (viewerCheck?.Invoke(attempt.Token) ?? BrdUpdate.CheckAvailability(relay, BrdUpdate.Viewer, attempt.Token)); }
            catch (Exception ex) when (ViewerUpdates.Expected(ex)) { availability = new(BrdUpdateState.CheckFailed); }
            if (!dialog.IsDisposed && dialog.Visible)
            { viewerUpdate.Text = UpdateText(availability); updateViewer.Visible = availability.State == BrdUpdateState.Available; }
        }

        async Task CheckHost()
        {
            if (viewer is null) return;
            BrdHostAbout? info;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(actions.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try { info = await viewer.ReadHostAbout(deadline.Token); }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or System.Net.WebSockets.WebSocketException or
                System.Security.Authentication.AuthenticationException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException or
                OperationCanceledException)
            {
                info = null;
            }
            if (dialog.IsDisposed || !dialog.Visible) return;
            hostVersion.Text = info?.Version ?? "Host version unavailable.";
            hostUpdate.Text = info is null ? "The connected host did not report update status." : UpdateText(info.Updates);
            updateHost.Visible = info is { Updates.State: BrdUpdateState.Available, CanRequestUpdate: true };
            hostUpdateSequence = info?.Updates.Sequence;
        }
    }

    private static string UpdateText(BrdUpdateStatus status) => status.State switch
    {
        BrdUpdateState.Available => $"Update available · signed release {status.Sequence}",
        BrdUpdateState.Current => "Up to date.",
        BrdUpdateState.NotPublished => "No signed update is published on Nest.",
        BrdUpdateState.Disabled => "Run setup or sign in to Nest to enable verified updates.",
        _ => "Could not check for updates."
    };
}
