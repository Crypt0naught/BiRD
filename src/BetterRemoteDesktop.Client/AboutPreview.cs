namespace BetterRemoteDesktop.Client;

internal sealed partial class ConnectionPicker
{
    internal static void RenderAboutPreview(string output)
    {
        Directory.CreateDirectory(output);
        using var picker = new ConnectionPicker(new ConnectionLibrary(Path.Combine(output, "unused-profiles")));
        foreach (float size in new[] { 10f, 15f, 20f })
        {
            picker.Font = new Font("Segoe UI", size);
            Exception? failure = null;
            int copied = 0;
            picker.ShowAbout((dialog, details) =>
            {
                try
                {
                    dialog.PerformLayout();
                    dialog.Refresh();
                    var painted = System.Diagnostics.Stopwatch.StartNew();
                    while (painted.ElapsedMilliseconds < 400) { Application.DoEvents(); Thread.Sleep(10); }
                    var labels = details.Controls.OfType<Label>().ToArray();
                    if (labels.Any(label => label.Bounds.Bottom > details.Height || label.Bounds.Right > details.Width))
                        throw new InvalidOperationException("About text exceeds its layout bounds.");
                    if (labels.Any(label => label.Height < label.GetPreferredSize(new Size(label.Width, 0)).Height))
                        throw new InvalidOperationException("About text is clipped vertically.");
                    var capture = dialog.Controls.OfType<FlowLayoutPanel>().SelectMany(p => p.Controls.OfType<Button>()).Single(b => b.Name == "copyAboutScreenshot");
                    capture.PerformClick();
                    if (copied != 1 || capture.Text != "Screenshot copied") throw new InvalidOperationException("About screenshot action did not render and copy exactly one dialog image.");
                    using var bitmap = new Bitmap(dialog.Width, dialog.Height);
                    dialog.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
                    bitmap.Save(Path.Combine(output, $"about-font-{size:0}.png"));
                }
                catch (Exception ex) { failure = ex; }
            }, copyImage: image =>
            {
                copied++;
                if (image.Width < 300 || image.Height < 200) throw new InvalidOperationException("About screenshot is empty or truncated.");
                image.Save(Path.Combine(output, $"about-copied-font-{size:0}.png"));
            });
            if (failure is not null) throw failure;
        }
        picker.Font = new Font("Segoe UI", 10f);
        using (var remote = new Viewer(new Connection("127.0.0.1", 47990, new string('A', 64), "fixture-only"), "Fixture remote machine", tabbed: true))
        using (var page = new TabPage("Fixture remote machine"))
        {
            remote.TopLevel = false; page.Controls.Add(remote); picker.workspace.TabPages.Add(page); picker.workspace.SelectedTab = page;
            Exception? captureFailure = null;
            picker.ShowAbout((dialog, details) =>
            {
                try
                {
                    var texts = details.Controls.OfType<Label>().Select(l => l.Text).ToArray();
                    if (!texts.Contains("Fixture remote machine") || !texts.Contains("127.0.0.1:47990") || !texts.Contains("Connection route"))
                        throw new InvalidOperationException("Connected About omits its machine, route or saved direct address.");
                    if (texts.Contains("Clock sync") || texts.Contains("Audio delay (ms)") || details.Controls.OfType<NumericUpDown>().Any() ||
                        dialog.Controls.OfType<FlowLayoutPanel>().SelectMany(panel => panel.Controls.OfType<Button>()).Any(button => button.Name == "syncClocks"))
                        throw new InvalidOperationException("Connected About still exposes manual playback timing controls.");
                    dialog.Controls.OfType<FlowLayoutPanel>().SelectMany(p => p.Controls.OfType<Button>()).Single(b => b.Name == "copyAboutScreenshot").PerformClick();
                }
                catch (Exception ex) { captureFailure = ex; }
            }, previewUpdate: false, copyImage: image => image.Save(Path.Combine(output, "about-connected-copied.png")));
            picker.workspace.TabPages.Remove(page);
            if (captureFailure is not null) throw captureFailure;
        }
        int queries = 0;
        BrdUpdateState result = BrdUpdateState.Current;
        bool fail = false;
        Exception? workflowFailure = null;
        picker.ShowAbout((dialog, details) =>
        {
            try
            {
                Button Find(string name) => dialog.Controls.OfType<FlowLayoutPanel>().SelectMany(panel => panel.Controls.OfType<Button>()).Single(button => button.Name == name);
                var check = Find("checkViewerUpdates"); var offer = Find("updateViewer");
                if (queries != 0 || offer.Visible || !check.Enabled || picker.ActiveViewer is not null)
                    throw new InvalidOperationException("Opening viewer-only About must not check, download or offer an update.");
                foreach (var state in new[] { BrdUpdateState.Current, BrdUpdateState.Available, BrdUpdateState.NotPublished, BrdUpdateState.Disabled, BrdUpdateState.CheckFailed, BrdUpdateState.Current })
                {
                    result = state; check.PerformClick(); Application.DoEvents();
                    if (offer.Visible != (state == BrdUpdateState.Available) || !check.Enabled || check.Text != "Check for Update")
                        throw new InvalidOperationException("Check for Update did not present a separate newer-viewer choice: " + state);
                }
                fail = true; check.PerformClick(); Application.DoEvents();
                if (offer.Visible || !check.Enabled || queries != 7)
                    throw new InvalidOperationException("Failed/repeated viewer-only update checks left a stale update offer or disabled button.");
                if (picker.accountMenu.Items.OfType<ToolStripMenuItem>().Any(item => item.Text?.Contains("Check for update", StringComparison.OrdinalIgnoreCase) == true))
                    throw new InvalidOperationException("The redundant Nest update menu item is still present.");
            }
            catch (Exception ex) { workflowFailure = ex; }
        }, token =>
        {
            queries++; token.ThrowIfCancellationRequested();
            return fail ? Task.FromException<BrdUpdateStatus>(new IOException("isolated update fixture failure")) :
                Task.FromResult(new BrdUpdateStatus(result, result == BrdUpdateState.Available ? BrdUpdate.Sequence + 1 : null));
        }, previewUpdate: false);
        if (workflowFailure is not null) throw workflowFailure;
        File.WriteAllText(Path.Combine(output, "about-checks.txt"), "PASS: full versions and update messages at 10, 15, and 20 point fonts.\nPASS: explicit repeated viewer-only checks, separate newer-version offer, current/unpublished/disabled/error states and redundant-menu removal.\n");
        Console.WriteLine("PASS About viewer-only Check for Update, explicit offer, repeated/error checks and no redundant Nest item");
    }
}
