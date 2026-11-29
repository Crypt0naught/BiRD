using System.Security.Cryptography;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class AndroidTvStoreSelfTest
{
    internal static AndroidPayload Fixture(string bundled, string version = "0.1.0", int code = 1)
    {
        string file = Path.Combine(bundled, "BiRD-Watcher-TV.apk");
        AndroidUsbSelfTest.CreateApk(file, AndroidPayload.TvPackageName, version, code);
        byte[] bytes = File.ReadAllBytes(file);
        var phone = AndroidPayload.Load(bundled);
        var tv = phone with { Package = AndroidPayload.TvPackageName, Version = version, VersionCode = code, Apk = "BiRD-Watcher-TV.apk",
            Files = [new("BiRD-Watcher-TV.apk", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes))), .. phone.Files.Skip(1)] };
        File.WriteAllBytes(Path.Combine(bundled, AndroidPayload.ManifestName(true)), JsonSerializer.SerializeToUtf8Bytes(tv, Wire.Json));
        return tv;
    }

    internal static async Task Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "brd-tv-store-" + Guid.NewGuid().ToString("N"));
        string bundled = AndroidUsbSelfTest.Fixture(Path.Combine(root, "Android")), state = Path.Combine(root, "State");
        int passed = 0;
        void Check(bool value, string name) { if (!value) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
        async Task Refuses(Action action, string name)
        { try { action(); } catch (IOException) { Check(true, name); return; } await Task.CompletedTask; throw new Exception(name); }
        try
        {
            Fixture(bundled);
            var before = AndroidClientStore.Open(bundled, state);
            string update = Path.Combine(root, "tv-update.apk");
            AndroidUsbSelfTest.CreateApk(update, AndroidPayload.TvPackageName, "0.1.1", 2);
            AndroidClientStore.Publish(update, bundled, state, default, television: true);
            var after = AndroidClientStore.Open(bundled, state);
            Check(after.TvPayload is { VersionCode: 2, Version: "0.1.1" } && before.TvPayload is { VersionCode: 1 },
                "independent TV publication selects the new version while an existing installer keeps its original generation");
            Check(JsonSerializer.Serialize(after.Payload, Wire.Json) == JsonSerializer.Serialize(before.Payload, Wire.Json) &&
                Directory.Exists(Path.Combine(state, "AndroidTvClient")) && !Directory.Exists(Path.Combine(state, "AndroidClient")),
                "TV publication leaves the phone payload and selection untouched");
            string chosenApk = "";
            Task<AndroidAdbResult> Run(string[] args, TimeSpan _, CancellationToken cancellation)
            {
                cancellation.ThrowIfCancellationRequested();
                if (args.Contains("install")) chosenApk = args[^1];
                return Task.FromResult(new AndroidAdbResult(0, args.Contains("features") ? "feature:android.software.leanback" :
                    args.Contains("getprop") ? "35" : args.Contains("install") ? "Success" : "package:com.bird.watcher.tv versionCode:2"));
            }
            var tv = AndroidClientStore.Current(bundled, state, television: true);
            var device = new AndroidUsbDevice("synthetic-tv", 92, "Example_TV", 8, 2, AndroidDeviceKind.Television);
            var installer = new AndroidUsbInstaller(bundled, Run, _ => Task.FromResult(new[] { device }),
                tvClientFolder: tv.Folder, tvPayload: tv.Payload);
            Check((await installer.Install(device, default)).VersionCode == 2 && chosenApk == tv.ApkPath && chosenApk != Path.Combine(bundled, tv.Payload.Apk),
                "TV installation reads the independently published APK rather than the older bundled file");
            string phone = Path.Combine(root, "phone-update.apk");
            AndroidUsbSelfTest.CreateApk(phone, AndroidPayload.PackageName, "0.1.4", 5);
            await Refuses(() => AndroidClientStore.Publish(phone, bundled, state, default, television: true), "phone APK cannot replace the TV package");
            await Refuses(() => AndroidClientStore.Publish(update, bundled, state, default), "TV APK cannot replace the phone package");
            AndroidClientStore.Publish(phone, bundled, state, default);
            Check(AndroidClientStore.Current(bundled, state).Payload.VersionCode == 5 && AndroidClientStore.Current(bundled, state, true).Payload.VersionCode == 2,
                "publishing a phone update leaves the selected TV version untouched");
            AndroidClientStore.Publish(update, bundled, state, default, television: true);
            Check(AndroidClientStore.Current(bundled, state, true).ApkPath == tv.ApkPath, "republishing the same TV APK is idempotent");
            string older = Path.Combine(root, "older.apk");
            AndroidUsbSelfTest.CreateApk(older, AndroidPayload.TvPackageName, "0.1.0", 1);
            await Refuses(() => AndroidClientStore.Publish(older, bundled, state, default, television: true), "TV publication refuses an older version");
            string canceledApk = Path.Combine(root, "canceled.apk");
            AndroidUsbSelfTest.CreateApk(canceledApk, AndroidPayload.TvPackageName, "0.1.2", 3);
            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel(); bool stopped = false;
                try { AndroidClientStore.Publish(canceledApk, bundled, state, canceled.Token, television: true); }
                catch (OperationCanceledException) { stopped = true; }
                Check(stopped && AndroidClientStore.Current(bundled, state, true).Payload.VersionCode == 2,
                    "a canceled TV publication retains the previously selected version");
                Check(!Directory.EnumerateDirectories(Path.Combine(state, "AndroidTvClient", "packages"), "pending-*").Any(),
                    "canceled TV staging removes its incomplete APK and TV manifest generation");
            }
            Fixture(bundled, "0.1.3", 4);
            Check(AndroidClientStore.Current(bundled, state, true).Payload.VersionCode == 4 && AndroidClientStore.Current(bundled, state).Payload.VersionCode == 5,
                "a newer bundled TV APK supersedes an older override without changing the phone selection");
            Console.WriteLine($"Independent TV store tests passed: {passed}.");
        }
        finally
        {
            string resolved = Path.GetFullPath(root);
            if (Path.GetDirectoryName(resolved) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) ||
                !Path.GetFileName(resolved).StartsWith("brd-tv-store-", StringComparison.Ordinal)) throw new IOException("Unexpected fixture path.");
            Directory.Delete(resolved, recursive: true);
        }
    }
}
