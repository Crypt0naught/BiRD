using System.Security.Cryptography;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class AndroidUsbSelfTest
{
    internal static string Fixture(string root)
    {
        Directory.CreateDirectory(root);
        var pins = AndroidPayload.Required.Select(name =>
        {
            byte[] bytes = Encoding.UTF8.GetBytes("synthetic installer fixture " + name);
            File.WriteAllBytes(Path.Combine(root, name), bytes);
            return new AndroidPayloadFile(name, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
        }).ToArray();
        File.WriteAllBytes(Path.Combine(root, "manifest.json"), JsonSerializer.SerializeToUtf8Bytes(
            new AndroidPayload(1, AndroidPayload.PackageName, "0.1.3", 4, 29, "BiRD-Watcher.apk", true, pins), Wire.Json));
        return root;
    }

    internal static async Task Run(string? actualApk = null)
    {
        string root = Fixture(Path.Combine(Path.GetTempPath(), "brd-android-test-" + Guid.NewGuid().ToString("N")));
        int passed = 0;
        void Check(bool value, string name) { if (!value) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
        async Task Refuses(Func<Task> action, string name)
        { try { await action(); } catch (Exception ex) when (ex is IOException or ArgumentException or OperationCanceledException) { Check(true, name); return; } throw new Exception(name); }
        try
        {
            byte[] Row(string serial, int type, int state, int id)
            {
                var result = new List<byte>();
                void Number(int field, int value) { result.Add((byte)(field << 3)); result.Add((byte)value); }
                void Text(int field, string value) { var bytes = Encoding.UTF8.GetBytes(value); result.Add((byte)((field << 3) | 2)); result.Add((byte)bytes.Length); result.AddRange(bytes); }
                Text(1, serial); Number(2, state); Text(5, "Test_phone"); Number(7, type); Number(10, id);
                return [10, (byte)result.Count, .. result];
            }
            var selected = new AndroidUsbDevice("USB-ONE", 7, "Test_phone", 8);
            var parsed = AndroidUsbInstaller.ParseDevices([.. Row("USB-ONE", 1, 8, 7), .. Row("USB-TWO", 1, 3, 8), .. Row("network-peer", 2, 8, 9), .. Row("emulator-peer", 2, 8, 10)]);
            Check(parsed.Length == 3 && parsed[0].Ready && !parsed[1].Ready && parsed[2].ConnectionType == 2, "typed inventory retains USB and network devices and excludes emulator transports");
            Check(parsed[0].TransportId == 7 && parsed[0].Serial == selected.Serial, "selected device has exact transport and serial identity");
            foreach (var malformed in new[] { new byte[] { 10, 6, 10 }, new byte[] { 0 }, new byte[] { 10, 2, 16, 255 }, new byte[] { 10, 2, 11, 0 } })
                await Refuses(() => { AndroidUsbInstaller.ParseDevices(malformed); return Task.CompletedTask; }, "malformed bounded inventory rejected");
            await Refuses(() => { AndroidUsbInstaller.ParseDevices([.. Row("USB-ONE", 1, 8, 7), .. Row("USB-TWO", 1, 8, 7)]); return Task.CompletedTask; }, "duplicate transport identity rejected");
            await Refuses(() => { AndroidUsbInstaller.ParseDevices([.. Row("USB-ONE", 1, 8, 7), .. Row("USB-ONE", 1, 8, 8)]); return Task.CompletedTask; }, "duplicate USB serial rejected");
            Check(AndroidUsbInstaller.ParseDevices([]).Length == 0, "empty USB snapshot is valid");
            Check(AndroidUsbInstaller.ParseDevices([.. Row("network-peer", 2, 8, 7)])[0].ConnectionType == 2, "network transports retain their explicit connection type");

            var calls = new List<string[]>(); AndroidUsbDevice[] present = [selected];
            string sdk = "35", installedOutput = "Success", verifyOutput = "package:com.bird.watcher versionCode:4"; int installExit = 0;
            var helper = new AndroidUsbInstaller(root, (args, timeout, cancellation) =>
            {
                cancellation.ThrowIfCancellationRequested(); calls.Add(args);
                return Task.FromResult(args[0] == "start-server" ? new AndroidAdbResult(0, "") : args.Contains("features") ? new(0, "feature:android.hardware.touchscreen\nfeature:android.hardware.telephony") : args.Contains("getprop") ? new(0, sdk) :
                    args.Contains("install") ? new(installExit, installedOutput) : new(0, verifyOutput));
            }, cancellation => { cancellation.ThrowIfCancellationRequested(); return Task.FromResult(present); });
            Check((await helper.Discover(default)).Single().Kind == AndroidDeviceKind.PhoneTablet && calls.Count == 2 && calls[0].SequenceEqual(new[] { "start-server" }), "discovery only reads device features and does not install or change a device");
            calls.Clear(); await helper.Install(selected, default);
            Check(calls.Count == 4 && calls.All(a => a[0] == "-t" && a[1] == "7"), "all device operations target only the chosen transport");
            Check(calls[2].SequenceEqual(new[] { "-t", "7", "install", "-r", "--no-streaming", Path.Combine(root, "BiRD-Watcher.apk") }), "update preserves data without downgrade, permission grants, uninstall or launch");
            Check(calls[3].Contains("--show-versioncode"), "success requires installed package and exact version verification");
            calls.Clear(); present = [];
            await Refuses(() => helper.Install(selected, default), "unplugged device rejected before installation");
            Check(calls.Count == 0, "missing device causes no fallback to another target");
            present = [selected with { Serial = "REPLACEMENT" }];
            await Refuses(() => helper.Install(selected, default), "reused transport with another serial rejected");
            present = [selected with { State = 3 }];
            await Refuses(() => helper.Install(selected, default), "unauthorized device never receives install");
            present = [selected]; sdk = "28";
            await Refuses(() => helper.Install(selected, default), "unsupported Android version rejected before writing");
            Check(!calls.Any(a => a.Contains("install")), "unsupported device remains unchanged");
            sdk = "invalid"; await Refuses(() => helper.Install(selected, default), "unknown Android version fails closed");
            sdk = "35"; installExit = 1; installedOutput = "Failure [INSTALL_FAILED_UPDATE_INCOMPATIBLE]"; calls.Clear();
            await Refuses(() => helper.Install(selected, default), "different signing key reported without data removal");
            Check(calls.Count == 3 && !calls.Any(a => a.Contains("uninstall")), "failed installation is never retried as uninstall");
            Check(AndroidUsbInstaller.InstallError(installedOutput).Contains("retained"), "signature error explains retained app data");
            Check(AndroidUsbInstaller.InstallError("INSTALL_FAILED_VERSION_DOWNGRADE").Contains("not downgraded"), "newer installed client is preserved");
            installExit = 0; installedOutput = "not installed";
            await Refuses(() => helper.Install(selected, default), "exit zero alone does not claim successful installation");
            installedOutput = "Success"; verifyOutput = "package:com.bird.watcher versionCode:3";
            await Refuses(() => helper.Install(selected, default), "wrong installed version cannot claim success");
            using var canceled = new CancellationTokenSource(); canceled.Cancel(); calls.Clear();
            await Refuses(() => helper.Install(selected, canceled.Token), "cancellation prevents new device operations");
            Check(calls.Count == 0, "canceled install does not send commands");
            File.AppendAllText(Path.Combine(root, "BiRD-Watcher.apk"), "tampered");
            await Refuses(() => helper.Discover(default), "modified APK rejected before starting tools");
            Check(calls.Count == 0, "payload failure does not invoke adb");
            Fixture(root);
            await AndroidWirelessSelfTest.Run(Path.Combine(root, "wireless"));
            var manifest = AndroidPayload.Load(root);
            File.WriteAllBytes(Path.Combine(root, "manifest.json"), JsonSerializer.SerializeToUtf8Bytes(manifest with { Files = [.. manifest.Files.Skip(1), manifest.Files[1]] }, Wire.Json));
            await Refuses(() => { AndroidPayload.Load(root); return Task.CompletedTask; }, "manifest cannot omit a file using duplicate names");
            Fixture(root);
            string state = Path.Combine(root, "state"), nextApk = Path.Combine(root, "next.apk");
            CreateApk(nextApk, "com.bird.watcher", "0.1.4", 5);
            using (var file = File.OpenRead(nextApk)) Check(AndroidApkInfo.Read(file) == new AndroidApkInfo("com.bird.watcher", "0.1.4", 5, 29), "APK's actual binary manifest supplies package, version and Android minimum");
            var inFlight = AndroidClientStore.Open(root, state);
            AndroidClientStore.Publish(nextApk, root, state, default);
            var next = AndroidClientStore.Open(root, state);
            Check(next.Payload.VersionCode == 5 && next.Payload.Version == "0.1.4", "separate APK publication becomes current without changing or restarting Nest");
            Check(inFlight.Payload.VersionCode == 4 && AndroidPayload.Load(root).VersionCode == 4, "an existing installation and bundled client retain their original generation");
            string pointer = File.ReadAllText(Path.Combine(state, "AndroidClient", "current.txt"));
            Check(!File.Exists(Path.Combine(state, "AndroidClient", "packages", pointer, "adb.exe")), "APK publication cannot replace bundled ADB executables");
            AndroidClientStore.Publish(nextApk, root, state, default);
            Check(File.ReadAllText(Path.Combine(state, "AndroidClient", "current.txt")) == pointer, "republishing identical APK is idempotent");
            CreateApk(nextApk, "com.bird.watcher", "0.1.3", 4);
            await Refuses(() => { AndroidClientStore.Publish(nextApk, root, state, default); return Task.CompletedTask; }, "older APK cannot replace the published client");
            CreateApk(nextApk, "another.package", "0.1.5", 6);
            await Refuses(() => { AndroidClientStore.Publish(nextApk, root, state, default); return Task.CompletedTask; }, "another app cannot be published as the Android client");
            CreateApk(nextApk, "another.package", "0.1.5", 6, nestedPackage: "com.bird.watcher");
            await Refuses(() => { AndroidClientStore.Publish(nextApk, root, state, default); return Task.CompletedTask; }, "nested manifest cannot overwrite the root package identity");
            CreateApk(nextApk, "com.bird.watcher", "0.1.5", 6, misplacedSdk: true);
            await Refuses(() => { AndroidClientStore.Publish(nextApk, root, state, default); return Task.CompletedTask; }, "off-path uses-sdk cannot spoof the Android minimum");
            CreateApk(nextApk, "com.bird.watcher", "0.1.5", 6, major: 1);
            await Refuses(() => { AndroidClientStore.Publish(nextApk, root, state, default); return Task.CompletedTask; }, "unsupported versionCodeMajor is refused");
            CreateApk(nextApk, "com.bird.watcher", "0.1.5", 6, conflictingRawPackage: true);
            await Refuses(() => { AndroidClientStore.Publish(nextApk, root, state, default); return Task.CompletedTask; }, "raw and typed package attributes cannot disagree");
            CreateApk(nextApk, "com.bird.watcher", "0.1.5", 6);
            await Refuses(() => { AndroidClientStore.Publish(nextApk, root, state, canceled.Token); return Task.CompletedTask; }, "canceled APK publication does not replace current selection");
            Check(File.ReadAllText(Path.Combine(state, "AndroidClient", "current.txt")) == pointer, "failed and canceled updates preserve the previous APK selection");
            var newerNest = AndroidPayload.Load(root) with { Version = "0.1.6", VersionCode = 7 };
            File.WriteAllBytes(Path.Combine(root, "manifest.json"), JsonSerializer.SerializeToUtf8Bytes(newerNest, Wire.Json));
            Check(AndroidClientStore.Open(root, state).Payload.VersionCode == 7, "future Nest update with a newer bundled APK supersedes an older override");
            if (!string.IsNullOrEmpty(actualApk))
            {
                using var actual = File.OpenRead(actualApk); var info = AndroidApkInfo.Read(actual);
                Check(info.Package == AndroidPayload.PackageName && info.VersionCode >= 5 && info.MinSdk == 29, "actual signed BiRD Watcher binary manifest parses correctly");
            }
            Console.WriteLine($"Android USB installer tests passed: {passed}.");
        }
        finally { Directory.Delete(root, true); }
    }

    internal static void CreateApk(string path, string package, string version, int code, string? nestedPackage = null, bool misplacedSdk = false, int major = 0, bool conflictingRawPackage = false)
    {
        string[] strings = ["manifest", "package", package, "http://schemas.android.com/apk/res/android", "versionName", version, "versionCode", "uses-sdk", "minSdkVersion", nestedPackage ?? "another.package", "application", "versionCodeMajor"];
        using var poolData = new MemoryStream(); var offsets = new List<int>();
        foreach (string text in strings) { offsets.Add((int)poolData.Position); var bytes = Encoding.UTF8.GetBytes(text); poolData.WriteByte((byte)text.Length); poolData.WriteByte((byte)bytes.Length); poolData.Write(bytes); poolData.WriteByte(0); }
        while (poolData.Length % 4 != 0) poolData.WriteByte(0);
        using var chunks = new MemoryStream(); using var writer = new BinaryWriter(chunks, Encoding.UTF8, leaveOpen: true);
        void Header(ushort type, ushort header, int size) { writer.Write(type); writer.Write(header); writer.Write(size); }
        Header(1, 28, 28 + offsets.Count * 4 + (int)poolData.Length); writer.Write(strings.Length); writer.Write(0); writer.Write(256); writer.Write(28 + offsets.Count * 4); writer.Write(0);
        foreach (int offset in offsets) writer.Write(offset); writer.Write(poolData.ToArray());
        void Start(int name, (uint ns, int name, byte kind, uint value)[] attrs)
        {
            Header(0x102, 16, 36 + attrs.Length * 20); writer.Write(1); writer.Write(uint.MaxValue); writer.Write(uint.MaxValue); writer.Write(name);
            writer.Write((ushort)20); writer.Write((ushort)20); writer.Write((ushort)attrs.Length); writer.Write((ushort)0); writer.Write((ushort)0); writer.Write((ushort)0);
            foreach (var attr in attrs) { writer.Write(attr.ns); writer.Write(attr.name); writer.Write(conflictingRawPackage && attr.name == 1 ? 9u : uint.MaxValue); writer.Write((ushort)8); writer.Write((byte)0); writer.Write(attr.kind); writer.Write(attr.value); }
        }
        void End(int name) { Header(0x103, 16, 24); writer.Write(1); writer.Write(uint.MaxValue); writer.Write(uint.MaxValue); writer.Write(name); }
        Start(0, [(uint.MaxValue, 1, 3, 2), (3, 4, 3, 5), (3, 6, 16, (uint)code), .. major > 0 ? new (uint, int, byte, uint)[] { (3, 11, 16, (uint)major) } : []]);
        if (nestedPackage is not null) { Start(0, [(uint.MaxValue, 1, 3, 9), (3, 4, 3, 5), (3, 6, 16, (uint)code)]); End(0); }
        if (misplacedSdk) Start(10, []);
        Start(7, [(3, 8, 16, 29)]); End(7);
        if (misplacedSdk) End(10);
        End(0); writer.Flush();
        using var file = File.Create(path); using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        using var manifest = zip.CreateEntry("AndroidManifest.xml").Open(); using var outer = new BinaryWriter(manifest);
        outer.Write((ushort)3); outer.Write((ushort)8); outer.Write(8 + (int)chunks.Length); outer.Write(chunks.ToArray());
    }
}
