using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace BetterRemoteDesktop;

internal enum HostConnectionChannel { Session, Video, TypingPreview, Audio, Screenshot, Clipboard, Files, Control, Other }

// The installed service deliberately does not enable Host's general text logger:
// its messages can contain authentication metadata. This sink accepts fixed enums.
internal sealed class HostConnectionDiagnostics : IAsyncDisposable
{
    internal const int MaximumFileBytes = 128 * 1024;
    internal sealed record StreamSnapshot(int FrameRate, int Width, int Height, int RetainedFrames, long MissedFrames);
    internal enum AudioEvent { CaptureDiscontinuity, CaptureReadFailed, CaptureOpened, CaptureReopened, CaptureReopenFailed, ViewerQueueDrops, CaptureRestarted, CaptureRestartFailed }
    internal sealed record AudioSnapshot(int Discontinuities = 0, int QueueOverruns = 0, int StalePackets = 0, string? CaptureId = null);
    internal sealed class SharedStreamBehind(StreamSnapshot snapshot) : IOException("Viewer fell behind the shared stream; reconnecting.")
    { internal StreamSnapshot Snapshot { get; } = snapshot; }
    internal sealed record Failure(DateTimeOffset Utc, string Channel, string Exception, string Reason, int HResult, int? NativeError,
        StreamSnapshot? Stream = null, string Phase = "Connection", bool DeadlineExpired = false, string StopCause = "None", string? DiagnosticId = null,
        AudioSnapshot? Audio = null);
    private readonly Channel<Failure> pending = System.Threading.Channels.Channel.CreateBounded<Failure>(new BoundedChannelOptions(32)
        { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Task writer;

    internal HostConnectionDiagnostics(string directory) => writer = Write(directory);

    internal static HostConnectionChannel RequestChannel(string operation) => operation switch
    {
        VideoStream.Operation => HostConnectionChannel.Video,
        TypingPreviewStream.Operation or TypingManualStream.Operation => HostConnectionChannel.TypingPreview,
        AudioStream.Operation or AudioDiagnosticsGrant.Operation or AudioCapture.RestartOperation => HostConnectionChannel.Audio,
        "screenshot" or "screenshot-focused" or ClipboardWire.Screen or ClipboardWire.Window or ClipboardWire.View => HostConnectionChannel.Screenshot,
        ClipboardWire.Get or ClipboardWire.Put or ClipboardWire.Info => HostConnectionChannel.Clipboard,
        FileTransfer.Send or FileTransfer.Receive or FileTransfer.List or UserHandoff.Info or UserHandoff.Send or UserHandoff.Status => HostConnectionChannel.Files,
        ControlLease.Claim or ControlLease.Release or ControlLease.Poll => HostConnectionChannel.Control,
        "status" or BrdHostAbout.Operation or ViewerRegistry.Register => HostConnectionChannel.Session,
        _ => HostConnectionChannel.Other
    };

    internal static Failure? Describe(bool authenticated, bool stopping, HostConnectionChannel channel, Exception error)
    {
        // Identity-only LAN probes and service shutdown remain silent.
        if (!authenticated || stopping) return null;
        string kind = error switch
        {
            EndOfStreamException => "EndOfStream", SocketException => "Socket", AuthenticationException => "Authentication",
            OperationCanceledException => "Cancellation", JsonException => "Json", InvalidDataException => "InvalidData",
            UnauthorizedAccessException => "Unauthorized", InvalidOperationException => "InvalidOperation",
            COMException => "Com", ExternalException => "External", IOException => "Io", _ => "Other"
        };
        // Exact comparisons only; no raw message, exception type, account or path is retained.
        string reason = error.Message switch
        {
            "Viewer fell behind the shared stream; reconnecting." => "SharedStreamBehind",
            "Viewer receipt stream closed." => "ReceiptStreamClosed",
            "Out-of-order video frame receipt." => "ReceiptOutOfOrder",
            "Timed out waiting for the first video frame." => "FirstFrameTimeout",
            "Windows switched desktops. Reconnect to the new desktop." => "DesktopSwitched",
            "Windows switched desktops. Request control again." => "DesktopSwitched",
            "The console session changed." => "ConsoleSessionChanged",
            "The console desktop is unavailable." or "Could not attach to the console desktop." or
                "Could not identify the console desktop." or "Interactive input desktop is unavailable or locked." => "DesktopUnavailable",
            "Desktop duplication failed." or "Desktop duplication output changed format." or
                "Invalid desktop duplication row pitch." => "CaptureUnavailable",
            "The FWZ encoder buffered a frame." or "Typing encoder buffered a frame." or
                "The low-latency encoder buffered a frame." => "EncoderBuffered",
            _ => "Unspecified"
        };
        int? native = null;
        Exception? current = error;
        for (int depth = 0; depth < 4 && current is not null; depth++, current = current.InnerException)
        {
            if (current is Win32Exception win32) { native = win32.NativeErrorCode; break; }
        }
        return new(DateTimeOffset.UtcNow, Enum.IsDefined(channel) ? channel.ToString() : "Other", kind, reason, error.HResult, native,
            (error as SharedStreamBehind)?.Snapshot);
    }

    internal void Report(bool authenticated, bool stopping, HostConnectionChannel channel, Exception error)
    {
        if (Describe(authenticated, stopping, channel, error) is { } failure) pending.Writer.TryWrite(failure);
    }

    internal void Enqueue(Failure failure) => pending.Writer.TryWrite(failure);

    internal void ReportAudio(AudioEvent reason, AudioSnapshot? timing, int hresult, string? diagnosticId)
    {
        if (timing?.CaptureId is { } captureId && !IsPublicDiagnosticId(captureId)) timing = timing with { CaptureId = null };
        var phase = reason == AudioEvent.ViewerQueueDrops ? HostFailurePhase.PayloadWrite : HostFailurePhase.Capture;
        Enqueue(new(DateTimeOffset.UtcNow, "Audio", "Timing", reason.ToString(), hresult, null,
            Phase: phase.ToString(), DiagnosticId: diagnosticId, Audio: timing));
    }

    internal static bool IsPublicDiagnosticId(string? value) => value is { Length: 32 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private async Task Write(string directory)
    {
        var recent = new Dictionary<(string Channel, string Exception, string Reason, string Phase, string Cause, bool Deadline), DateTimeOffset>();
        string path = Path.Combine(directory, "connection-diagnostics.jsonl");
        string previous = Path.Combine(directory, "connection-diagnostics.previous.jsonl");
        DateTimeOffset window = default;
        int writes = 0;
        await foreach (var queued in pending.Reader.ReadAllAsync())
        {
            var failure = queued.DiagnosticId is null || IsPublicDiagnosticId(queued.DiagnosticId) ? queued : queued with { DiagnosticId = null };
            var key = (failure.Channel, failure.Exception, failure.Reason, failure.Phase, failure.StopCause, failure.DeadlineExpired);
            bool correlatedMedia = failure.Channel is "Video" or "TypingPreview" or "Audio" && IsPublicDiagnosticId(failure.DiagnosticId);
            if (!correlatedMedia && recent.TryGetValue(key, out var last) && failure.Utc - last < TimeSpan.FromSeconds(2)) continue;
            if (failure.Utc - window >= TimeSpan.FromSeconds(1)) { window = failure.Utc; writes = 0; }
            if (writes >= 8) continue;
            recent[key] = failure.Utc;
            writes++;
            try
            {
                var data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(failure) + "\n");
                if (File.Exists(path) && new FileInfo(path).Length + data.Length > MaximumFileBytes)
                    File.Move(path, previous, overwrite: true);
                using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                await file.WriteAsync(data);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { /* Diagnostics must not fail an authenticated desktop or trigger credential recovery. */ }
        }
    }

    public async ValueTask DisposeAsync() { pending.Writer.TryComplete(); await writer; }
}
