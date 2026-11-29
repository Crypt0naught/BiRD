using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class ServiceSelfUpdaterSelfTest
{
    internal static void Run()
    {
        int checks = 0;
        void Check(bool ok, string label) { if (!ok) throw new InvalidOperationException(label); checks++; Console.WriteLine("PASS " + label); }

        string root = Path.Combine(Path.GetTempPath(), "bird-self-updater-test-" + Guid.NewGuid().ToString("N"));
        string junction = Path.Combine(root, "stage", "Host", "linked-dir");
        Directory.CreateDirectory(root);
        try
        {
            // 1. Reparse point / junction rejection in staged Host tree.
            string realTarget = Path.Combine(root, "outside");
            string stagedHost = Path.Combine(root, "stage", "Host");
            Directory.CreateDirectory(realTarget);
            Directory.CreateDirectory(stagedHost);
            using (var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{realTarget}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            })!)
            {
                mk.WaitForExit(5000);
                if (mk.ExitCode != 0) throw new InvalidOperationException("Could not create test NTFS junction.");
            }
            bool junctionRejected = false;
            try { ServiceSelfUpdater.AssertNoReparseDescendants(stagedHost); }
            catch (InvalidDataException) { junctionRejected = true; }
            Check(junctionRejected, "ServiceSelfUpdater rejects NTFS junction inside staged Host payload");

            // 2. Native GetExtendedTcpTable (iphlpapi.dll) finds live loopback IPv4 & IPv6 listeners.
            using var v4 = new TcpListener(IPAddress.Loopback, 0);
            v4.Start();
            int v4Port = ((IPEndPoint)v4.LocalEndpoint).Port;
            int[] v4Pids = ServiceSelfUpdater.GetListeningProcessIds(v4Port);
            Check(v4Pids.Contains(Environment.ProcessId), $"native GetExtendedTcpTable detects IPv4 listener on port {v4Port}");

            using var v6 = new TcpListener(IPAddress.IPv6Loopback, 0);
            v6.Start();
            int v6Port = ((IPEndPoint)v6.LocalEndpoint).Port;
            int[] v6Pids = ServiceSelfUpdater.GetListeningProcessIds(v6Port);
            Check(v6Pids.Contains(Environment.ProcessId), $"native GetExtendedTcpTable detects IPv6 listener on port {v6Port}");

            // 3. Authenticode-safe sidecar reading & IsSigned enforcement on synthetic signed PE.
            string signedDir = Path.Combine(root, "signed-sidecar");
            Directory.CreateDirectory(signedDir);
            string signedHostExe = Path.Combine(signedDir, "BiRD-HostOnly.exe");
            File.WriteAllBytes(signedHostExe, BuildSyntheticSignedPe(pe64: true));
            using (var probe = File.OpenRead(signedHostExe))
            {
                Check(ExecutableOverlay.IsSigned(probe), "ExecutableOverlay.IsSigned detects WIN_CERTIFICATE table");
                bool appendRejected = false;
                try
                {
                    using var rw = new MemoryStream(File.ReadAllBytes(signedHostExe));
                    new PublicHostBootstrap(1, "wss://nest.fixture.invalid/relay").Append(rw);
                }
                catch (InvalidDataException) { appendRejected = true; }
                Check(appendRejected, "PublicHostBootstrap.Append refuses mutating signed PE");
            }

            var expectedPublic = new PublicHostBootstrap(1, "wss://nest.fixture.invalid/relay");
            expectedPublic.WriteSidecar(Path.Combine(signedDir, PublicHostBootstrap.SidecarFileName));
            Check(PublicHostBootstrap.ReadFromExecutableOrSidecar(signedHostExe) == expectedPublic,
                "PublicHostBootstrap.ReadFromExecutableOrSidecar loads sidecar without mutating signed EXE");

            string signedClientExe = Path.Combine(signedDir, "brd-client.exe");
            File.WriteAllBytes(signedClientExe, BuildSyntheticSignedPe(pe64: true));
            var expectedDownload = new DownloadBootstrap("https://nest.fixture.invalid/", "viewer");
            File.WriteAllBytes(Path.Combine(signedDir, DownloadBootstrap.SidecarFileName), expectedDownload.ToJsonBytes());
            Check(DownloadBootstrap.Read(signedClientExe) == expectedDownload,
                "DownloadBootstrap.Read loads sidecar without mutating signed EXE");

            Console.WriteLine($"Service self-updater & sidecar tests passed: {checks}.");
        }
        finally
        {
            try { if (Directory.Exists(junction)) Directory.Delete(junction, recursive: false); } catch { }
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static byte[] BuildSyntheticSignedPe(bool pe64)
    {
        using var ms = new MemoryStream();
        ms.SetLength(520);
        ms.Position = 0; ms.Write("MZ"u8);
        ms.Position = 60; ms.Write(BitConverter.GetBytes(64));
        ms.Position = 64; ms.Write("PE\0\0"u8);
        ms.Position = 84; ms.Write(BitConverter.GetBytes((ushort)240));
        ms.Position = 88; ms.Write(BitConverter.GetBytes((ushort)(pe64 ? 0x20b : 0x10b)));
        ms.Position = 88 + (pe64 ? 108 : 92); ms.Write(BitConverter.GetBytes(16));
        ms.Position = ms.Length;
        while ((ms.Length & 7) != 0) ms.WriteByte(0);
        int offset = (int)ms.Length;
        ms.Write(BitConverter.GetBytes(16));
        ms.Write(BitConverter.GetBytes((ushort)0x200));
        ms.Write(BitConverter.GetBytes((ushort)2));
        ms.Write(new byte[8]);
        ms.Position = 88 + (pe64 ? 112 : 96) + 32;
        ms.Write(BitConverter.GetBytes(offset));
        ms.Write(BitConverter.GetBytes(16));
        return ms.ToArray();
    }
}
