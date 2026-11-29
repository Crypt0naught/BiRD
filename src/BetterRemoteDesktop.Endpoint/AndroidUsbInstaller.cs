using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal enum AndroidDeviceKind { Unknown, PhoneTablet, Television }
internal sealed record AndroidUsbDevice(string Serial, long TransportId, string Model, int State, int ConnectionType = 1, AndroidDeviceKind Kind = AndroidDeviceKind.Unknown)
{
    internal bool Ready => State == 8;
    internal string Status => State switch { 8 => "Ready", 2 or 3 => "Authorize debugging on the device", 6 => "Offline", _ => "Not ready" };
    internal string DeviceType => Kind switch { AndroidDeviceKind.Television => "Android TV", AndroidDeviceKind.PhoneTablet => "Phone / tablet", _ => "Unidentified Android" };
    public override string ToString() => $"{(Model.Length == 0 ? "Android" : Model.Replace('_', ' '))} · {DeviceType} · {(ConnectionType == 1 ? "USB" : "Wi-Fi / network")} · {Serial} · {Status}";
}

internal sealed record AndroidPayloadFile(string Name, long Length, string Sha256);
internal sealed record AndroidPayload(int Format, string Package, string Version, int VersionCode, int MinSdk,
    string Apk, bool Preview, AndroidPayloadFile[] Files)
{
    internal const string PackageName = "com.bird.watcher";
    internal const string TvPackageName = "com.bird.watcher.tv";
    internal static readonly string[] Required = ["BiRD-Watcher.apk", "adb.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll", "libwinpthread-1.dll", "NOTICE.txt", "source.properties"];
    internal static string[] RequiredFor(bool television) => television ? ["BiRD-Watcher-TV.apk", .. Required.Skip(1)] : Required;
    internal static string ManifestName(bool television) => television ? "manifest-tv.json" : "manifest.json";
    internal static AndroidPayload Load(string folder, bool television = false)
    {
        string manifest = Path.Combine(folder, ManifestName(television));
        if (!File.Exists(manifest)) throw new IOException("This Nest package does not include the Android installer. Install a Nest package with Android support.");
        if (new FileInfo(manifest).Length > 16384) throw new IOException("Invalid Android package manifest.");
        var payload = JsonSerializer.Deserialize<AndroidPayload>(File.ReadAllBytes(manifest), Wire.Json)
            ?? throw new IOException("Invalid Android package manifest.");
        string[] required = RequiredFor(television);
        if (payload.Format != 1 || payload.Package != (television ? TvPackageName : PackageName) || payload.Apk != required[0] ||
            payload.Version is not { Length: > 0 and <= 32 } || !Regex.IsMatch(payload.Version, @"^\d+\.\d+\.\d+$") ||
            payload.VersionCode < 1 || payload.MinSdk < 29 || payload.Files is null || payload.Files.Length != Required.Length ||
            payload.Files.Any(f => f is null || !required.Contains(f.Name, StringComparer.Ordinal) || f.Length is <= 0 or > 64 * 1024 * 1024 ||
                f.Sha256 is not { Length: 64 } || !f.Sha256.All(Uri.IsHexDigit)) ||
            payload.Files.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Required.Length)
            throw new IOException("Invalid Android package manifest.");
        return payload;
    }

    internal void Verify(string folder, string? clientFolder = null)
    {
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked Android package folders are unsupported.");
        clientFolder ??= folder;
        if ((File.GetAttributes(clientFolder) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked Android client folders are unsupported.");
        foreach (var pin in Files)
        {
            string path = Path.Combine(pin.Name == Apk ? clientFolder : folder, pin.Name);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked Android package files are unsupported.");
            using var file = File.OpenRead(path);
            if (file.Length != pin.Length || !Convert.ToHexString(SHA256.HashData(file)).Equals(pin.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Android installer files changed. Reinstall the Nest package before continuing.");
        }
    }
}

internal sealed record AndroidAdbResult(int ExitCode, string Output);

// All installs use the fixed, verified APK payload and a rechecked device transport.
internal sealed class AndroidUsbInstaller
{
    private readonly string folder;
    private readonly string clientFolder;
    private readonly string tvClientFolder;
    private readonly Func<string[], TimeSpan, CancellationToken, Task<AndroidAdbResult>> run;
    private readonly Func<CancellationToken, Task<AndroidUsbDevice[]>> snapshot;
    internal AndroidPayload Payload { get; }
    internal AndroidPayload? TvPayload { get; }
    internal AndroidPayload ForDevice(AndroidUsbDevice selected) => selected.Kind switch
    {
        AndroidDeviceKind.Television => TvPayload ?? throw new IOException("This Nest package does not include the TV client. Add the TV-enabled Nest package before installing on Android TV."),
        AndroidDeviceKind.PhoneTablet => Payload,
        _ => throw new IOException("This device could not be identified as Android TV or a phone/tablet. Refresh after authorizing debugging.")
    };
    internal AndroidUsbInstaller(string folder,
        Func<string[], TimeSpan, CancellationToken, Task<AndroidAdbResult>>? run = null,
        Func<CancellationToken, Task<AndroidUsbDevice[]>>? snapshot = null, string? clientFolder = null, AndroidPayload? payload = null,
        string? tvClientFolder = null, AndroidPayload? tvPayload = null)
    {
        this.folder = Path.GetFullPath(folder);
        this.clientFolder = Path.GetFullPath(clientFolder ?? folder);
        this.tvClientFolder = Path.GetFullPath(tvClientFolder ?? folder);
        Payload = payload ?? AndroidPayload.Load(this.folder);
        TvPayload = tvPayload ?? (File.Exists(Path.Combine(this.folder, AndroidPayload.ManifestName(true))) ? AndroidPayload.Load(this.folder, television: true) : null);
        this.run = run ?? Run;
        this.snapshot = snapshot ?? Snapshot;
    }

    internal async Task<AndroidUsbDevice[]> Discover(CancellationToken cancellation)
    {
        Payload.Verify(folder, clientFolder);
        var result = await run(["start-server"], TimeSpan.FromSeconds(15), cancellation);
        Require(result, "ADB could not start. Check the USB driver and try Refresh.");
        var devices = await snapshot(cancellation);
        var identified = new List<AndroidUsbDevice>();
        foreach (var device in devices)
        {
            var item = device;
            if (device.Ready)
                try { item = device with { Kind = await Identify(device, cancellation) }; }
                catch (IOException) { /* Keep the device visible, but installation remains disabled until identified. */ }
            identified.Add(item);
        }
        return identified.ToArray();
    }

    internal async Task<AndroidPayload> Install(AndroidUsbDevice selected, CancellationToken cancellation, Action? authorize = null)
    {
        Payload.Verify(folder, clientFolder);
        var present = (await snapshot(cancellation)).SingleOrDefault(d => d.TransportId == selected.TransportId && d.Serial == selected.Serial);
        if (present is null || !present.Ready || !selected.Ready)
            throw new IOException("The selected device changed or is no longer authorized. Refresh the device list.");
        var kind = await Identify(present, cancellation);
        if (selected.Kind != AndroidDeviceKind.Unknown && kind != selected.Kind) throw new IOException("The selected device type changed. Refresh before installing.");
        AndroidPayload chosen = ForDevice(present with { Kind = kind });
        string chosenFolder = kind == AndroidDeviceKind.Television ? tvClientFolder : clientFolder;
        chosen.Verify(folder, chosenFolder);
        string[] Target(params string[] command) => ["-t", selected.TransportId.ToString(CultureInfo.InvariantCulture), .. command];
        var sdk = await run(Target("shell", "getprop", "ro.build.version.sdk"), TimeSpan.FromSeconds(10), cancellation);
        Require(sdk, "Could not read the selected device's Android version.");
        if (!int.TryParse(sdk.Output.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int api) || api < chosen.MinSdk)
            throw new IOException(chosen.MinSdk == 29 ? "This client requires Android 10 or later." : $"This client requires Android API {chosen.MinSdk} or later.");

        // Hold the verified APK open against write/delete until adb has finished reading it.
        using var apk = File.Open(Path.Combine(chosenFolder, chosen.Apk), FileMode.Open, FileAccess.Read, FileShare.Read);
        var pin = chosen.Files.Single(f => f.Name == chosen.Apk);
        if (apk.Length != pin.Length || !Convert.ToHexString(SHA256.HashData(apk)).Equals(pin.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The Android client changed. Reinstall the Nest package.");
        if (chosen.Package == AndroidPayload.TvPackageName)
        {
            apk.Position = 0;
            if (AndroidApkInfo.Read(apk) != new AndroidApkInfo(chosen.Package, chosen.Version, chosen.VersionCode, chosen.MinSdk))
                throw new IOException("The TV APK's package or version does not match its manifest.");
        }
        authorize?.Invoke();
        var installed = await run(Target("install", "-r", "--no-streaming", Path.Combine(chosenFolder, chosen.Apk)), TimeSpan.FromMinutes(2), cancellation);
        if (installed.ExitCode != 0 || !installed.Output.Split('\n').Any(line => line.Trim() == "Success"))
            throw new IOException(InstallError(installed.Output));
        cancellation.ThrowIfCancellationRequested();
        var verify = await run(Target("shell", "cmd", "package", "list", "packages", "--show-versioncode", chosen.Package), TimeSpan.FromSeconds(10), cancellation);
        Require(verify, "Installation finished, but its version could not be verified. Check the device before retrying.");
        if (!verify.Output.Split('\n').Any(line => line.Trim() == $"package:{chosen.Package} versionCode:{chosen.VersionCode}"))
            throw new IOException("The installed client version did not match this Nest's package. Check the device before retrying.");
        return chosen;
    }

    private async Task<AndroidDeviceKind> Identify(AndroidUsbDevice device, CancellationToken cancellation)
    {
        string[] target = ["-t", device.TransportId.ToString(CultureInfo.InvariantCulture), "shell", "pm", "list", "features"];
        var features = await run(target, TimeSpan.FromSeconds(10), cancellation);
        Require(features, "Could not identify the selected Android device.");
        return Classify(features.Output);
    }
    internal static AndroidDeviceKind Classify(string output)
    {
        var features = output.Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith("feature:", StringComparison.Ordinal))
            .Select(line => line[8..].Split('=')[0]).ToHashSet(StringComparer.Ordinal);
        if (features.Contains("android.software.leanback") || features.Contains("android.hardware.type.television")) return AndroidDeviceKind.Television;
        if (features.Contains("android.hardware.type.watch") || features.Contains("android.hardware.type.automotive")) return AndroidDeviceKind.Unknown;
        return features.Contains("android.hardware.telephony") || features.Contains("android.hardware.touchscreen") ? AndroidDeviceKind.PhoneTablet : AndroidDeviceKind.Unknown;
    }

    internal async Task<AndroidWirelessService[]> DiscoverWireless(CancellationToken cancellation)
    {
        Payload.Verify(folder, clientFolder);
        var result = await run(["mdns", "services"], TimeSpan.FromSeconds(10), cancellation);
        Require(result, "Wi-Fi discovery is unavailable. Use the address shown in the device's Wireless debugging settings.");
        return ParseWireless(result.Output);
    }

    internal async Task<AndroidPayload> InstallTvOverWireless(IPEndPoint pairing, string code, Func<bool> authorized, CancellationToken cancellation)
    {
        if (TvPayload is null) throw new AndroidTvInstallFailure("This Nest has no Android TV package available.");
        TvPayload.Verify(folder, tvClientFolder);
        bool advertised = false;
        for (int attempt = 0; attempt < 5 && !advertised; attempt++)
        {
            if (attempt != 0) await Task.Delay(500, cancellation);
            advertised = (await DiscoverWireless(cancellation)).Any(s => s.Pairing && s.Address == pairing.ToString());
        }
        if (!advertised)
            throw new AndroidTvInstallFailure("Nest could not see that pairing address. Keep the TV's pairing dialog open and check that the TV and Nest share a local network.");

        RequireAuthority();
        string? guid;
        try { guid = await Pair(pairing.ToString(), code, cancellation); }
        catch (IOException) { throw new AndroidTvInstallFailure("The TV did not pair. Open a fresh pairing dialog and check the address and code."); }
        if (guid is null) throw new AndroidTvInstallFailure("The pairing response did not identify the TV. Check the TV before trying again.");

        RequireAuthority();
        string serial = guid + "._adb-tls-connect._tcp";
        IPEndPoint? connectedAt = null;
        if (!await AlreadyConnected(guid, cancellation))
        {
            try { connectedAt = await FindConnection(pairing, guid, cancellation); }
            catch (IOException) { throw new AndroidTvInstallFailure("Paired, but Nest could not find the TV's connection port."); }
            RequireAuthority();
            await Connect(connectedAt.ToString(), cancellation);
        }
        AndroidUsbDevice? device = null;
        for (int attempt = 0; attempt < 5 && device is null; attempt++)
        {
            if (attempt != 0) await Task.Delay(500, cancellation);
            var ready = (await snapshot(cancellation)).Where(d => d.Ready && d.ConnectionType == 2).ToArray();
            device = ready.SingleOrDefault(d => d.Serial.TrimEnd('.').Equals(serial, StringComparison.OrdinalIgnoreCase)) ??
                ready.SingleOrDefault(d => connectedAt is not null && d.Serial == connectedAt.ToString());
        }
        if (device is null) throw new AndroidTvInstallFailure("Paired, but the authorized TV did not become ready.");
        var identity = await run(["-t", device.TransportId.ToString(CultureInfo.InvariantCulture), "shell",
            "getprop", "persist.adb.wifi.guid"], TimeSpan.FromSeconds(10), cancellation);
        if (identity.ExitCode != 0 || !identity.Output.Trim().Equals(guid, StringComparison.Ordinal))
            throw new AndroidTvInstallFailure("The connected device does not match the pairing response.");
        if (await Identify(device, cancellation) != AndroidDeviceKind.Television)
            throw new AndroidTvInstallFailure("The paired device is not an Android TV.");

        return await Install(device with { Kind = AndroidDeviceKind.Television }, cancellation, RequireAuthority);

        void RequireAuthority()
        {
            cancellation.ThrowIfCancellationRequested();
            if (!authorized()) throw new UnauthorizedAccessException();
        }
    }
    private async Task<string?> Pair(string address, string code, CancellationToken cancellation)
    {
        address = WirelessAddress(address);
        if (!Regex.IsMatch(code, "^[0-9]{6}$")) throw new ArgumentException("Enter the six-digit code from the device's pairing dialog.");
        Payload.Verify(folder, clientFolder);
        var result = await run(["pair", address, code], TimeSpan.FromSeconds(30), cancellation);
        string prefix = "Successfully paired to " + address;
        var response = result.Output.Split('\n').Select(line => line.Trim())
            .FirstOrDefault(line => line.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith(prefix + " [guid=", StringComparison.OrdinalIgnoreCase));
        if (result.ExitCode != 0 || response is null)
            throw new IOException("Pairing did not complete. Keep the pairing-code dialog open and check its address, port and code.");
        var guid = Regex.Match(response, @" \[guid=([a-zA-Z0-9._-]{1,128})\]$");
        return guid.Success ? guid.Groups[1].Value : null;
    }
    internal async Task Connect(string address, CancellationToken cancellation)
    {
        const int directAdbPort = 5555;
        if (IPAddress.TryParse(address.Trim(), out var ip)) address = new IPEndPoint(ip, directAdbPort).ToString();
        address = WirelessAddress(address);
        Payload.Verify(folder, clientFolder);
        var result = await run(["connect", address], TimeSpan.FromSeconds(15), cancellation);
        if (result.ExitCode != 0 || !result.Output.Split('\n').Select(line => line.Trim()).Any(line =>
            line.Equals("connected to " + address, StringComparison.OrdinalIgnoreCase) ||
            line.Equals("already connected to " + address, StringComparison.OrdinalIgnoreCase)))
            throw new IOException(IPEndPoint.Parse(address).Port == directAdbPort
                ? "Could not connect on port 5555. Check the TV’s IP address and USB debugging. If the TV asks you to allow debugging, accept and click Connect again."
                : "Cannot connect. Check the connection address on the device's main Wireless debugging screen.");
    }

    internal async Task PairAndConnect(string pairingAddress, string code, string? connectionAddress,
        Action paired, CancellationToken cancellation)
    {
        var pairing = IPEndPoint.Parse(WirelessAddress(pairingAddress));
        var connection = string.IsNullOrWhiteSpace(connectionAddress) ? null : IPEndPoint.Parse(WirelessAddress(connectionAddress));
        if (connection is not null && (!pairing.Address.Equals(connection.Address) || pairing.Port == connection.Port))
            throw new ArgumentException("Use the same device IP with different ports for pairing and connection.");

        string? guid = await Pair(pairing.ToString(), code, cancellation);
        paired();
        try
        {
            if (guid is not null && await AlreadyConnected(guid, cancellation))
                return;
            connection ??= await FindConnection(pairing, guid, cancellation);
            await Connect(connection.ToString(), cancellation);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            throw new IOException("Paired. " + ex.Message + " Select or enter the connection address to reconnect.", ex);
        }
    }

    private async Task<bool> AlreadyConnected(string guid, CancellationToken cancellation)
    {
        try
        {
            string serial = guid + "._adb-tls-connect._tcp";
            return (await snapshot(cancellation)).Any(device => device.Ready && device.ConnectionType == 2 &&
                device.Serial.TrimEnd('.').Equals(serial, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (!cancellation.IsCancellationRequested && ex is IOException or SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<IPEndPoint> FindConnection(IPEndPoint pairing, string? guid, CancellationToken cancellation)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (attempt != 0) await Task.Delay(TimeSpan.FromMilliseconds(500), cancellation);
            var matches = (await DiscoverWireless(cancellation)).Where(service => !service.Pairing &&
                (guid is null || service.Name.Equals(guid, StringComparison.OrdinalIgnoreCase)))
                .Select(service => IPEndPoint.Parse(service.Address))
                .Where(endpoint => endpoint.Address.Equals(pairing.Address) && endpoint.Port != pairing.Port).ToArray();
            if (matches.Length == 1) return matches[0];
            if (matches.Length > 1) throw new IOException("More than one connection port was found.");
        }
        throw new IOException("No connection port was discovered.");
    }
    internal static string WirelessAddress(string address)
    {
        if (!IPEndPoint.TryParse(address.Trim(), out var endpoint) || endpoint.Port is < 1 or > 65535 ||
            IPAddress.IsLoopback(endpoint.Address) || endpoint.Address.Equals(IPAddress.Any) || endpoint.Address.Equals(IPAddress.IPv6Any))
            throw new ArgumentException("Enter the device's IP address and port, for example 192.168.1.50:37123.");
        return endpoint.ToString();
    }
    internal static AndroidWirelessService[] ParseWireless(string output)
    {
        if (output.Length > 65536) throw new IOException("Wi-Fi discovery exceeded its limit.");
        var services = new List<AndroidWirelessService>();
        foreach (string line in output.Split('\n'))
        {
            string[] fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 3 || fields[0].Length > 256 || fields[0].Any(char.IsControl)) continue;
            string type = fields[1].TrimEnd('.');
            if (type is not ("_adb-tls-connect._tcp" or "_adb-tls-pairing._tcp")) continue;
            try { services.Add(new(fields[0], WirelessAddress(fields[2]), type.Contains("pairing", StringComparison.Ordinal))); }
            catch (ArgumentException) { continue; }
            if (services.Count > 128) throw new IOException("Too many advertised Wi-Fi devices.");
        }
        return services.DistinctBy(s => (s.Address, s.Pairing)).ToArray();
    }

    internal static string InstallError(string output) => output switch
    {
        var s when s.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE", StringComparison.Ordinal) => "The existing app has a different signing key. Its data was retained; this installer will not uninstall it.",
        var s when s.Contains("INSTALL_FAILED_VERSION_DOWNGRADE", StringComparison.Ordinal) => "A newer Android client is already installed. It was not downgraded.",
        var s when s.Contains("INSTALL_FAILED_INSUFFICIENT_STORAGE", StringComparison.Ordinal) => "The Android device needs more free storage.",
        var s when s.Contains("INSTALL_FAILED_USER_RESTRICTED", StringComparison.Ordinal) => "Installation was declined or restricted on the Android device. Check its screen and device policy.",
        _ => "Android installation did not complete. Check the device's USB authorization, connection and available storage, then refresh before retrying."
    };
    private static void Require(AndroidAdbResult result, string message) { if (result.ExitCode != 0) throw new IOException(message); }

    private async Task<AndroidAdbResult> Run(string[] arguments, TimeSpan timeout, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        var start = new ProcessStartInfo(Path.Combine(folder, "adb.exe")) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
        // Fixed local server; never inherit a remote ADB server or an implicit target.
        foreach (string key in new[] { "ADB_SERVER_SOCKET", "ANDROID_ADB_SERVER_ADDRESS", "ANDROID_ADB_SERVER_PORT", "ANDROID_SERIAL", "ADB_TRACE", "ADB_VENDOR_KEYS" }) start.Environment.Remove(key);
        start.Environment["ADB_MDNS_AUTO_CONNECT"] = "0";
        start.ArgumentList.Add("-H"); start.ArgumentList.Add("127.0.0.1");
        start.ArgumentList.Add("-P"); start.ArgumentList.Add("5037");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Could not start the bundled Android installer.");
        bool tooLarge = false;
        async Task<string> Read(StreamReader stream)
        {
            var text = new StringBuilder(); char[] buffer = new char[2048];
            while (true)
            {
                int count = await stream.ReadAsync(buffer.AsMemory(), deadline.Token);
                if (count == 0) return text.ToString();
                if (text.Length + count > 65536) { tooLarge = true; deadline.Cancel(); throw new IOException("ADB output exceeded its limit."); }
                text.Append(buffer, 0, count);
            }
        }
        try
        {
            var output = Read(process.StandardOutput); var error = Read(process.StandardError);
            await Task.WhenAll(output, error, process.WaitForExitAsync(deadline.Token));
            return new(process.ExitCode, await output + "\n" + await error);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            if (!process.HasExited) process.Kill(); // Only this client; never kill the shared ADB server.
            if (tooLarge) throw new IOException("ADB output exceeded its limit.", ex);
            if (cancellation.IsCancellationRequested) throw new OperationCanceledException(cancellation);
            throw new IOException("The Android operation timed out. An installation already started on the device may still finish; check it before retrying.", ex);
        }
    }

    private static async Task<AndroidUsbDevice[]> Snapshot(CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var socket = new TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback, 5037, deadline.Token);
        var stream = socket.GetStream();
        // Read one structured snapshot and close; no persistent polling and no serial-name guesses.
        byte[] request = Encoding.ASCII.GetBytes("host:track-devices-proto-binary");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request.Length.ToString("X4", CultureInfo.InvariantCulture)), deadline.Token);
        await stream.WriteAsync(request, deadline.Token);
        byte[] status = new byte[4]; await stream.ReadExactlyAsync(status, deadline.Token);
        if (!status.AsSpan().SequenceEqual("OKAY"u8)) throw new IOException("The local ADB server cannot provide USB device identity. Close incompatible Android tools and try again.");
        byte[] length = new byte[4]; await stream.ReadExactlyAsync(length, deadline.Token);
        if (!int.TryParse(Encoding.ASCII.GetString(length), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int size) || size is < 0 or > 65535)
            throw new IOException("Invalid ADB device inventory.");
        byte[] bytes = new byte[size]; await stream.ReadExactlyAsync(bytes, deadline.Token);
        return ParseDevices(bytes);
    }

    // AOSP proto/devices.proto: read only serial/state/model/connection_type/transport_id.
    internal static AndroidUsbDevice[] ParseDevices(ReadOnlySpan<byte> bytes)
    {
        var devices = new List<AndroidUsbDevice>(); int seen = 0;
        var message = new ProtoReader(bytes);
        while (!message.End)
        {
            var (field, wire) = message.Tag();
            if (field != 1 || wire != 2) { message.Skip(wire); continue; }
            if (++seen > 128) throw new IOException("Too many ADB devices.");
            var row = new ProtoReader(message.Bytes());
            string serial = "", model = ""; int state = 0, type = 0; long id = 0;
            while (!row.End)
            {
                var (key, kind) = row.Tag();
                switch (key, kind)
                {
                    case (1, 2): serial = row.Text(); break;
                    case (2, 0): state = row.Int32(); break;
                    case (5, 2): model = row.Text(); break;
                    case (7, 0): type = row.Int32(); break;
                    case (10, 0): id = row.Int64(); break;
                    default: row.Skip(kind); break;
                }
            }
            if (type is not (1 or 2) || type == 2 && serial.StartsWith("emulator-", StringComparison.Ordinal)) continue;
            if (id <= 0 || serial.Length is < 1 or > 128 || serial.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || model.Length > 128 || model.Any(char.IsControl))
                throw new IOException("Invalid USB device identity.");
            if (devices.Any(d => d.TransportId == id || d.Serial == serial)) throw new IOException("Ambiguous USB device identity.");
            devices.Add(new(serial, id, model, state, type));
        }
        return devices.ToArray();
    }

    private ref struct ProtoReader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> remaining = data;
        internal bool End => remaining.IsEmpty;
        internal ulong Number()
        {
            ulong result = 0;
            for (int shift = 0; shift < 64; shift += 7)
            {
                if (remaining.IsEmpty) throw new IOException("Truncated ADB inventory.");
                byte value = remaining[0]; remaining = remaining[1..];
                if (shift == 63 && value > 1) throw new IOException("Invalid ADB integer.");
                result |= (ulong)(value & 127) << shift;
                if (value < 128) return result;
            }
            throw new IOException("Invalid ADB integer.");
        }
        internal (int, int) Tag() { ulong tag = Number(); if (tag < 8 || tag > uint.MaxValue) throw new IOException("Invalid ADB field."); return ((int)(tag >> 3), (int)(tag & 7)); }
        internal int Int32() { ulong number = Number(); if (number > int.MaxValue) throw new IOException("Invalid ADB integer."); return (int)number; }
        internal long Int64() { ulong number = Number(); if (number > long.MaxValue) throw new IOException("Invalid ADB integer."); return (long)number; }
        internal ReadOnlySpan<byte> Bytes()
        {
            ulong length = Number(); if (length > (ulong)remaining.Length) throw new IOException("Truncated ADB inventory.");
            var value = remaining[..(int)length]; remaining = remaining[(int)length..]; return value;
        }
        internal string Text() { var bytes = Bytes(); if (bytes.Length > 1024) throw new IOException("ADB field too large."); return new UTF8Encoding(false, true).GetString(bytes); }
        internal void Skip(int wire)
        {
            if (wire == 0) { Number(); return; }
            if (wire == 2) { Bytes(); return; }
            int length = wire switch { 1 => 8, 5 => 4, _ => throw new IOException("Unsupported ADB field.") };
            if (remaining.Length < length) throw new IOException("Truncated ADB field."); remaining = remaining[length..];
        }
    }
}

internal sealed record AndroidWirelessService(string Name, string Address, bool Pairing);

internal sealed record AndroidWirelessTarget(string Name, string Host, string? PairingAddress, string? ConnectionAddress)
{
    internal static IEnumerable<AndroidWirelessTarget> FromServices(IEnumerable<AndroidWirelessService> services)
    {
        foreach (var group in services.GroupBy(service => IPEndPoint.Parse(service.Address).Address))
        {
            var pairing = group.Where(service => service.Pairing).ToArray();
            var connection = group.Where(service => !service.Pairing).ToArray();
            string host = group.Key.ToString();
            if (pairing.Length <= 1 && connection.Length <= 1)
            {
                yield return new((connection.FirstOrDefault() ?? pairing[0]).Name, host,
                    pairing.FirstOrDefault()?.Address, connection.FirstOrDefault()?.Address);
            }
            else
            {
                // Keep ambiguous advertisements distinct so selecting a row cannot choose a different port.
                foreach (var service in group)
                    yield return service.Pairing ? new(service.Name, host, service.Address, null) :
                        new(service.Name, host, null, service.Address);
            }
        }
    }
}
