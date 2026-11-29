using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class ViewerVersionUiSelfTest
{
    internal static void Run(string output)
    {
        Directory.CreateDirectory(output); int passed = 0;
        void Check(bool valid, string name) { if (!valid) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
        string fullBuild = "1.0.25+" + new string('a', 40);
        var desktop = new ConnectedViewer("desktop", "Tester", true, true, Version: fullBuild);
        var phone = new ConnectedViewer("phone", "Phone user", true, false, Version: "0.1.5");
        var legacy = new ConnectedViewer("legacy", "Older viewer", false, false);
        ViewerPresence current = new([desktop, phone, legacy], desktop);
        foreach (int fontSize in new[] { 10, 15 })
        {
            using var dialog = new ViewerPresenceUi.PresenceDialog(current, () => current, "Example workstation")
            { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new(-20000, -20000), Font = new Font("Segoe UI", fontSize) };
            dialog.Show(); Application.DoEvents();
            Check(dialog.People.Columns[3].Text == "Viewer version", "connected viewers exposes a version column");
            Check(dialog.People.Items[0].SubItems[3].Text == "1.0.25" && dialog.People.Items[1].SubItems[3].Text == "0.1.5", "each row shows its own reported version");
            Check(dialog.People.Items[0].ToolTipText.Contains(fullBuild), "full Windows build remains available in the tooltip");
            Check(dialog.People.Items[2].SubItems[3].Text == "Not reported", "legacy viewers remain explicit without borrowing the host version");
            using var image = new Bitmap(dialog.Width, dialog.Height); dialog.DrawToBitmap(image, new(Point.Empty, image.Size)); image.Save(Path.Combine(output, $"connected-viewer-versions-{fontSize}.png"));
            current = current with { Viewers = [desktop with { Version = "1.0.26" }, phone, legacy] };
            dialog.RefreshViewers(); Check(dialog.People.Items[0].SubItems[3].Text == "1.0.26", "open dialog refreshes updated viewer versions");
            current = new([desktop, phone, legacy], desktop); dialog.Close();
        }
        foreach (string invalid in new[] { new string('x', 129), "1.0\nother", "1.0\u202eother" })
        {
            var bad = new ViewerPresence([desktop with { Version = invalid }], null);
            try { ViewerPresence.Read(JsonSerializer.SerializeToElement(new { presence = bad }, Wire.Json)); }
            catch (InvalidDataException) { Check(true, "invalid version metadata is rejected"); continue; }
            throw new Exception("Invalid version metadata accepted.");
        }
        Check(ViewerPresence.Read(JsonSerializer.SerializeToElement(new { presence = new ViewerPresence([legacy], null) }, Wire.Json))?.Viewers[0].Version is null,
            "legacy presence without a version remains compatible");
        Console.WriteLine($"Viewer version UI checks passed: {passed}.");
    }
}
