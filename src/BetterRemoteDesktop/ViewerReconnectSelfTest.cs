using System.Threading.Channels;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;

namespace BetterRemoteDesktop;

public sealed partial class Viewer
{
    internal static void TestReconnectControl()
    {
        using var viewer = new Viewer(new Connection("127.0.0.1", 1, "", ""), "Fixture", tabbed: true);
        viewer.supportsControl = true;
        viewer.inputs = Channel.CreateUnbounded<InputWork>();
        viewer.RememberControlForReconnect();
        viewer.RestoreControlAfterReconnect();
        Check(!viewer.inputs.Reader.TryRead(out _), "view-only reconnect never claims control");

        viewer.SetControl(true, true);
        viewer.RememberControlForReconnect();
        viewer.SetControl(false, false);
        viewer.RememberControlForReconnect();
        viewer.RestoreControlAfterReconnect();
        Check(viewer.inputs.Reader.TryRead(out var work) && work.Command.Op == ControlLease.Claim,
            "controller survives failed reconnect attempts and requests only a free lease");
        viewer.RestoreControlAfterReconnect();
        Check(!viewer.inputs.Reader.TryRead(out _), "one recovery claim is queued per connection");

        var lease = new ControlLease(TimeProvider.System);
        var other = new ControlLease.Session();
        var restored = new ControlLease.Session();
        lease.Take(other);
        bool rejected = false;
        try { lease.Take(restored); } catch (InvalidOperationException) { rejected = true; }
        Check(rejected && lease.Owner == other, "recovery cannot displace another controller");
        lease.Drop(other);
        lease.Take(restored);
        Check(lease.Owner == restored, "free control can resume after an interruption");

        viewer.controlCommandPending = false;
        viewer.SetControl(true, true);
        viewer.control.Checked = false;
        viewer.RememberControlForReconnect();
        Check(!viewer.restoreControlAfterReconnect, "explicit release cancels automatic recovery");
        viewer.SetControl(true, true);
        viewer.stop.Cancel();
        viewer.RememberControlForReconnect();
        Check(!viewer.restoreControlAfterReconnect, "closing a viewer cancels recovery intent");
        viewer.inputs = null;

        // Both Windows shells construct this same Viewer. Exercise the production
        // recovery loop against a real loopback socket ending at a worker boundary.
        Task.Run(async () =>
        {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port, attempts = 0, presented = 0;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var worker = Task.Run(async () =>
        {
            for (byte generation = 1; generation <= 2; generation++)
            {
                using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
                using var websocket = WebSocket.CreateFromStream(peer.GetStream(), true, null, Timeout.InfiniteTimeSpan);
                await websocket.SendAsync(new[] { generation }.AsMemory(), WebSocketMessageType.Binary, true, deadline.Token);
                await Task.Delay(30, deadline.Token); // Worker exits without a WebSocket close handshake.
            }
        });
        try
        {
            await VideoReconnect.Run(async (connected, ct) =>
            {
                attempts++;
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port, ct);
                using var stream = new WebSocketStream(WebSocket.CreateFromStream(client.GetStream(), false, null, Timeout.InfiniteTimeSpan));
                var bytes = new byte[1];
                if (await stream.ReadAsync(bytes, ct) != 1) throw new EndOfStreamException();
                connected(); presented++;
                if (bytes[0] == 1 && await stream.ReadAsync(bytes, ct) == 0) throw new EndOfStreamException();
            }, _ => { }, deadline.Token, TimeSpan.FromSeconds(3));
            await worker;
            Check(attempts == 2 && presented == 2, "Windows shared Viewer recovers when a real WebSocket worker exits without its close handshake");
        }
        finally { listener.Stop(); }

        attempts = 0; bool denied = false;
        try
        {
            await VideoReconnect.Run((_, _) =>
            { attempts++; throw new HostIdentityException(new AuthenticationException("fixture identity rejection")); },
                _ => { }, CancellationToken.None);
        }
        catch (HostIdentityException) { denied = true; }
        Check(denied && attempts == 1, "Windows recovery never retries a rejected host identity");

        attempts = 0; using var closed = new CancellationTokenSource(); bool canceled = false;
        try
        {
            await VideoReconnect.Run((_, _) => { attempts++; throw new EndOfStreamException(); },
                _ => closed.Cancel(), closed.Token);
        }
        catch (OperationCanceledException) { canceled = true; }
        Check(canceled && attempts == 1, "closing a Windows desktop cancels worker recovery rather than reopening the tab");
        using var broken = new WebSocketStream(new BrokenWebSocket());
        bool readHandled = false, writeHandled = false, standbyHandled = false;
        try { _ = await broken.ReadAsync(new byte[1].AsMemory()); }
        catch (IOException ex) when (ex.InnerException is WebSocketException) { readHandled = true; }
        try { await broken.WriteAsync(new byte[1].AsMemory()); }
        catch (IOException ex) when (ex.InnerException is WebSocketException) { writeHandled = true; }
        _ = broken.WatchStandby(CancellationToken.None);
        try { _ = await broken.ReadAsync(new byte[1].AsMemory()); }
        catch (IOException ex) when (ex.InnerException is WebSocketException) { standbyHandled = true; }
        Check(readHandled && writeHandled && standbyHandled, "relay receive, send and pending standby errors use the handled I/O path and preserve their cause");

        // Dynamic Cloud Relay standby pool must expand to 12+ concurrent viewer channels while preserving
        // idle standbys, and retire excess workers back down to standbyTarget once sessions close.
        {
            using var poolCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var pairBudget = new SemaphoreSlim(12, 12);
            var releaseAll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int standbyNow = 0, activeNow = 0, peakActive = 0, peakTotal = 0;
            var allPaired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var poolTask = CloudTransport.RunDynamicPoolAsync(standbyTarget: 4, maxTotal: 16, poolCts.Token, async (onPaired, token) =>
            {
                int s = Interlocked.Increment(ref standbyNow);
                int total = s + Volatile.Read(ref activeNow);
                int prev;
                while (total > (prev = Volatile.Read(ref peakTotal)) && Interlocked.CompareExchange(ref peakTotal, total, prev) != prev) { }
                try
                {
                    if (await pairBudget.WaitAsync(Timeout.Infinite, token))
                    {
                        Interlocked.Decrement(ref standbyNow);
                        onPaired();
                        int a = Interlocked.Increment(ref activeNow);
                        while (a > (prev = Volatile.Read(ref peakActive)) && Interlocked.CompareExchange(ref peakActive, a, prev) != prev) { }
                        if (a >= 12) allPaired.TrySetResult();
                        try { await releaseAll.Task.WaitAsync(token); }
                        finally { Interlocked.Decrement(ref activeNow); }
                        return 0;
                    }
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Decrement(ref standbyNow);
                }
                return 0;
            });
            await allPaired.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(120);
            int standbyAtPeak = Volatile.Read(ref standbyNow);
            releaseAll.TrySetResult();
            await Task.Delay(150);
            int standbyAfterDrain = Volatile.Read(ref standbyNow);
            int activeAfterDrain = Volatile.Read(ref activeNow);
            poolCts.Cancel();
            await poolTask.WaitAsync(TimeSpan.FromSeconds(3));
            Check(peakActive == 12 && standbyAtPeak == 4 && peakTotal <= 16 && activeAfterDrain == 0 && standbyAfterDrain == 4,
                $"dynamic Cloud Relay pool scales to 12 concurrent channels with 4 standbys and retires cleanly (peak={peakActive}/{peakTotal}, standbyPeak={standbyAtPeak}, standbyIdle={standbyAfterDrain})");
        }
        }).GetAwaiter().GetResult();

        static void Check(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException(description);
            Console.WriteLine("PASS " + description);
        }
    }

    private sealed class BrokenWebSocket : WebSocket
    {
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override void Dispose() { }
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct) =>
            Task.FromException<WebSocketReceiveResult>(new WebSocketException(WebSocketError.ConnectionClosedPrematurely));
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool endOfMessage, CancellationToken ct) =>
            Task.FromException(new WebSocketException(WebSocketError.ConnectionClosedPrematurely));
    }
}
