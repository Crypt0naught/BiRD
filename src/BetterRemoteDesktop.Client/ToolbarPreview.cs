using System.Diagnostics;
using System.Reflection;

namespace BetterRemoteDesktop.Client;

internal sealed partial class ConnectionPicker
{
    // Offline fixture: the Viewer is never shown, so it never connects to a host.
    internal static void RenderToolbarPreview(string output)
    {
        Directory.CreateDirectory(output);
        using var comparison = new Bitmap(1640, 204);
        using var comparisonGraphics = Graphics.FromImage(comparison);
        comparisonGraphics.Clear(AppAppearance.Background);
        using var headingFont = new Font("Segoe UI", 15, FontStyle.Bold);
        using var captionFont = new Font("Segoe UI", 10);
        using var textBrush = new SolidBrush(AppAppearance.Text);
        using var mutedBrush = new SolidBrush(AppAppearance.Muted);
        using var window = new PreviewWindow
        {
            ShowInTaskbar = false, StartPosition = FormStartPosition.Manual,
            Location = new Point(-20000, -20000), ClientSize = new Size(1100, 260),
            BackColor = AppAppearance.Background
        };
        using var viewer = new Viewer(new Connection("127.0.0.1", 1, "", ""), "Workstation", tabbed: true);
        viewer.ClientSize = window.ClientSize;
        var toolbar = viewer.FloatingToolbar;
        var handle = (Button)typeof(Viewer).GetField("toolbarTab", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer)!;
        window.Controls.Add(toolbar);
        window.Controls.Add(handle);
        using var normal = new ToolStrip { Dock = DockStyle.Top, ImageScalingSize = new Size(38, 38), Padding = new Padding(4, 2, 2, 2), GripStyle = ToolStripGripStyle.Hidden };
        AppAppearance.StyleStrip(normal);
        window.Controls.Add(normal);
        viewer.PlaceSessionTools(normal);
        AddTabs(normal, false);
        // Enable the offline controls solely to inspect their artwork.
        foreach (ToolStripItem item in normal.Items) item.Enabled = true;
        window.Show();
        Pump(50);
        Check(!normal.Items.Cast<ToolStripItem>().Any(item => item.Text is "Next monitor" or "Hide toolbar"), "Deprecated actions absent");
        Check(normal.Items.Cast<ToolStripItem>().Where(item => item.Available && item is ToolStripButton or ToolStripDropDownButton)
            .Where(item => item is not FileTabButton).All(item => item.Width == item.Height), "Normal toolbar controls are square");
        Save("toolbar-normal.png");
        Compare(normal, 24, "Regular toolbar", "Speedometer opens live connection information.");
        Exception? dialogFailure = null;
        int dialogSamples = 0;
        using (var dialogTimer = new System.Windows.Forms.Timer { Interval = 650 })
        {
            dialogTimer.Tick += (_, _) =>
            {
                var dialog = Application.OpenForms.Cast<Form>().FirstOrDefault(form => form.Text.StartsWith("Connection information ·", StringComparison.Ordinal));
                if (dialog is null) return;
                try
                {
                    if (++dialogSamples == 1)
                    {
                        var setRoute = typeof(Viewer).GetMethod("SetNetworkStatus", BindingFlags.Instance | BindingFlags.NonPublic)!;
                        setRoute.Invoke(viewer, [Enum.Parse(setRoute.GetParameters()[0].ParameterType, "NetworkDirect"), "Direct · live fixture"]);
                        return;
                    }
                    var panel = dialog.Controls.OfType<Panel>().Single(item => item.Controls.OfType<TableLayoutPanel>().Any());
                    var details = panel.Controls.OfType<TableLayoutPanel>().Single();
                    var labels = details.Controls.OfType<Label>().ToArray();
                    Check(labels.Any(label => label.Text == "Direct · live fixture"), "Connection dialog refreshes while open");
                    Check(labels.All(label => label.Height >= label.GetPreferredSize(new Size(label.Width, 0)).Height), "Connection information wraps without vertical clipping");
                    using var bitmap = new Bitmap(dialog.Width, dialog.Height);
                    dialog.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
                    bitmap.Save(Path.Combine(output, "connection-information.png"));
                }
                catch (Exception ex) { dialogFailure = ex; }
                dialog.Close(); dialogTimer.Stop();
            };
            dialogTimer.Start();
            normal.Items.OfType<ToolStripButton>().Single(item => item.AccessibleName == "Connection information").PerformClick();
        }
        if (dialogFailure is not null) throw dialogFailure;
        var codex = new ConnectedViewer("fixture", "Agent fixture", false, true, "codex");
        typeof(Viewer).GetMethod("ShowPresence", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(viewer, [new ViewerPresence([codex], codex), null]);
        Pump(20);
        Save("toolbar-codex.png");
        typeof(Viewer).GetMethod("ShowPresence", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(viewer, [null, null]);
        ClearTabs(normal);
        viewer.PlaceSessionTools(null);
        normal.Visible = false;
        viewer.SetWorkspaceFullScreen(true);
        AddTabs(toolbar, true);
        viewer.LayoutSessionToolbar();
        Pump(250);
        Check(toolbar.Top == 0 && handle.Top == toolbar.Bottom, "Expanded toolbar and attached tab");
        Check(toolbar.Height <= 46 * window.DeviceDpi / 96, "Fullscreen row matches normal button sizing");
        Save("toolbar-fullscreen.png");
        Compare(toolbar, 844, "Fullscreen toolbar", "Same button size. Existing controls and hover reveal retained.");
        using (var handleImage = new Bitmap(handle.Width, handle.Height))
        {
            handle.DrawToBitmap(handleImage, new Rectangle(Point.Empty, handleImage.Size));
            comparisonGraphics.DrawImageUnscaled(handleImage, 844 + (760 - handle.Width) / 2, 76 + toolbar.Height);
        }
        comparison.Save(Path.Combine(output, "toolbar-comparison.png"));
        Pump(1100);
        Check(toolbar.Bottom == 0 && handle.Top == 0, "Auto-hide leaves only the tab onscreen");
        typeof(Control).GetMethod("OnMouseEnter", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(handle, [EventArgs.Empty]);
        if (SystemInformation.IsMenuAnimationEnabled)
        {
            Pump(50);
            Check(toolbar.Top < 0 && toolbar.Bottom > 0 && handle.Top == toolbar.Bottom, "Hover slides toolbar and tab together");
        }
        Pump(200);
        Check(toolbar.Top == 0, "Hover fully reveals toolbar");
        viewer.ClientSize = new Size(420, 260);
        viewer.LayoutSessionToolbar();
        Pump(30);
        Check(toolbar.Width <= 420 && toolbar.Items.Cast<ToolStripItem>().Where(item => item.Available)
            .All(item => item.Bounds.Right <= toolbar.Width && item.Bounds.Bottom <= toolbar.Height), "Narrow fullscreen wraps without clipping");
        Save("toolbar-narrow.png");
        ClearTabs(toolbar);
        viewer.Controls.Add(toolbar);
        viewer.Controls.Add(handle);
        viewer.SetWorkspaceFullScreen(false);
        viewer.PlaceSessionTools(normal);
        normal.Visible = true;
        Pump(50);
        Check(!handle.Visible && normal.Visible && normal.Items.Count > 0, "Windowed toolbar restored");
        File.WriteAllText(Path.Combine(output, "toolbar-checks.txt"), "PASS: toolbar layout, attached slide, hover reveal, automatic hide, narrow wrapping and windowed restoration.\n");

        void Save(string name)
        {
            using var bitmap = new Bitmap(window.ClientSize.Width, window.ClientSize.Height);
            window.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
            bitmap.Save(Path.Combine(output, name));
        }
        void Compare(ToolStrip strip, int x, string title, string caption)
        {
            comparisonGraphics.DrawString(title, headingFont, textBrush, x, 20);
            using var snapshot = new Bitmap(strip.Width, strip.Height);
            strip.DrawToBitmap(snapshot, new Rectangle(Point.Empty, snapshot.Size));
            int width = Math.Min(772, snapshot.Width);
            comparisonGraphics.DrawImage(snapshot, new Rectangle(x, 76, width, snapshot.Height),
                new Rectangle(0, 0, width, snapshot.Height), GraphicsUnit.Pixel);
            comparisonGraphics.DrawString(caption, captionFont, mutedBrush, x, 162);
        }
        void AddTabs(ToolStrip strip, bool large)
        {
            strip.Items.Add(new FileTabButton("Workstation", viewer, large) { Checked = true });
            strip.Items.Add(new FileTabButton("Laptop", viewer, large));
            strip.Items.Add(new FileTabButton("+", null, large));
        }
        static void ClearTabs(ToolStrip strip)
        {
            foreach (var tab in strip.Items.OfType<FileTabButton>().ToArray()) tab.Dispose();
        }
        static void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(description);
        }
        static void Pump(int milliseconds)
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.ElapsedMilliseconds < milliseconds) { Application.DoEvents(); Thread.Sleep(5); }
        }
    }
}
