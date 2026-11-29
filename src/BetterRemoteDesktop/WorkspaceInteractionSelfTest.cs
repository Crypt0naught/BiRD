using System.Reflection;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class WorkspaceInteractionSelfTest
{
    internal static void Run(string output)
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Console.WriteLine("Starting isolated workspace checks.");
        Directory.CreateDirectory(output);
        Application.EnableVisualStyles();
        using var form = new Form { ClientSize = new(1000, 650), Location = new(-20000, -20000),
            StartPosition = FormStartPosition.Manual, ShowInTaskbar = false };
        using var workspace = new BirdsEyeWorkspace(new Panel { BackColor = Color.SlateGray },
            _ => Task.FromResult<NestAdminMachine[]>([]), _ => Task.CompletedTask, (_, _) => throw new NotSupportedException());
        form.Controls.Add(workspace); form.Show(); Application.DoEvents();
        var hide = Descendants(workspace).OfType<Button>().Single(b => b.Text == "hide");
        var show = Descendants(workspace).OfType<Button>().Single(b => b.Text == "show");
        Check(hide.Region is null && hide.Cursor == Cursors.SizeWE, "square tab advertises horizontal dragging");
        int start = workspace.Split.SplitterDistance;
        Drag(hide, 90);
        Check(!workspace.Split.Panel1Collapsed && workspace.Split.SplitterDistance > start + 70,
            "dragging the hide tab resizes without collapsing");
        int resized = workspace.Split.SplitterDistance;
        Save("sidebar-expanded.png");
        hide.PerformClick();
        Check(workspace.Split.Panel1Collapsed && show.Visible, "click hides the sidebar and offers show");
        Save("sidebar-collapsed.png");
        show.PerformClick();
        Check(!workspace.Split.Panel1Collapsed && workspace.Split.SplitterDistance == resized,
            "show restores the last dragged width");
        Drag(hide, -2000);
        Check(workspace.Split.SplitterDistance == workspace.Split.Panel1MinSize, "drag clamps at minimum width");
        Drag(hide, 5000);
        Check(workspace.Split.SplitterDistance <= workspace.Split.Width - workspace.Split.Panel2MinSize - workspace.Split.SplitterWidth,
            "drag preserves minimum desktop width");
        hide.PerformClick(); Drag(show, 360);
        Check(!workspace.Split.Panel1Collapsed && hide.Visible && !show.Visible && workspace.Split.SplitterDistance > 300,
            "dragging show opens and resizes the sidebar");
        hide.PerformClick(); show.PerformClick();
        Check(!workspace.Split.Panel1Collapsed, "click still works after either tab was dragged");
        int preferred = workspace.Split.SplitterDistance;
        form.ClientSize = new(350, 650); Application.DoEvents();
        workspace.SetMachineListAvailable(true);
        workspace.ShowMachines(true);
        Check(workspace.Split.Panel1Collapsed && !show.Visible, "Nest refresh and sidebar restore are safe when both panels cannot fit");
        form.ClientSize = new(386, 650); Application.DoEvents();
        Check(!workspace.Split.Panel1Collapsed && workspace.Split.SplitterDistance == workspace.Split.Panel1MinSize,
            "the sidebar opens at the smallest width that fits both panels");
        form.ClientSize = new(1000, 650); Application.DoEvents();
        Check(workspace.Split.SplitterDistance == preferred, "widening after a narrow refresh restores the preferred sidebar width");
        hide.PerformClick();
        form.ClientSize = new(350, 650); Application.DoEvents();
        workspace.SetMachineListAvailable(true);
        form.ClientSize = new(1000, 650); Application.DoEvents();
        Check(workspace.Split.Panel1Collapsed && show.Visible, "a sidebar explicitly hidden before a narrow resize stays hidden");
        workspace.SetMachineListAvailable(false);
        Check(workspace.Split.Panel1Collapsed && !show.Visible, "unavailable machine list has no reveal tab");

        foreach (int id in RemoteCursor.Shapes)
        {
            var cursor = new RemoteCursor(id, -1200, 500);
            string json = JsonSerializer.Serialize(cursor, Wire.Json);
            Check(JsonSerializer.Deserialize<RemoteCursor>(json, Wire.Json) == cursor && !json.Contains("handle", StringComparison.OrdinalIgnoreCase),
                $"cursor {id} round trips without transmitting native handles");
        }
        Check(new RemoteCursor(32644, 0, 0).Local == Cursors.SizeWE && new RemoteCursor(32645, 0, 0).Local == Cursors.SizeNS &&
            new RemoteCursor(32642, 0, 0).Local == Cursors.SizeNWSE && new RemoteCursor(32643, 0, 0).Local == Cursors.SizeNESW,
            "all four resize arrows map to native Viewer cursors");
        Check(new RemoteCursor(-1, 0, 0).Local == Cursors.Default &&
            JsonSerializer.Deserialize<ControlState>("{\"granted\":true,\"waiting\":false}", Wire.Json)?.Cursor is null,
            "unknown cursor and older host replies retain the normal pointer");
        _ = JsonSerializer.Serialize(RemoteCursor.Capture(), Wire.Json);
        using var badges = new Bitmap(260, 92);
        using (var graphics = Graphics.FromImage(badges))
        {
            graphics.Clear(Color.FromArgb(32, 36, 44));
            CodexBadge.Paint(graphics, Color.White, new Rectangle(39, 12, 36, 36));
            CodexBadge.Paint(graphics, Color.White, new Rectangle(169, 12, 36, 36), active: true);
            TextRenderer.DrawText(graphics, "CLI activity", SystemFonts.MessageBoxFont, new Rectangle(0, 61, 130, 26), Color.White, TextFormatFlags.HorizontalCenter);
            TextRenderer.DrawText(graphics, "Active connection", SystemFonts.MessageBoxFont, new Rectangle(130, 61, 130, 26), Color.White, TextFormatFlags.HorizontalCenter);
        }
        badges.Save(Path.Combine(output, "cli-badges.png"));
        Check(badges.GetPixel(166, 30).G > badges.GetPixel(36, 30).G, "only an active connection gets a green badge glow");
        BirdsEyeIndicatorSelfTest.Run(output);
        Console.WriteLine("Workspace interaction self-test passed.");

        void Save(string name)
        {
            using var bitmap = new Bitmap(workspace.Width, workspace.Height);
            workspace.DrawToBitmap(bitmap, new(Point.Empty, bitmap.Size)); bitmap.Save(Path.Combine(output, name));
        }
    }

    private static void Drag(Button tab, int delta)
    {
        Point origin = tab.PointToScreen(new Point(tab.Width / 2, tab.Height / 2));
        Raise("OnMouseDown", origin, MouseButtons.Left);
        Raise("OnMouseMove", origin + new Size(delta, 0), MouseButtons.Left);
        // Button.OnMouseUp generates Click when the release is inside the moved tab.
        Raise("OnMouseUp", origin + new Size(delta, 0), MouseButtons.Left);
        if (tab.Capture) tab.Capture = false;
        Application.DoEvents();
        void Raise(string method, Point screen, MouseButtons buttons)
        {
            var p = tab.PointToClient(screen);
            tab.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(tab, [new MouseEventArgs(buttons, 1, p.X, p.Y, 0)]);
        }
    }

    private static IEnumerable<Control> Descendants(Control parent) =>
        parent.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Descendants(c)));
    private static void Check(bool passed, string message)
    { if (!passed) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
}
