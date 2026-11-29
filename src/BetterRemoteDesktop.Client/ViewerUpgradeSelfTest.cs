using System.Security.Cryptography;
using System.Text.Json;

namespace BetterRemoteDesktop.Client;

internal static class ViewerUpgradeSelfTest
{
    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "bird-viewer-upgrade-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "Bundle", "brd-client.exe");
        string installed = Path.Combine(root, "User", "brd-client.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
        try
        {
            // The built PE has version metadata; the obsolete fixture has none.
            File.Copy(typeof(ViewerUpgradeSelfTest).Assembly.Location, source);
            File.WriteAllText(installed, "obsolete viewer fixture");
            var savedRelay = new NestDeploymentSettings("Own Nest", "wss://own.invalid/relay");
            var bundleRelay = new NestDeploymentSettings("Bundle Nest", "wss://bundle.invalid/relay");
            string settings = Path.Combine(Path.GetDirectoryName(installed)!, NestDeploymentSettings.ClientFileName);
            File.WriteAllBytes(settings, JsonSerializer.SerializeToUtf8Bytes(savedRelay, Wire.Json));
            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(source)!, NestDeploymentSettings.ClientFileName),
                JsonSerializer.SerializeToUtf8Bytes(bundleRelay, Wire.Json));
            using (var oldReader = new FileStream(installed, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                Check(ViewerInstall.ReconcileExistingBundle(source, installed) == installed, "existing shortcut target stays stable");
                Check(Hash(source).SequenceEqual(Hash(installed)), "per-user binary receives the bundle update");
                using var reader = new StreamReader(oldReader);
                Check(reader.ReadToEnd() == "obsolete viewer fixture", "already-running image retains its original file until restart");
            }
            Check(NestRelayEntry.ReadDeployment(Path.GetDirectoryName(installed)!)?.Url == savedRelay.Relay,
                "custom deployment relay is preserved");
            byte[] newer = Hash(installed);
            File.WriteAllText(source, "older bundle fixture");
            ViewerInstall.ReconcileExistingBundle(source, installed);
            Check(Hash(installed).SequenceEqual(newer), "older bundle cannot downgrade the user's Viewer");
            File.Delete(installed);
            Check(ViewerInstall.ReconcileExistingBundle(source, installed) == source && !File.Exists(installed),
                "bundle-only installations keep the standard bundle target");
            Console.WriteLine("Passed: existing Viewer target upgrade, running-image replacement, relay preservation and downgrade prevention.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static byte[] Hash(string path) => SHA256.HashData(File.ReadAllBytes(path));
    private static void Check(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
}
