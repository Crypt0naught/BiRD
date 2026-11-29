using System.ComponentModel;
using System.Reflection;

namespace BetterRemoteDesktop;

internal static class BirdsEyeRoutingSelfTest
{
    internal static void Run(string output)
    {
        Directory.CreateDirectory(output); Application.EnableVisualStyles();
        var endpoint = new Connection("127.0.0.1", 47990, new string('A', 64), "fixture-private-token")
        { Route = "cloud", Cloud = [new("Fixture", "ws://127.0.0.1:1/relay", "fixture", "fixture-private-key")] };
        var profile = new NestProfile(Guid.NewGuid(), "Unassigned machine", endpoint, 7, true, "Physical");
        using (var dialog = new ConnectionRoutingDialog(profile.Name, endpoint.Host, endpoint.Port, endpoint.Route))
        {
            dialog.StartPosition = FormStartPosition.Manual; dialog.Location = new(-20000, -20000); dialog.ShowInTaskbar = false;
            dialog.Show(); Application.DoEvents();
            var target = Descendants(dialog).OfType<TextBox>().Single();
            Check(target.ReadOnly && target.Text == "127.0.0.1:47990", "saved target is visible and read-only");
            var text = string.Join(" ", Descendants(dialog).Select(c => c.Text));
            Check(text.Contains("loopback") && text.Contains("close and reopen") && !text.Contains(endpoint.Token) &&
                !text.Contains(endpoint.Fingerprint) && !text.Contains(endpoint.Cloud[0].Key), "dialog explains loopback and deferred application without exposing credentials or full pairing");
            var route = Descendants(dialog).OfType<ComboBox>().Single(); route.SelectedIndex = 1;
            ((Button)dialog.AcceptButton!).PerformClick();
            Check(dialog.DialogResult == DialogResult.OK && dialog.Route == "local-first" && profile.Endpoint == endpoint,
                "Save returns only the chosen route and leaves the original connection unchanged");
        }
        using (var dialog = new ConnectionRoutingDialog(profile.Name, endpoint.Host, endpoint.Port, endpoint.Route))
        {
            dialog.StartPosition = FormStartPosition.Manual; dialog.Location = new(-20000, -20000); dialog.ShowInTaskbar = false;
            dialog.Show(); Application.DoEvents();
            ((Button)dialog.CancelButton!).PerformClick();
            Check(dialog.DialogResult == DialogResult.Cancel && profile.Endpoint.Route == "cloud", "Cancel leaves the original profile unchanged");
        }
        using (var dialog = new ConnectionRoutingDialog(profile.Name, "192.0.2.10", endpoint.Port, "local-first"))
        {
            dialog.StartPosition = FormStartPosition.Manual; dialog.Location = new(-20000, -20000); dialog.ShowInTaskbar = false;
            dialog.Show(); Application.DoEvents();
            Check(Descendants(dialog).OfType<Label>().Any(l => l.Text.Contains("reachable")) &&
                Descendants(dialog).OfType<ComboBox>().Single().SelectedIndex == 1, "non-loopback targets explain reachability and show their current route");
            using var image = new Bitmap(dialog.Width, dialog.Height); dialog.DrawToBitmap(image, new(Point.Empty, image.Size));
            image.Save(Path.Combine(output, "connection-routing.png"));
        }
        using (var dialog = new ConnectionRoutingDialog(profile.Name, endpoint.Host, endpoint.Port, "cloud", hasCloud: false))
        {
            dialog.StartPosition = FormStartPosition.Manual; dialog.Location = new(-20000, -20000); dialog.ShowInTaskbar = false;
            dialog.Show(); Application.DoEvents();
            ((Button)dialog.AcceptButton!).PerformClick();
            Check(dialog.DialogResult != DialogResult.OK, "a missing relay cannot silently save an unusable Cloud route");
        }

        var inventory = new NestAdminMachine[] { new("offline", "Offline unassigned machine", true, false, false, null, null, false),
            new("online", "Online unassigned machine", true, true, false, null, null, false),
            new("blocked", "Blocked machine", false, false, false, null, null, false) };
        int routed = 0, connected = 0; string? targetId = null;
        using var form = new Form { ClientSize = new(1000, 600), StartPosition = FormStartPosition.Manual,
            Location = new(-20000, -20000), ShowInTaskbar = false };
        using var workspace = new BirdsEyeWorkspace(new Panel(), _ => Task.FromResult(inventory),
            _ => { connected++; return Task.CompletedTask; }, (_, _) => throw new NotSupportedException(),
            host => { routed++; targetId = host.Id; return Task.CompletedTask; });
        form.Controls.Add(workspace); form.Show(); Application.DoEvents();
        var grid = Descendants(workspace.Machines).OfType<DataGridView>().Single();
        var menu = grid.ContextMenuStrip!; var item = menu.Items.OfType<ToolStripMenuItem>().Single();
        Check(item.Text == "Connection routing…", "shared workspace supplies routing for inventory rows without personal assignment");
        RightClick(0);
        var opening = new CancelEventArgs(); Raise(menu, "OnOpening", opening);
        Check(!opening.Cancel && item.Enabled && Equals(grid.CurrentRow?.Tag, inventory[0]) && connected == 0,
            "right-click selects an offline allowed machine without opening its desktop");
        item.PerformClick(); Check(routed == 1 && targetId == "offline", "offline routing invokes the host callback");
        bool keyboardMenu = false;
        menu.Opening += (_, e) => { keyboardMenu = true; e.Cancel = true; }; // No native popup on the physical desktop.
        grid.CurrentCell = grid.Rows[1].Cells[1];
        var key = new KeyEventArgs(Keys.Shift | Keys.F10); Raise(grid, "OnKeyDown", key);
        Check(key.Handled && key.SuppressKeyPress && keyboardMenu && item.Enabled, "Shift+F10 opens the selected machine's routing menu");
        item.PerformClick(); Check(routed == 2 && targetId == "online" && connected == 0, "keyboard routing does not send a desktop-connect action");
        RightClick(2); opening = new(); Raise(menu, "OnOpening", opening);
        Check(opening.Cancel && !item.Enabled, "blocked machines cannot configure a connection");
        using var legacy = new BirdsEyePanel(_ => Task.FromResult(inventory), _ => Task.CompletedTask, _ => Task.CompletedTask);
        Check(Descendants(legacy).OfType<DataGridView>().Single().ContextMenuStrip is null, "hosts without a routing callback keep the optional feature unavailable");
        Console.WriteLine("Bird's Eye routing UI checks passed.");

        void RightClick(int row)
        {
            var mouse = new MouseEventArgs(MouseButtons.Right, 1, 5, 5, 0);
            var cell = new DataGridViewCellMouseEventArgs(1, row, 5, 5, mouse);
            Raise(grid, "OnCellMouseDown", cell); Raise(grid, "OnCellMouseClick", cell);
        }
    }
    private static void Raise(object control, string method, object args) =>
        control.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic, null, [args.GetType()], null)!.Invoke(control, [args]);
    private static IEnumerable<Control> Descendants(Control control) =>
        control.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Descendants(c)));
    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
}
