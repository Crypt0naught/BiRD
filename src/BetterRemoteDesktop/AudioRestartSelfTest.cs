using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace BetterRemoteDesktop;

internal static class AudioRestartSelfTest
{
    internal static async Task Run()
    {
        await MultipleViewers(fail: false);
        await MultipleViewers(fail: true);
        await StoppedWhileOpening();
        Host.TestAudioRestartAuthorization();
        await Host.TestAudioDesktopIsolation();
    }

    internal static void Check(bool pass, string message)
    { if (!pass) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }

    private static async Task MultipleViewers(bool fail)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var original = new Source(); var replacement = new Source();
        int opens = 0;
        var capture = new AudioCapture(original, () => "fixture", () => { }, null, openCapture: (id, rate) => {
            Check(!original.Disposed && id == "fixture" && rate == AacAudio.Rate, $"replacement opens at {AacAudio.Rate / 1000.0:0.#} kHz before original disposal");
            Interlocked.Increment(ref opens);
            if (fail) throw new COMException("Injected open failure", -1);
            return replacement;
        });
        using var one = capture.Subscribe()!; using var two = capture.Subscribe()!; using var three = capture.Subscribe()!;
        using var slow = capture.Subscribe()!;
        using var a = new Sink(); using var b = new Sink(); using var c = new Sink(); using var blocked = new Sink(true);
        Task[] sends = [one.Send(a, deadline.Token), two.Send(b, deadline.Token), three.Send(c, deadline.Token), slow.Send(blocked, deadline.Token)];
        using var da = new AacAudioDecoder(); using var db = new AacAudioDecoder(); using var dc = new AacAudioDecoder();
        long previous = 0; int decoded = 0;
        // Different client monotonic-clock origins must map every packet to one Host deadline.
        long[] offsets = [0, 73 * TimeSpan.TicksPerMillisecond, -121 * TimeSpan.TicksPerMillisecond];
        var clocks = offsets.Select(offset => new AudioPlayout.Clock(new(offset, 2 * TimeSpan.TicksPerMillisecond))).ToArray();
        async Task ReadEqual(int count)
        {
            for (int i = 0; i < count; i++)
            {
                var packets = await Task.WhenAll(a.Packets.Reader.ReadAsync(deadline.Token).AsTask(),
                    b.Packets.Reader.ReadAsync(deadline.Token).AsTask(), c.Packets.Reader.ReadAsync(deadline.Token).AsTask());
                if (!packets[0].SequenceEqual(packets[1]) || !packets[0].SequenceEqual(packets[2])) throw new Exception("Different viewer packets");
                long timestamp = BinaryPrimitives.ReadInt64BigEndian(packets[0]);
                if (timestamp <= previous) throw new Exception("Restart moved timestamps backwards");
                previous = timestamp;
                var targets = clocks.Select((clock, index) => clock.Target(timestamp) + offsets[index]).ToArray();
                if (targets.Any(target => target != timestamp + 400 * TimeSpan.TicksPerMillisecond)) throw new Exception("Viewers diverged on playout deadline");
                var x = da.Decode(packets[0][12..], timestamp); var y = db.Decode(packets[1][12..], timestamp); var z = dc.Decode(packets[2][12..], timestamp);
                if (x.HasValue != y.HasValue || x.HasValue != z.HasValue) throw new Exception("Decoder readiness diverged");
                if (x is { } value) {
                    if (value.Timestamp != y!.Value.Timestamp || value.Timestamp != z!.Value.Timestamp || !value.Samples.SequenceEqual(y.Value.Samples) || !value.Samples.SequenceEqual(z.Value.Samples)) throw new Exception("Decoded PCM diverged");
                    decoded++;
                }
            }
        }
        try
        {
            await capture.Ready.WaitAsync(deadline.Token);
            long origin = AudioStream.ClockNow + 50 * TimeSpan.TicksPerMillisecond;
            original.Feed(origin, 12);
            await ReadEqual(10);
            if (!fail)
            {
                var result = await capture.Restart().WaitAsync(deadline.Token);
                Check(result.Restarted && result.SourceGeneration == 1 && result.Subscribers == 4 && original.Disposed, "restart completes without removing any of four subscribers");
                // Two overlapping frames from a freshly opened device must not replay old content.
                replacement.Feed(previous - AudioPlayout.FrameTicks(AacAudio.Frames, AacAudio.Rate), 14);
                await ReadEqual(10);
            }
            else
            {
                bool rejected = false;
                try { await capture.Restart().WaitAsync(deadline.Token); } catch (InvalidOperationException) { rejected = true; }
                Check(rejected && !original.Disposed, "opening failure is reported and retains the original capture");
                original.Feed(origin + AudioPlayout.FrameTicks(12L * AacAudio.Frames, AacAudio.Rate), 10);
                await ReadEqual(10);
            }
            bool cooldown = false;
            try { _ = capture.Restart(); } catch (InvalidOperationException) { cooldown = true; }
            Check(cooldown && opens == 1, "restart cooldown prevents repeated device reopen requests");
            Check(!capture.Closed && sends.All(task => !task.IsCompleted) && decoded >= 18, "three persistent decoders stay connected and synchronized across recovery; stalled fourth viewer is isolated");
        }
        finally { capture.Stop(); await Task.WhenAll(sends); }
    }

    private static async Task StoppedWhileOpening()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var original = new Source(); var replacement = new Source();
        var capture = new AudioCapture(original, () => "fixture", () => { }, null, openCapture: (_, _) => {
            entered.Set(); if (!release.Wait(TimeSpan.FromSeconds(5))) throw new InvalidOperationException("Fixture timeout"); return replacement;
        });
        using var viewer = capture.Subscribe()!;
        await capture.Ready.WaitAsync(deadline.Token);
        var restart = capture.Restart();
        try
        {
            if (!entered.Wait(TimeSpan.FromSeconds(5))) throw new Exception("Open did not begin");
            Check(ReferenceEquals(restart, capture.Restart()), "concurrent restart requests coalesce into a single open");
            capture.Stop();
            bool rejected = false;
            try { await restart.WaitAsync(deadline.Token); } catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "stop completes pending restart with an explicit failure");
        }
        finally { release.Set(); capture.Stop(); }
        while (!original.Disposed || !replacement.Disposed) await Task.Delay(5, deadline.Token);
        Check(original.Disposed && replacement.Disposed, "stop during reopen disposes both sources without leaking the replacement");
    }

    internal sealed class Source : IAudioCaptureSource
    {
        private readonly ConcurrentQueue<(long Timestamp, byte[] Samples, bool Discontinuity)> input = new();
        public int SampleRate => AacAudio.Rate;
        public string PlaybackName => "Fixture";
        public string EndpointId => "fixture";
        internal volatile bool Disposed;
        public void Dispose() => Disposed = true;
        public (long Timestamp, byte[] Samples, bool Discontinuity)? Read() => input.TryDequeue(out var packet) ? packet : null;
        internal void Feed(long origin, int count)
        {
            for (int p = 0; p < count; p++) {
                var pcm = new byte[AacAudio.Frames * 4];
                for (int i = 0; i < AacAudio.Frames; i++) {
                    short value = (short)(8000 * Math.Sin((p * AacAudio.Frames + i) * 2 * Math.PI * 440 / AacAudio.Rate));
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4), value);
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4 + 2), value);
                }
                input.Enqueue((origin + AudioPlayout.FrameTicks((long)p * AacAudio.Frames, AacAudio.Rate), pcm, false));
            }
        }
    }
    private sealed class Sink(bool blocked = false) : MemoryStream
    {
        internal readonly Channel<byte[]> Packets = Channel.CreateUnbounded<byte[]>();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        { if (blocked) await Task.Delay(Timeout.Infinite, ct); else Packets.Writer.TryWrite(buffer.ToArray()); }
    }
}

public sealed partial class Host
{
    internal static async Task TestAudioDesktopIsolation()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var worker = new ConsoleDesktop();
        var host = new Host("", IPAddress.Loopback, false, false, false, false, worker);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var blocked = Task.Run(() => worker.Invoke(() =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("Blocked desktop fixture expired");
            return true;
        }));
        AudioCapture? capture = null;
        try
        {
            if (!entered.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException("Desktop worker did not enter fixture");
            await Task.Run(() => host.CheckAudioDesktop(0)).WaitAsync(TimeSpan.FromSeconds(2));
            AudioRestartSelfTest.Check(!blocked.IsCompleted, "normal desktop audio validation completes while desktop work is blocked");
            int checks = 0;
            var source = new AudioRestartSelfTest.Source();
            capture = new AudioCapture(source, () => "fixture", () =>
            {
                host.CheckAudioDesktop(0);
                Interlocked.Increment(ref checks);
            }, null);
            using var subscriber = capture.Subscribe()!;
            await capture.Ready.WaitAsync(deadline.Token);
            while (Volatile.Read(ref checks) < 3) await Task.Delay(10, deadline.Token);
            AudioRestartSelfTest.Check(!blocked.IsCompleted && !capture.Closed,
                "capture keeps checking its desktop across multiple intervals without waiting for video work");
            Interlocked.Increment(ref host.desktopGeneration);
            while (!capture.Closed || !source.Disposed) await Task.Delay(10, deadline.Token);
            AudioRestartSelfTest.Check(capture.Closed && source.Disposed,
                "desktop generation change stops capture and disposes its source with video still blocked");
        }
        finally { capture?.Stop(); release.Set(); await blocked; }

        bool denied = false, enteredVerifier = false;
        try { host.VerifyAudioDesktop(0, () => enteredVerifier = true); }
        catch (DesktopChangedException) { denied = true; }
        AudioRestartSelfTest.Check(denied && !enteredVerifier, "old audio generation is rejected before native desktop access");
        denied = false;
        try { host.VerifyAudioDesktop(1, () => Interlocked.Increment(ref host.desktopGeneration)); }
        catch (DesktopChangedException) { denied = true; }
        AudioRestartSelfTest.Check(denied, "desktop generation transition during validation is rejected");
        foreach (var reason in new[] { "secure desktop", "unavailable desktop" })
        {
            var deniedHost = new Host("", IPAddress.Loopback, false, false, false, false);
            denied = false;
            try { deniedHost.VerifyAudioDesktop(0, () => throw new InvalidOperationException(reason)); }
            catch (IOException) { denied = true; }
            AudioRestartSelfTest.Check(denied, reason + " denial is fatal to audio, not a recoverable device-open failure");
        }
        var sessionHost = new Host("", IPAddress.Loopback, false, false, false, false);
        denied = false;
        try { sessionHost.VerifyAudioDesktop(0, () => throw new ConsoleSessionChangedException()); }
        catch (ConsoleSessionChangedException) { denied = true; }
        AudioRestartSelfTest.Check(denied, "active console session change propagates and stops audio");

        foreach (var failure in new Exception[] { new InvalidOperationException("Secure desktop fixture"),
            new InvalidOperationException("Unavailable desktop fixture"), new ConsoleSessionChangedException() })
        {
            var guardedHost = new Host("", IPAddress.Loopback, false, false, false, false);
            int reject = 0, opens = 0, checks = 0;
            var source = new AudioRestartSelfTest.Source();
            var guarded = new AudioCapture(source, () => "fixture", () =>
            {
                guardedHost.VerifyAudioDesktop(0, () => { if (Volatile.Read(ref reject) != 0) throw failure; });
                Interlocked.Increment(ref checks);
            }, null, openCapture: (_, _) => { Interlocked.Increment(ref opens); return new AudioRestartSelfTest.Source(); });
            using var subscriber = guarded.Subscribe()!;
            try
            {
                await guarded.Ready.WaitAsync(deadline.Token);
                while (Volatile.Read(ref checks) == 0) await Task.Delay(5, deadline.Token);
                Volatile.Write(ref reject, 1);
                denied = false;
                try { await guarded.Restart().WaitAsync(deadline.Token); } catch (InvalidOperationException) { denied = true; }
                while (!guarded.Closed || !source.Disposed) await Task.Delay(5, deadline.Token);
                AudioRestartSelfTest.Check(denied && opens == 0,
                    "injected " + failure.Message + " stops pending restart and disposes capture without opening a replacement");
            }
            finally { guarded.Stop(); }
        }

        foreach (var boundary in new[] { "Winlogon", "unavailable" })
        {
            var transitionHost = new Host("", IPAddress.Loopback, false, false, false, false, worker);
            long generation = transitionHost.OnDesktop(() => transitionHost.desktopGeneration);
            var owner = new ControlLease.Session();
            transitionHost.control.Take(owner);
            transitionHost.focus.Enabled = true;
            using var busy = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            var work = Task.Run(() => worker.Invoke(() =>
            {
                busy.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(4))) throw new TimeoutException("Transition fixture expired");
                return true;
            }));
            try
            {
                if (!busy.Wait(TimeSpan.FromSeconds(2))) throw new TimeoutException("Transition fixture did not enter");
                try { transitionHost.VerifyAudioDesktop(generation, () => throw new InvalidOperationException(boundary)); }
                catch (IOException) { }
                denied = false;
                // The native probe now sees Default again, but the worker has not
                // yet reconciled its earlier off-queue observation.
                try { transitionHost.VerifyAudioDesktop(generation, () => { }); }
                catch (DesktopChangedException) { denied = true; }
                AudioRestartSelfTest.Check(denied && !work.IsCompleted,
                    "Default to " + boundary + " to Default remains fenced while desktop worker is blocked");
            }
            finally { resume.Set(); await work; }
            long nextGeneration = transitionHost.OnDesktop(() => transitionHost.desktopGeneration);
            AudioRestartSelfTest.Check(nextGeneration > generation && transitionHost.control.Owner is null &&
                !transitionHost.focus.Enabled && transitionHost.audioDesktopInvalidation == transitionHost.audioDesktopReconciled,
                "queued reconciliation preserves " + boundary + " boundary, invalidates old generation and resets input");
            denied = false;
            try { transitionHost.CheckAudioDesktop(generation); } catch (DesktopChangedException) { denied = true; }
            transitionHost.CheckAudioDesktop(nextGeneration);
            AudioRestartSelfTest.Check(denied, "only reconciled Default generation can resume audio after " + boundary);
        }
    }

    internal static void TestAudioRestartAuthorization()
    {
        var host = new Host("", IPAddress.Loopback, false, false, false, false);
        var controller = new ControlLease.Session(); var observer = new ControlLease.Session();
        host.control.Take(controller);
        bool denied = false;
        try { host.Handle(new Request(AudioCapture.RestartOperation), observer, null); } catch (InvalidOperationException) { denied = true; }
        AudioRestartSelfTest.Check(denied, "observer cannot restart audio for other viewers");
        denied = false;
        try { host.Handle(new Request(AudioCapture.RestartOperation), controller, null); } catch (InvalidOperationException) { denied = true; }
        AudioRestartSelfTest.Check(denied, "controller receives failure when no shared audio capture exists");
    }
}
