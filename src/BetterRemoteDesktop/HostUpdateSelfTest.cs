using System.ComponentModel;
using System.Reflection;

namespace BetterRemoteDesktop;

internal static class HostUpdateSelfTest
{
    internal static void Run()
    {
        int checks = 0;
        void Check(bool value, string name)
        { if (!value) throw new InvalidOperationException(name); checks++; Console.WriteLine("PASS " + name); }
        var available = new BrdHostAbout("1.0.27+fixture", new(BrdUpdateState.Available, 1_000_000_280_000), true);
        Check(HostUpdateDialog.CanInstall(available, true), "an available signed update and controller permit the explicit update action");
        Check(!HostUpdateDialog.CanInstall(available, false), "view-only access cannot request a host restart");
        Check(!HostUpdateDialog.CanInstall(available with { CanRequestUpdate = false }, true), "legacy hosts without a service updater cannot be updated");
        foreach (var state in new[] { BrdUpdateState.Current, BrdUpdateState.NotPublished, BrdUpdateState.Disabled, BrdUpdateState.CheckFailed })
            Check(!HostUpdateDialog.CanInstall(available with { Updates = new(state) }, true), "non-available state cannot install: " + state);
        Check(HostUpdateDialog.CanInstall(null, true) && HostUpdateDialog.CanInstall(available with { Version = "Unknown", CanRequestUpdate = false }, true),
            "an authenticated controller can explicitly attempt to upgrade an unknown older host");
        Check(!HostUpdateDialog.CanInstall(null, false), "unknown version does not bypass control authorization");
        Check(HostUpdateDialog.CanInstall(available with { Updates = new(BrdUpdateState.NotChecked) }, true), "an unreported update state permits an explicit signed upgrade attempt");
        Check(HostUpdateDialog.Description(available).Contains("signed") && HostUpdateDialog.Description(available with { Updates = new(BrdUpdateState.Current) }).Contains("up to date"),
            "availability and current version have distinct user-facing results");
        Check(HostUpdateDialog.Expected(new System.Net.Sockets.SocketException(11001)) &&
            HostUpdateDialog.Expected(new System.Net.WebSockets.WebSocketException("dropped")) &&
            HostUpdateDialog.Expected(new System.Net.Http.HttpRequestException("offline")),
            "host update dialog handles transient DNS/socket/WebSocket/HTTP failures without crashing");
        var inventory = new NestAdminMachine[]
        {
            new("allowed", "Fixture", true, true, false, null, null, true),
            new("offline", "Offline", true, false, false, null, null, true),
            new("blocked", "Blocked", false, false, false, null, null, true)
        };
        int calls = 0, restartCalls = 0; string? selected = null, restarted = null;
        using var form = new Form { ClientSize = new(800, 500), StartPosition = FormStartPosition.Manual,
            Location = new(-20000, -20000), ShowInTaskbar = false };
        using var panel = new BirdsEyePanel(_ => Task.FromResult(inventory), _ => throw new InvalidOperationException("Unexpected desktop action"),
            _ => throw new InvalidOperationException("Unexpected chat action"), configureHostUpdates: host =>
            { calls++; selected = host.Id; return Task.CompletedTask; }, restartHost: host =>
            { restartCalls++; restarted = host.Id; return Task.CompletedTask; }) { Dock = DockStyle.Fill };
        form.Controls.Add(panel); form.Show(); Application.DoEvents();
        var grid = Descendants(panel).OfType<DataGridView>().Single();
        var menu = grid.ContextMenuStrip!;
        var item = menu.Items.OfType<ToolStripMenuItem>().Single(value => value.Text == "Host updates…");
        var restartItem = menu.Items.OfType<ToolStripMenuItem>().Single(value => value.Text == "Restart Host");
        grid.CurrentCell = grid.Rows[0].Cells[1];
        var opening = new CancelEventArgs(); Raise(menu, "OnOpening", opening);
        Check(!opening.Cancel && item.Enabled && restartItem.Enabled, "machine settings exposes host updates and Restart Host for online machines");
        item.PerformClick(); Check(calls == 1 && selected == "allowed", "the update menu targets the selected machine");
        restartItem.PerformClick(); Check(restartCalls == 1 && restarted == "allowed", "Restart Host targets the selected online machine");
        grid.CurrentCell = grid.Rows[1].Cells[1]; opening = new(); Raise(menu, "OnOpening", opening);
        Check(!opening.Cancel && item.Enabled && !restartItem.Enabled, "Restart Host is disabled for offline machines");
        restartItem.PerformClick(); Check(restartCalls == 1, "clicking disabled Restart Host on an offline machine does not invoke restart");
        grid.CurrentCell = grid.Rows[2].Cells[1]; opening = new(); Raise(menu, "OnOpening", opening);
        item.PerformClick(); restartItem.PerformClick(); Check(opening.Cancel && !item.Enabled && !restartItem.Enabled && calls == 1 && restartCalls == 1, "blocked machines cannot invoke host maintenance or restart");
        using var viewer = new Viewer(new("127.0.0.1", 1, new string('A', 64), "fixture-only"), "Fixture", tabbed: true);
        using var dialog = new HostUpdateDialog(viewer) { StartPosition = FormStartPosition.Manual,
            Location = new(-20000, -20000), ShowInTaskbar = false };
        dialog.Show(); Application.DoEvents();
        var buttons = Descendants(dialog).OfType<Button>().ToArray();
        Check(buttons.Single(value => value.Text == "Check for update").Enabled && !buttons.Single(value => value.Text == "Upgrade host").Enabled,
            "an unconnected host can be checked again but cannot be updated");
        Check(Descendants(dialog).OfType<Label>().Any(label => label.Text.Contains("Waiting for the host connection")),
            "a connection still opening reports unknown version instead of reusing inventory metadata");
        dialog.Close(); Application.DoEvents();
        Console.WriteLine($"Host update settings tests passed: {checks}. Offscreen UI only; no host connection, restart or input.");
    }
    private static IEnumerable<Control> Descendants(Control control) => control.Controls.Cast<Control>().SelectMany(child => new[] { child }.Concat(Descendants(child)));
    private static void Raise(object target, string name, object arg) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, [arg]);
}
