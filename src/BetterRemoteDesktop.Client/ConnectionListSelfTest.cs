using System.Reflection;

namespace BetterRemoteDesktop.Client;

// Public synthetic observations only; no library, clipboard, service or host access.
internal static class ConnectionListSelfTest
{
    private sealed class PreviewWindow : Form
    {
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams { get { var value = base.CreateParams; value.ExStyle |= 0x08000000; return value; } }
    }
    internal static void Run(string output)
    {
        Directory.CreateDirectory(output);
        using var window = new PreviewWindow { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual,
            Location = new(-20000, -20000), ClientSize = new(1710, 600), Font = new Font("Segoe UI", 10) };
        using var list = new ConnectionList(); window.Controls.Add(list);
        var profile = new SavedConnection(Guid.NewGuid(), "Workstation", new Connection("127.0.0.1", 1, "", ""));
        var human = new ConnectedViewer("human", "Alex", true, true);
        var agent = new ConnectedViewer("agent", "Fixture Codex", true, false, "codex", Guid.NewGuid().ToString(), InteractionPlatform: "android");
        var row = list.Rows[list.Rows.Add(profile.Name, "Online via Direct", human.Name, "12 ms", "2")]; row.Tag = profile;
        list.Presence[profile.Id] = new([human, agent], human, new(agent, DateTimeOffset.UtcNow, true, true));
        list.HostVersions[profile.Id] = "1.0.26+fixture-build";
        window.Show(); Application.DoEvents();
        int viewers = 0, settings = 0, opens = 0;
        list.CellContentClick += (_, e) => { if (e.ColumnIndex == ConnectionList.ViewersColumn) viewers++; if (e.ColumnIndex == ConnectionList.SettingsColumn) settings++; };
        list.CellDoubleClick += (_, e) => { if (e.ColumnIndex is not (ConnectionList.ViewersColumn or ConnectionList.SettingsColumn)) opens++; };
        foreach (int width in new[] { 180, 390, 1710, 390 })
        {
            window.ClientSize = new(width, 600); Application.DoEvents(); list.FitColumns();
            Check(list.Compact == (width < 620), $"{width}px saved list selects layout from its own pane");
            if (list.Compact)
            {
                Check(!list.ColumnHeadersVisible && list.CompactCell(0).Width >= 90 && !list.Controls.OfType<HScrollBar>().Any(bar => bar.Visible),
                    $"{width}px saved list keeps a visible name and no horizontal scroll");
                foreach (int column in new[] { ConnectionList.ViewersColumn, ConnectionList.SettingsColumn })
                {
                    var target = list.CompactCell(column); int before = column == ConnectionList.ViewersColumn ? viewers : settings;
                    Check(target.Right <= list.ClientSize.Width && target.Bottom <= row.Height && !target.IntersectsWith(list.CompactCell(0)),
                        $"{width}px saved indicator/settings bounds fit independently of the name");
                    typeof(ConnectionList).GetMethod("OnMouseClick", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(list, [new MouseEventArgs(MouseButtons.Left, 1, target.Left + target.Width / 2, target.Top + target.Height / 2, 0)]);
                    Check((column == ConnectionList.ViewersColumn ? viewers : settings) == before + 1 && opens == 0,
                        $"{width}px saved eye/settings actual clicks activate once without opening a desktop");
                }
                list.CurrentCell = row.Cells[ConnectionList.ViewersColumn];
                var key = new KeyEventArgs(Keys.Space); int beforeViewers = viewers;
                typeof(ConnectionList).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(list, [key]);
                Check(viewers == beforeViewers + 1 && key.Handled && key.SuppressKeyPress && opens == 0,
                    $"{width}px saved eye retains keyboard activation");
            }
            else Check(list.ColumnHeadersVisible && list.Columns[ConnectionList.SettingsColumn].Width == 46,
                "wide saved list retains its aligned columns and settings width");
            using var image = new Bitmap(list.Width, list.Height); list.DrawToBitmap(image, list.ClientRectangle);
            image.Save(Path.Combine(output, $"connections-{width}.png"));
        }
    }
    private static void Check(bool passed, string description)
    { if (!passed) throw new InvalidOperationException(description); Console.WriteLine("PASS " + description); }
}
