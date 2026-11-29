using System.Security.Cryptography;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class AndroidWirelessSelfTest
{
    internal static async Task Run(string root)
    {
        int passed = 0;
        void Check(bool value, string name) { if (!value) throw new Exception(name);passed++;Console.WriteLine("PASS " + name); }
        async Task Refuses(Func<Task> action, string name) { try { await action(); } catch (Exception e) when (e is IOException or ArgumentException) { Check(true, name);return; }throw new Exception(name); }
        Check(AndroidUsbInstaller.Classify("feature:android.software.leanback\nfeature:android.hardware.touchscreen") == AndroidDeviceKind.Television, "TV features take precedence over touchscreen");
        Check(AndroidUsbInstaller.Classify("feature:android.hardware.type.television") == AndroidDeviceKind.Television, "television hardware feature identifies TV");
        Check(AndroidUsbInstaller.Classify("feature:android.hardware.telephony") == AndroidDeviceKind.PhoneTablet, "phone is identified from device features");
        Check(AndroidUsbInstaller.Classify("feature:android.hardware.touchscreen") == AndroidDeviceKind.PhoneTablet, "tablet uses mobile client");
        Check(AndroidUsbInstaller.Classify("feature:android.hardware.touchscreen\nfeature:android.hardware.type.watch") == AndroidDeviceKind.Unknown, "watch is not misidentified as a phone");
        Check(AndroidUsbInstaller.Classify("error: unauthorized") == AndroidDeviceKind.Unknown, "unidentified devices do not default to a mobile install");
        var advertised = AndroidUsbInstaller.ParseWireless("List of discovered mdns services\nTV _adb-tls-pairing._tcp 192.168.1.30:37001\nTV _adb-tls-connect._tcp 192.168.1.30:37002\nPhone _adb-tls-connect._tcp. 192.168.1.31:37003\nPhone _adb-tls-connect._tcp 192.168.1.31:37003\nlegacy _adb._tcp 192.168.1.32:5555\nmalformed _adb-tls-connect._tcp --bad\nextra _adb-tls-connect._tcp 192.168.1.32:5555 injected");
        Check(advertised.Length == 3 && advertised[0].Pairing && !advertised[1].Pairing, "mDNS discovery separates pairing and connection ports, deduplicates and rejects malformed entries");
        foreach (string bad in new[] { "--help", "localhost:5555", "127.0.0.1:5555", "192.168.1.30", "192.168.1.30:0", "192.168.1.30:70000" })
            await Refuses(() => { AndroidUsbInstaller.WirelessAddress(bad);return Task.CompletedTask; }, "invalid wireless target rejected");
        Check(AndroidUsbInstaller.WirelessAddress("[fd00::10]:37123") == "[fd00::10]:37123", "IPv6 wireless endpoints are supported");
        var targets = AndroidWirelessTarget.FromServices(advertised).ToArray();
        Check(targets.Length == 2 && targets[0].PairingAddress == "192.168.1.30:37001" &&
            targets[0].ConnectionAddress == "192.168.1.30:37002", "one list row represents both ports of a discovered device");
        AndroidUsbSelfTest.Fixture(root);var calls = new List<string[]>();bool tv = true, connectWorks = true;
        string wifiGuid = "adb-tv-Unique";
        var device = new AndroidUsbDevice("192.168.1.30:37002", 76, "Chromecast", 8, 2, AndroidDeviceKind.Television);
        AndroidUsbDevice[] inventory = [device];
        const string tvService = "adb-tv-Unique _adb-tls-connect._tcp 192.168.1.30:37002";
        string discovery = "adb-other _adb-tls-connect._tcp 192.168.1.30:37004\n" + tvService;
        Task<AndroidAdbResult> Run(string[] args, TimeSpan timeout, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();calls.Add(args);
            string output = args[0] switch { "pair" => "Successfully paired to " + args[1] + " [guid=adb-tv-Unique]", "connect" => connectWorks ? "connected to " + args[1] : "failed to connect", "mdns" => discovery, _ =>
                args.Contains("features") ? tv ? "feature:android.software.leanback" : "feature:android.hardware.touchscreen" :
                args.Contains("persist.adb.wifi.guid") ? wifiGuid : args.Contains("getprop") ? "35" :
                args.Contains("install") ? "Success" : "package:com.bird.watcher.tv versionCode:1" };
            return Task.FromResult(new AndroidAdbResult(0, output));
        }
        var withoutTv = new AndroidUsbInstaller(root, Run, _ => Task.FromResult(inventory));
        await Refuses(() => withoutTv.Install(device, default), "missing TV payload never substitutes the phone APK");
        calls.Clear();
        bool paired = false;
        await withoutTv.PairAndConnect("192.168.1.30:37001", "123456", null, () => paired = true, default);
        Check(paired && calls.Select(a => a[0]).SequenceEqual(new[] { "pair", "mdns", "connect" }) &&
            calls[0].SequenceEqual(new[] { "pair", "192.168.1.30:37001", "123456" }) &&
            calls[^1][1] == "192.168.1.30:37002", "one action pairs, identifies the exact device, and connects without installing");
        calls.Clear();
        await withoutTv.PairAndConnect("192.168.1.30:37001", "123456", "192.168.1.30:37002", () => { }, default);
        Check(calls.Select(a => a[0]).SequenceEqual(new[] { "pair", "connect" }), "manual pairing and connection addresses work without discovery");
        calls.Clear();
        foreach (string wrong in new[] { "192.168.1.30:37001", "192.168.1.31:37002" })
            await Refuses(() => withoutTv.PairAndConnect("192.168.1.30:37001", "123456", wrong, () => { }, default),
                "mismatched addresses are rejected before pairing");
        Check(calls.Count == 0, "invalid addresses never reach ADB");
        inventory = [device with { Serial = "adb-tv-Unique._adb-tls-connect._tcp." }];
        await withoutTv.PairAndConnect("192.168.1.30:37001", "123456", null, () => { }, default);
        Check(calls.Single()[0] == "pair", "a ready connection for the paired GUID is reused");
        inventory = [device];
        discovery += "\nadb-tv-Unique _adb-tls-connect._tcp 192.168.1.30:37005";
        calls.Clear(); paired = false;
        await Refuses(() => withoutTv.PairAndConnect("192.168.1.30:37001", "123456", null, () => paired = true, default),
            "ambiguous connection ports are rejected");
        Check(paired && calls.All(args => args[0] != "connect"), "an ambiguous result keeps the pairing and connects to neither port");
        connectWorks = false;await Refuses(() => withoutTv.Connect("192.168.1.30:37002", default), "exit-zero connection failure cannot claim success");
        connectWorks = true;
        calls.Clear();
        await withoutTv.Connect(" 192.168.1.30 ", default);
        await withoutTv.Connect("fd00::10", default);
        Check(calls.Count == 2 && calls[0].SequenceEqual(new[] { "connect", "192.168.1.30:5555" }) &&
            calls[1].SequenceEqual(new[] { "connect", "[fd00::10]:5555" }), "a TV IP connects directly to ADB port 5555 without discovery or pairing");
        string apk = Path.Combine(root, "BiRD-Watcher-TV.apk");AndroidUsbSelfTest.CreateApk(apk, AndroidPayload.TvPackageName, "0.1.0", 1);
        var original = AndroidPayload.Load(root);var bytes = File.ReadAllBytes(apk);
        var payload = original with { Package = AndroidPayload.TvPackageName, Apk = "BiRD-Watcher-TV.apk", Version = "0.1.0", VersionCode = 1,
            Files = [new("BiRD-Watcher-TV.apk", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes))), .. original.Files.Skip(1)] };
        File.WriteAllBytes(Path.Combine(root, "manifest-tv.json"), JsonSerializer.SerializeToUtf8Bytes(payload, Wire.Json));
        var helper = new AndroidUsbInstaller(root, Run, _ => Task.FromResult(new[] { device }));calls.Clear();
        Check((await helper.Install(device, default)).Package == AndroidPayload.TvPackageName && calls.Single(a => a.Contains("install")).Last() == apk, "Android TV receives only the TV APK and verifies its dedicated package version");
        Check(calls.All(a => a[0] == "-t" && a[1] == "76"), "wireless installation remains pinned to the explicitly selected transport");
        tv = false;calls.Clear();await Refuses(() => helper.Install(device, default), "device type is rechecked immediately before installation");
        Check(!calls.Any(a => a.Contains("install")), "changed type is rejected before writing to the device");

        var pairing = System.Net.IPEndPoint.Parse("192.168.1.30:37001");
        discovery = "adb-tv-Unique _adb-tls-pairing._tcp 192.168.1.30:37001\n" + tvService;
        connectWorks = true;
        calls.Clear();
        await Refuses(() => helper.InstallTvOverWireless(pairing, "123456", () => true, default), "phone deployment refuses a paired phone");
        Check(!calls.Any(a => a.Contains("install")), "a non-TV transport never receives the TV APK");
        tv = true; wifiGuid = "adb-other"; calls.Clear();
        await Refuses(() => helper.InstallTvOverWireless(pairing, "123456", () => true, default), "phone deployment checks the paired GUID on the connected transport");
        Check(!calls.Any(a => a.Contains("install")), "a different TV cannot receive the TV APK");
        wifiGuid = "adb-tv-Unique"; calls.Clear();
        int authorizations = 0;
        try
        {
            await helper.InstallTvOverWireless(pairing, "123456", () => ++authorizations < 4, default);
            throw new Exception("A revoked session continued to install.");
        }
        catch (UnauthorizedAccessException) { Check(!calls.Any(a => a.Contains("install")), "a revoked Admin session stops the install before writing"); }
        calls.Clear();
        Check((await helper.InstallTvOverWireless(pairing, "123456", () => true, default)).Version == "0.1.0" &&
            calls.Single(a => a.Contains("install"))[1] == "76", "the phone request pairs, identifies and installs the pinned TV package");

        var networks = new[] { new LocalSubnet(System.Net.IPAddress.Parse("192.168.1.40"), 24) };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var finish = new TaskCompletionSource<AndroidPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        var install = new NestAndroidTvInstall((_, _, _, ct) => { Interlocked.Increment(ref starts); return finish.Task.WaitAsync(ct); },
            deadline.Token, () => networks);
        var request = new NestCommand("android-tv-install", Id: Guid.NewGuid(), Code: "123456", AndroidTvPairingAddress: pairing.ToString());
        var status = new NestCommand("android-tv-install-status", Id: request.Id);
        Check(install.Handle(request, () => (401, null)).Status == 401 && install.Handle(request, () => (403, null)).Status == 403,
            "phone deployment requires an authorized Nest Admin session");
        Check(install.Handle(request with { AndroidTvPairingAddress = "192.168.2.30:37001" }, () => (200, "operator")).Status == 400,
            "phone deployment only accepts devices on Nest's LAN");
        Check(install.Handle(request, () => (200, "operator")).Status == 202 &&
            install.Handle(request, () => (200, "operator")).Status == 200 &&
            install.Handle(status, () => (200, "other-admin")).Status == 404,
            "a repeated request cannot pair again and another account cannot read its result");
        finish.SetResult(payload);
        AndroidTvInstallReply reply;
        do { await Task.Delay(25, deadline.Token); reply = install.Handle(status, () => (200, "operator")).Reply; }
        while (reply.State == "installing");
        Check(reply.State == "installed" && reply.Version == "0.1.0" && starts == 1,
            "phone status returns the verified installed version for the original request");
        Console.WriteLine($"Android wireless/TV installer tests passed: {passed}.");
    }
}
