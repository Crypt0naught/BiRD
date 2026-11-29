using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    internal static void RenderMachinePreview(string output)
    {
        Directory.CreateDirectory(output);
        string configPath = Path.Combine(output, "fixture-config.json");
        new EndpointConfig(EndpointConfig.NewKey(), [], [], []).Save(configPath);
        var controller = new ConnectedViewer(Guid.NewGuid().ToString("N"), "build-codex", true, true, "codex", Guid.NewGuid().ToString());
        var reported = new NestHostReport("", "Workstation", "1.0.7", "1.0.7+test-build", ["192.0.2.10"], ["workstation.example.invalid"], controller, [controller]);
        NestEnrollmentInfo[] fixture = [
            new("fixture-workstation", "Workstation", "physical", DateTimeOffset.Now.AddDays(-30), true, true, ["build"], ["tester", "build-codex"], false, true,
                Report: reported, LastCheckIn: DateTimeOffset.UtcNow, IsNest: true, NestVersion: "1.0.7", HostAddress: "192.0.2.10",
                AccessUsers: ["admin", "build-codex", "tester"], RevocableUsers: ["build-codex", "tester"]),
            new("fixture-laptop", "Laptop", "physical", DateTimeOffset.Now.AddDays(-2), true, true, [], ["tester"], false, true, true,
                Report: reported with { Hostname = "Laptop", Controller = new("human", "Tester", true, true), Viewers = [] }, LastCheckIn: DateTimeOffset.UtcNow, HostAddress: "192.0.2.12"),
            new("fixture-vm", "Build VM", "vm", DateTimeOffset.Now, true, true, ["testing"], [], false, true,
                Report: reported with { Hostname = "build-vm", Controller = null, Viewers = [] }, LastCheckIn: DateTimeOffset.UtcNow, HostAddress: "192.0.2.13"),
            new("fixture-legacy", "Older desktop", null, null, false, true, [], [], false, false)];
        using var window = new MonitorWindow(configPath, 1, preview: true) { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new(-20000, -20000) };
        window.machineInventory = fixture;
        window.navigation.Controls.OfType<RadioButton>().Single(b => b.Text == "Enrolled Machines").Checked = true;
        window.DisplayMachines(window.enrolledMachines, fixture);
        window.Show(); Application.DoEvents(); Save(window, "nest-birds-eye.png");
        window.machineFilter.SelectedIndex = 3;
        Check(window.enrolledMachines.Rows.Count == 1, "Codex filter selects only the current controller");
        window.machineFilter.SelectedIndex = 0; window.machineSearch.Text = "Laptop";
        Check(window.enrolledMachines.Rows.Count == 1, "machine search narrows the shared inventory");
        var current = fixture[0];
        string? removedUser = null;
        using var card = new MachineCard(current, () => Task.FromResult(current), _ => Task.FromResult(current), _ => Task.CompletedTask,
            (selectedMachine, username, _) =>
            {
                Check(selectedMachine.Id == current.Id, "machine card uses the selected enrollment for removal");
                removedUser = username;
                current = current with { AccessUsers = ["admin", "tester"], RevocableUsers = ["tester"] };
                return Task.FromResult(true);
            }, () => Task.CompletedTask, _ => Task.FromResult(false))
        { StartPosition = FormStartPosition.Manual, Location = new(-20000, -20000), ShowInTaskbar = false };
        card.Show(); Application.DoEvents(); Save(card, "machine-card-overview.png");
        Check(Descendants(card).OfType<Button>().Any(b => b.Text == "Remove machine…" && b.Visible), "machine card exposes removal");
        Check(Descendants(window).OfType<Button>().Count(b => b.Text == "Remove machine…") == 2, "both enrollment lists expose removal");
        var tabs = Descendants(card).OfType<TabControl>().Single();
        tabs.SelectedIndex = 1; Application.DoEvents(); Save(card, "machine-card-settings.png");
        Check(Descendants(card).OfType<CheckBox>().Any(c => c.Text == "Not For Agentic"), "worker exclusion is a separate checkbox");
        tabs.SelectedIndex = 2; Application.DoEvents(); Save(card, "machine-card-access.png");
        var accessUsers = Descendants(card).OfType<ListBox>().Single();
        var removeAccess = Descendants(card).OfType<Button>().Single(b => b.Text == "Remove access…");
        Check(accessUsers.Items.Count == 3 && !removeAccess.Enabled, "machine card displays the access roster and requires a selection");
        accessUsers.SelectedItem = "admin";
        Check(!removeAccess.Enabled, "machine card prevents removing inherited Admin access");
        accessUsers.SelectedItem = "build-codex";
        Check(removeAccess.Enabled, "an explicit machine grant can be removed from the Access tab");
        removeAccess.PerformClick(); Application.DoEvents();
        Check(removedUser == "build-codex" && accessUsers.Items.Cast<string>().SequenceEqual(new[] { "admin", "tester" }),
            "machine card removes only the selected user and refreshes the roster");
        card.Close();
        window.navigation.Controls.OfType<RadioButton>().Single(b => b.Text == "Downloads").Checked = true;
        var deploymentTab = Descendants(window).OfType<TabPage>().Single(p => p.Text == "Deployment");
        ((TabControl)deploymentTab.Parent!).SelectedTab = deploymentTab; Application.DoEvents();
        Check(Descendants(deploymentTab).OfType<TextBox>().Any(c => c.AccessibleName == "Target administrator password" && c.UseSystemPasswordChar),
            "Deployment tab masks administrator credentials");
        Check(Descendants(deploymentTab).OfType<Button>().Any(b => b.Text == "Push and install Host Only"), "Deployment tab exposes the LAN push action");
        Save(window, "nest-deployment.png");
        window.navigation.Controls.OfType<RadioButton>().Single(b => b.Text == "Enrollment Requests").Checked = true;
        Check(!Descendants(window).OfType<TextBox>().Any(c => c.PlaceholderText == "Approval code"), "enrollment approval has no code-entry field");
        window.Close(); File.Delete(configPath);
        Console.WriteLine("Machine UI preview passed.");

        void Save(Form form, string name)
        { using var bitmap = new Bitmap(form.Width, form.Height); form.DrawToBitmap(bitmap, new(Point.Empty, bitmap.Size)); bitmap.Save(Path.Combine(output, name)); }
        static IEnumerable<Control> Descendants(Control parent) => parent.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Descendants(c)));
        static void Check(bool passed, string message) { if (!passed) throw new Exception(message); Console.WriteLine("PASS " + message); }
    }
}
