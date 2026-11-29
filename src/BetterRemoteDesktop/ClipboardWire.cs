using System.Diagnostics;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class ClipboardWire
{
    internal const string Info = "clipboard-info", Get = "clipboard-get", Put = "clipboard-put";
    internal const string Screen = "clipboard-print-screen", Window = "clipboard-print-window", View = "clipboard-print-view";
    internal static readonly TimeSpan ScreenshotTransferTimeout = TimeSpan.FromMinutes(2);
    internal static bool IsCapture(string operation) => operation is Screen or Window or View;
    internal static async Task Send(Stream wire, ClipboardBundle bundle, CancellationToken ct, Action? check = null)
    {
        bundle.Offer.Validate();
        for (int i = 0; i < bundle.Streams.Length; i++)
            await Copy(bundle.Streams[i], wire, bundle.Offer.Parts[i].Length, ct, check);
    }
    internal static async Task<ClipboardBundle> Receive(Stream wire, ClipboardOffer offer, CancellationToken ct, Action? check = null)
    {
        offer.Validate();
        string? directory = null;
        var streams = new List<Stream>();
        try
        {
            if (offer.Kind == "files") directory = ClipboardDisk.AsUser(() => ClipboardDisk.NewDirectory(offer.Parts.Sum(p => p.Length)));
            foreach (var part in offer.Parts)
            {
                Stream target = directory is null ? new MemoryStream(checked((int)part.Length)) :
                    ClipboardDisk.AsUser(() => new FileStream(Path.Combine(directory, part.Name), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read));
                streams.Add(target);
                await Copy(wire, target, part.Length, ct, check);
                await target.FlushAsync(ct); target.Position = 0;
                if (directory is not null)
                {
                    target.Dispose();
                    streams[^1] = ClipboardDisk.AsUser(() => new FileStream(Path.Combine(directory, part.Name), FileMode.Open, FileAccess.Read, FileShare.Read));
                }
            }
            return new(offer, streams.ToArray(), directory);
        }
        catch
        {
            foreach (var stream in streams) stream.Dispose();
            if (directory is not null) ClipboardDisk.AsUser(() => { ClipboardDisk.DeleteFlatDirectory(directory); return true; });
            throw;
        }
    }
    private static async Task Copy(Stream source, Stream destination, long length, CancellationToken ct, Action? check)
    {
        byte[] buffer = new byte[65536];
        long last = 0;
        while (length > 0)
        {
            if (last == 0 || Stopwatch.GetElapsedTime(last).TotalSeconds >= 1) { check?.Invoke(); last = Stopwatch.GetTimestamp(); }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromSeconds(15));
            int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)), deadline.Token);
            if (read == 0) throw new EndOfStreamException("Clipboard transfer ended early.");
            await destination.WriteAsync(buffer.AsMemory(0, read), deadline.Token); length -= read;
        }
        check?.Invoke();
    }
}

public sealed partial class Remote
{
    internal bool SupportsClipboard { get; private set; }
    internal bool SupportsSharedClipboard { get; private set; }
    internal string? ScreenshotKey { get; private set; }
    internal async Task<uint> SendClipboard(ClipboardBundle bundle, CancellationToken ct)
    {
        if (SupportsTransferResume && bundle.Offer.Kind == "files")
            return await ResumableTransfer.Upload(savedConnection!, bundle, "clipboard-put", ct, initial: this);
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct); setup.CancelAfter(TimeSpan.FromSeconds(15));
        await Call(new Request(ClipboardWire.Put), setup.Token);
        await Wire.Write(ssl!, bundle.Offer, setup.Token);
        // The receiver acknowledges validation/allocation before accepting content bytes.
        await ReadResult(setup.Token);
        await ClipboardWire.Send(ssl!, bundle, ct);
        using var receipt = CancellationTokenSource.CreateLinkedTokenSource(ct); receipt.CancelAfter(TimeSpan.FromSeconds(15));
        return (await ReadResult(receipt.Token)).GetProperty("revision").GetUInt32();
    }
    internal async Task<ClipboardBundle> GetClipboard(CancellationToken ct, Request? request = null)
    {
        if (SupportsTransferResume && request is null)
            return await ResumableTransfer.Download(savedConnection!, "clipboard-get", "", ct, initial: this);
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct); setup.CancelAfter(TimeSpan.FromSeconds(15));
        var offer = (await Call(request ?? new Request(ClipboardWire.Get), setup.Token)).Deserialize<ClipboardOffer>(Wire.Json)
            ?? throw new InvalidDataException("Missing clipboard manifest.");
        if (request is not null && ClipboardWire.IsCapture(request.Op) && offer.Kind != "image")
            throw new InvalidDataException("The host did not return a screenshot.");
        return await ClipboardWire.Receive(ssl!, offer, ct);
    }
}

public sealed partial class Host
{
    private object ClipboardPermission(ControlLease.Session session, long generation)
    {
        return OnDesktop(() =>
        {
            if (synthetic) throw new InvalidOperationException("Clipboard disabled on synthetic test host.");
            if (consoleDesktop is not null && !string.Equals(activeDesktop, "Default", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Clipboard sharing pauses on Windows sign-in and UAC screens.");
            NativeClipboard.RequireNormalDesktop();
            lock (inputGate)
            {
                ExpireControl();
                // Clipboard sharing is independent of the mouse/keyboard lease.
                // This method is reached only after connection authentication.
                control.Heartbeat(session);
            }
            return true;
        }, generation);
    }
    private async Task ServeClipboard(Stream stream, Request request, ControlLease.Session session, long generation, CancellationToken ct)
    {
        void Check() => ClipboardPermission(session, generation);
        ClipboardBundle? outgoing = null;
        uint expected = 0;
        try
        {
            OnDesktop(() =>
            {

                lock (inputGate)
                {
                    Check();
                    if (request.Op == ClipboardWire.Get)
                    {
                        viewerRegistry.RecordObservation(session, "clipboard read");
                        outgoing = NativeClipboard.Capture();
                    }
                    else expected = NativeClipboard.Revision;
                }
                return true;
            }, generation);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.ExternalException or OperationCanceledException)
        {
            outgoing?.Dispose();
            if (!ct.IsCancellationRequested) await Wire.Write(stream, new Reply(false, ex.Message), ct);
            return;
        }
        if (outgoing is not null)
        {
            using var activity = outgoing.Offer.Kind == "files" ? TrackFileTransfer(session) : null;
            using (outgoing)
            {
                await Wire.Write(stream, new Reply(true, Data: outgoing.Offer), ct);
                await ClipboardWire.Send(stream, outgoing, ct, Check);
            }
            return;
        }
        await Wire.Write(stream, new Reply(true, Data: new { ready = true }), ct);
        ClipboardOffer offer;
        try
        {
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct); setup.CancelAfter(TimeSpan.FromSeconds(15));
            offer = await Wire.Read<ClipboardOffer>(stream, 65536, setup.Token); offer.Validate();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or OverflowException)
        { await Wire.Write(stream, new Reply(false, ex.Message), ct); return; }
        using var incomingActivity = offer.Kind == "files" ? TrackFileTransfer(session) : null;
        await Wire.Write(stream, new Reply(true, Data: new { ready = true }), ct);
        using var incoming = await ClipboardWire.Receive(stream, offer, ct, Check);
        Reply reply;
        try
        {
            uint revision = OnDesktop(() =>
            {
                lock (inputGate) { Check(); return NativeClipboard.Apply(incoming, expected); }
            }, generation);
            reply = new(true, Data: new { revision });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException)
        { reply = new(false, ex.Message); }
        await Wire.Write(stream, reply, ct);
    }
}
