using BetterRemoteDesktop;
using System.Text.Json;

namespace BetterRemoteDesktop.Endpoint;

internal static class AndroidUiPreview
{
    internal static void Run(string output)
    {
        Directory.CreateDirectory(output);
        string fixture = AndroidUsbSelfTest.Fixture(Path.Combine(output, "synthetic-android"));
        File.WriteAllBytes(Path.Combine(fixture, "manifest.json"), JsonSerializer.SerializeToUtf8Bytes(
            AndroidPayload.Load(fixture) with { Version = "0.1.4", VersionCode = 5 }, Wire.Json));
        string tvApk = Path.Combine(fixture, "BiRD-Watcher-TV.apk");AndroidUsbSelfTest.CreateApk(tvApk, AndroidPayload.TvPackageName, "0.1.0", 1);
        var phonePayload = AndroidPayload.Load(fixture);
        File.WriteAllBytes(Path.Combine(fixture, "manifest-tv.json"), JsonSerializer.SerializeToUtf8Bytes(phonePayload with {
            Package = AndroidPayload.TvPackageName, Apk = "BiRD-Watcher-TV.apk", Version = "0.1.0", VersionCode = 1,
            Files = [new("BiRD-Watcher-TV.apk", new FileInfo(tvApk).Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(tvApk)))), .. phonePayload.Files.Skip(1)] }, Wire.Json));
        string config = Path.Combine(output, "synthetic-config.json");
        new EndpointConfig(EndpointConfig.NewKey(), [], [], []).Save(config);
        try
        {
            foreach (var size in new[] { new Size(900, 550), new Size(1200, 700) })
            {
                using var nest = new MonitorWindow(config, 1, preview: true) { ClientSize = size, ShowInTaskbar = false,
                    StartPosition = FormStartPosition.Manual, Location = new(-20000, -20000) };
                nest.Show(); Application.DoEvents();
                var button = Descendants(nest).OfType<Button>().Single(c => c.AccessibleName == "Install Android phone or TV client over USB or Wi-Fi");
                var bounds = nest.RectangleToClient(button.RectangleToScreen(button.ClientRectangle));
                if (!button.Visible || bounds.Left > 40 || bounds.Bottom > nest.ClientSize.Height || bounds.Top < nest.ClientSize.Height - 70)
                    throw new Exception("Android action must remain visible at bottom left.");
                Save(nest, Path.Combine(output, "nest-android-" + size.Width + ".png")); nest.Close();
            }
            var installer = new AndroidUsbInstaller(fixture, (args, _, _) => Task.FromResult(new AndroidAdbResult(0, args.Contains("76") ? "feature:android.software.leanback" : "feature:android.hardware.touchscreen")),
                _ => Task.FromResult(new[] { new AndroidUsbDevice("USB-PHONE-ONE", 7, "Example_phone", 8), new AndroidUsbDevice("USB-PHONE-TWO", 8, "Second_phone", 3), new AndroidUsbDevice("192.168.1.30:37002", 76, "Chromecast", 8, 2) }));
            using var dialog = new AndroidInstallWindow(installer, scanOnShow: false, publish: (_, _) => Task.FromResult(installer)) { ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual, Location = new(-20000, -20000) };
            dialog.Show(); Application.DoEvents(); dialog.RefreshDevices().GetAwaiter().GetResult(); Application.DoEvents();
            var select = Descendants(dialog).OfType<ListView>().Single();
            var install = Descendants(dialog).OfType<Button>().Single(c => c.Text == "Install client");
            if (select.Items.Count != 3 || select.SelectedIndices.Count != 0 || install.Enabled) throw new Exception("Multiple devices need explicit selection.");
            select.Items[1].Selected = true; if (install.Enabled) throw new Exception("Unauthorized device cannot install.");
            select.Items[0].Selected = true; if (!install.Enabled) throw new Exception("Authorized selected USB device should install.");
            select.Items[2].Selected = true;
            if (!install.Enabled || install.Text != "Install TV client") throw new Exception("Selected wireless TV needs the TV client.");
            if (!Descendants(dialog).OfType<Button>().Any(b => b.Text == "Connect over network…" && b.Enabled)) throw new Exception("Network setup must be available.");
            Save(dialog, Path.Combine(output, "android-install-dialog.png")); dialog.Close();

            var calls = new List<string>();
            var wirelessInstaller = new AndroidUsbInstaller(fixture, (args, _, _) =>
            {
                calls.Add(args[0]);
                string response = args[0] switch
                {
                    "mdns" => "Example-TV-pairing _adb-tls-pairing._tcp 192.168.1.30:37001\n" +
                        "Example-TV _adb-tls-connect._tcp 192.168.1.30:37002\n" +
                        "Example-phone _adb-tls-connect._tcp 192.168.1.31:37003",
                    "pair" => "Successfully paired to " + args[1] + " [guid=Example-TV]",
                    "connect" => "connected to " + args[1],
                    _ => throw new Exception("Unexpected ADB operation")
                };
                return Task.FromResult(new AndroidAdbResult(0, response));
            }, _ => Task.FromResult(Array.Empty<AndroidUsbDevice>()));
            using var wireless = new AndroidWirelessWindow(wirelessInstaller, scanOnShow: false) {
                StartPosition = FormStartPosition.Manual, Location = new(-20000, -20000) };
            wireless.Show(); Application.DoEvents(); wireless.RefreshTargets().GetAwaiter().GetResult();
            var targets = Descendants(wireless).OfType<ListView>().Single();
            var action = Descendants(wireless).OfType<Button>().Single(b => b.Text == "Connect");
            if (targets.Items.Count != 2 || action.Enabled) throw new Exception("Wireless list requires a target or explicit address.");
            targets.Items[1].Selected = true;
            if (action.Text != "Connect" || !action.Enabled) throw new Exception("A connection-only row requires no pairing code.");
            targets.Items[0].Selected = true;
            if (action.Text != "Pair and connect" || action.Enabled) throw new Exception("A new target requires the pairing code.");
            Save(wireless, Path.Combine(output, "android-wireless-dialog.png"));
            Descendants(wireless).OfType<TextBox>().Single(c => c.AccessibleName == "Six-digit pairing code").Text = "123456";
            if (!action.Enabled) throw new Exception("One action must be available after entering the code.");
            wireless.ConnectSelected().GetAwaiter().GetResult();
            if (wireless.DialogResult != DialogResult.OK || !calls.SequenceEqual(new[] { "mdns", "pair", "mdns", "connect" }))
                throw new Exception("The wireless action must pair and connect without installing.");
            Console.WriteLine("Android UI preview passed: footer placement, device selection, authorization and one-action wireless pairing.");
        }
        finally { File.Delete(config); Directory.Delete(fixture, true); }
    }
    private static IEnumerable<Control> Descendants(Control root) => root.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Descendants(c)));
    private static void Save(Form form, string path) { using var image = new Bitmap(form.Width, form.Height); form.DrawToBitmap(image, new(Point.Empty, image.Size)); image.Save(path); }
}
