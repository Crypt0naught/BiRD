using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class HostConnectionDiagnosticsSelfTest
{
    internal static async Task Run()
    {
        int checks = 0;
        void Check(bool ok, string name) { if (!ok) throw new Exception(name); checks++; Console.WriteLine("PASS " + name); }
        const string secret = "synthetic-private-address-token-path";
        foreach (var (error, expected) in new (Exception, string)[] {
            (new EndOfStreamException(secret), "EndOfStream"), (new IOException(secret), "Io"),
            (new SocketException(10054), "Socket"), (new AuthenticationException(secret), "Authentication"),
            (new OperationCanceledException(secret), "Cancellation"), (new JsonException(secret), "Json"),
            (new InvalidDataException(secret), "InvalidData"), (new InvalidOperationException(secret), "InvalidOperation"),
            (new UnauthorizedAccessException(secret), "Unauthorized"), (new ExternalException(secret), "External"),
            (new COMException(secret), "Com"), (new Exception(secret), "Other") })
        {
            var result = HostConnectionDiagnostics.Describe(true, false, HostConnectionChannel.Video, error)!;
            Check(result.Exception == expected && !JsonSerializer.Serialize(result).Contains(secret), "fixed " + expected + " classification excludes raw input");
        }
        Check(HostConnectionDiagnostics.Describe(false, false, HostConnectionChannel.Session, new IOException(secret)) is null,
            "preauthentication identity probes remain silent");
        Check(HostConnectionDiagnostics.Describe(true, true, HostConnectionChannel.Video, new OperationCanceledException()) is null,
            "service or connection shutdown cancellation remains silent");
        Check(HostConnectionDiagnostics.Describe(true, false, HostConnectionChannel.Video,
            new IOException("Viewer fell behind the shared stream; reconnecting."))!.Reason == "SharedStreamBehind", "shared-stream lag has its own fixed reason");
        Check(HostConnectionDiagnostics.Describe(true, false, HostConnectionChannel.Video,
            new IOException("Viewer fell behind the shared stream; reconnecting." + secret))!.Reason == "Unspecified", "messages must match the entire fixed literal");
        var snapshot = new HostConnectionDiagnostics.StreamSnapshot(60, 1920, 1088, 12, 3);
        var lag = HostConnectionDiagnostics.Describe(true, false, HostConnectionChannel.Video, new HostConnectionDiagnostics.SharedStreamBehind(snapshot))!;
        Check(lag.Reason == "SharedStreamBehind" && lag.Stream == snapshot && lag.Exception == "Io",
            "shared-history failure retains only numeric dimensions cadence retention and missed-frame distance");
        Check(HostConnectionDiagnostics.Describe(true, false, HostConnectionChannel.Video,
            new InvalidOperationException(secret, new Win32Exception(5)))!.NativeError == 5, "only a numeric native error survives exception wrapping");
        Check(HostConnectionDiagnostics.RequestChannel(secret) == HostConnectionChannel.Other &&
            HostConnectionDiagnostics.RequestChannel(TypingPreviewStream.Operation) == HostConnectionChannel.TypingPreview &&
            HostConnectionDiagnostics.RequestChannel(VideoStream.Operation) == HostConnectionChannel.Video, "request operations map to fixed channel enums");
        string root = Path.Combine(Path.GetTempPath(), "brd-connection-diagnostics-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "connection-diagnostics.jsonl");
            await File.WriteAllTextAsync(path, new string('x', HostConnectionDiagnostics.MaximumFileBytes));
            await using (var sink = new HostConnectionDiagnostics(root))
                for (int i = 0; i < 1000; i++) sink.Report(true, false, HostConnectionChannel.Video, new IOException(secret));
            var lines = await File.ReadAllLinesAsync(path);
            Check(lines.Length == 1 && !lines[0].Contains(secret), "repeated failures are rate limited and queued without raw messages");
            using (var parsed = JsonDocument.Parse(lines[0]))
                Check(parsed.RootElement.GetProperty("Channel").GetString() == "Video", "service sink writes structured channel metadata");
            Check(new FileInfo(path).Length <= HostConnectionDiagnostics.MaximumFileBytes &&
                new FileInfo(Path.Combine(root, "connection-diagnostics.previous.jsonl")).Length <= HostConnectionDiagnostics.MaximumFileBytes,
                "two fixed log files retain at most 256 KiB");
            string firstId = Guid.NewGuid().ToString("N"), secondId = Guid.NewGuid().ToString("N");
            await using (var sink = new HostConnectionDiagnostics(root))
            {
                var failure = HostConnectionDiagnostics.Describe(true, false, HostConnectionChannel.Video, new IOException(secret))!;
                sink.Enqueue(failure with { DiagnosticId = firstId });
                sink.Enqueue(failure with { DiagnosticId = secondId });
            }
            string correlated = await File.ReadAllTextAsync(path);
            Check(correlated.Contains(firstId) && correlated.Contains(secondId),
                "distinct media connections retain correlation records inside the normal two-second dedupe interval");
            Check(!HostConnectionDiagnostics.IsPublicDiagnosticId(secret) && HostConnectionDiagnostics.IsPublicDiagnosticId(firstId),
                "only fixed lowercase hexadecimal public nonces qualify for correlation");
            await using (var sink = new HostConnectionDiagnostics(root))
            {
                sink.ReportAudio(HostConnectionDiagnostics.AudioEvent.CaptureDiscontinuity, new(Discontinuities: 2), 0, firstId);
                sink.ReportAudio(HostConnectionDiagnostics.AudioEvent.ViewerQueueDrops, new(QueueOverruns: 3, StalePackets: 1, CaptureId: firstId), 0, secondId);
                sink.ReportAudio(HostConnectionDiagnostics.AudioEvent.CaptureReopenFailed, new(CaptureId: secret), 0, secret);
            }
            lines = await File.ReadAllLinesAsync(path);
            using var sourceTiming = JsonDocument.Parse(lines[^3]);
            using var viewerTiming = JsonDocument.Parse(lines[^2]);
            Check(sourceTiming.RootElement.GetProperty("Reason").GetString() == "CaptureDiscontinuity" &&
                sourceTiming.RootElement.GetProperty("Audio").GetProperty("Discontinuities").GetInt32() == 2 &&
                viewerTiming.RootElement.GetProperty("Reason").GetString() == "ViewerQueueDrops" &&
                viewerTiming.RootElement.GetProperty("Audio").GetProperty("CaptureId").GetString() == firstId &&
                viewerTiming.RootElement.GetProperty("Audio").GetProperty("QueueOverruns").GetInt32() == 3 &&
                !lines[^1].Contains(secret), "source and viewer audio timing records correlate through a public capture ID and omit invalid IDs");
            string missing = Path.Combine(root, "absent");
            await using (var sink = new HostConnectionDiagnostics(missing)) sink.Report(true, false, HostConnectionChannel.Video, new IOException(secret));
            Check(!Directory.Exists(missing), "unwritable diagnostics fail silently without creating directories or retrying connections");
        }
        finally { foreach (string file in Directory.GetFiles(root)) File.Delete(file); Directory.Delete(root); }
        Console.WriteLine($"Host connection diagnostics tests passed: {checks}; synthetic exceptions and temporary files only.");
    }
}
