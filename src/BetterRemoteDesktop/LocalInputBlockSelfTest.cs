using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace BetterRemoteDesktop;

public sealed partial class Host
{
    private sealed class TestInputBlock : ILocalInputBlock
    {
        public bool Interrupted { get; set; }
        internal bool Restored { get; private set; }
        public T Invoke<T>(Func<T> input, Point? pointer = null) => throw new InvalidOperationException("This fixture never sends Windows input.");
        public void Dispose() => Restored = true;
    }

    internal static async Task TestLocalInputBlock()
    {
        static void Check(bool pass, string message)
        {
            if (!pass) throw new InvalidOperationException(message);
            Console.WriteLine("PASS " + message);
        }

        var temp = new DirectoryInfo(Path.GetTempPath());
        Check(!ServerAccess.LocalInputLockSetting(null) && ServerAccess.LocalInputLockSetting(1) && !ServerAccess.LocalInputLockSetting(0), "automatic physical pausing is opt-in during mouse acceptance");
        Check(ServerAccess.LocalInputLockSetting(null, false) && !ServerAccess.LocalInputLockSetting(0, false) && !ServerAccess.LocalInputLockSetting("1", false), "explicit Host opt-out and malformed settings veto test pausing");
        Check(LocalInputBlock.IsControllerMouse(1, Desktop.InjectionTag), "controller-tagged injected mouse input is allowed");
        nuint forwardedTag = unchecked((nuint)(nint)(int)(uint)Desktop.InjectionTag);
        Check(Desktop.InjectionTag != 0 && forwardedTag == Desktop.InjectionTag && LocalInputBlock.IsControllerMouse(1, forwardedTag),
            "controller identity survives signed 32-bit mouse-hook forwarding");
        Check(!LocalInputBlock.IsControllerMouse(1, Desktop.InjectionTag ^ 2), "a different injected marker remains blocked");
        Check(!LocalInputBlock.IsControllerMouse(0, Desktop.InjectionTag) && !LocalInputBlock.IsControllerMouse(1, 0),
            "physical and unrelated injected mouse events are blocked");
        string root = Path.Combine(temp.FullName, "brd-local-input-" + Guid.NewGuid().ToString("N"));
        using var stop = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        Task? hosting = null;
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var identity = Identity.Create(root, port);
            var connection = new Connection("127.0.0.1", port, identity.Fingerprint, identity.Token);
            string desktop = "Default";
            bool enabled = true;
            TestInputBlock? block = null;
            var host = new Host(root, IPAddress.Loopback, true, false, false, false, null, lockLocalInput: () => Volatile.Read(ref enabled))
            {
                DesktopTestSource = () => Volatile.Read(ref desktop),
                startLocalInputBlock = () => block = new TestInputBlock()
            };
            hosting = host.Run(stop.Token);
            await using var observer = await Remote.Open(connection, ct);
            Check(!await Paused(), "viewing does not pause local input");

            await using (var first = await Remote.Open(connection, ct))
            {
                await first.Call(new Request(ControlLease.Claim), ct);
                Check(await Paused() && block is { Restored: false }, "taking control pauses local input");
                try { await observer.Call(new Request("local-input-resume"), ct); Check(false, "observer cannot change another controller's local pause"); }
                catch (InvalidOperationException ex) when (ex.Message.StartsWith("Take control before", StringComparison.Ordinal)) { Check(await Paused(), "observer cannot change another controller's local pause"); }
                await first.Call(new Request("local-input-resume"), ct);
                Check(!await Paused() && block is { Restored: true }, "owner can restore local input without elevation or losing its lease");
                await first.Call(new Request("local-input-pause"), ct);
                Check(await Paused(), "owner can explicitly test pausing again on the same lease");
                await first.Call(new Request(ControlLease.Release), ct);
                Check(!await Paused() && block is { Restored: true }, "releasing control restores local input");
                await first.Call(new Request(ControlLease.Claim), ct);
                Check(await Paused(), "a new lease pauses local input again");
            }
            while (await Paused()) await Task.Delay(25, ct);
            Check(block is { Restored: true }, "disconnect restores local input");

            await using var viewer = await Remote.Open(connection, ct);
            await viewer.Call(new Request(ViewerRegistry.Register, Text: "Viewer", FollowDesktopControl: true), ct);
            await viewer.Call(new Request(ControlLease.Claim), ct);
            lock (host.inputGate)
                host.control.Owner!.Activity -= (long)((ControlLease.Timeout.TotalSeconds + 1) * Stopwatch.Frequency);
            Check(!await Paused() && block is { Restored: true }, "lease timeout restores local input");

            Volatile.Write(ref enabled, false);
            await viewer.Call(new Request(ControlLease.Claim), ct);
            Check(!await Paused(), "the host can opt out of pausing local input");
            await viewer.Call(new Request(ControlLease.Release), ct);
            Volatile.Write(ref enabled, true);

            await viewer.Call(new Request(ControlLease.Claim), ct);
            lock (host.inputGate) block!.Interrupted = true;
            var poll = await viewer.Call(new Request(ControlLease.Poll), ct);
            Check(!poll.GetProperty("granted").GetBoolean() && block is { Restored: true },
                "a native interruption restores local input and revokes the lease");
            await viewer.Call(new Request(ControlLease.Claim), ct);
            Volatile.Write(ref desktop, "Winlogon");
            poll = await viewer.Call(new Request(ControlLease.Poll), ct);
            Check(!poll.GetProperty("granted").GetBoolean() && block is { Restored: true },
                "a secure desktop switch revokes a paused lease even for a desktop-following viewer");
            try
            {
                await viewer.Call(new Request(ControlLease.Claim), ct);
                Check(false, "remote control must stay released on the emergency desktop");
            }
            catch (InvalidOperationException ex) when (ex.Message.StartsWith("The host user took back control.", StringComparison.Ordinal))
            {
                Check(!await Paused(), "remote control stays released on the emergency desktop");
            }

            async Task<bool> Paused() => (await observer.Call(new Request("status"), ct)).GetProperty("localInputPaused").GetBoolean();
        }
        finally
        {
            stop.Cancel();
            if (hosting is not null) await hosting;
            var fixture = new DirectoryInfo(root);
            if (fixture.Exists && string.Equals(fixture.Parent?.FullName, temp.FullName.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) &&
                !fixture.Attributes.HasFlag(FileAttributes.ReparsePoint))
                fixture.Delete(recursive: true);
        }
    }
}
