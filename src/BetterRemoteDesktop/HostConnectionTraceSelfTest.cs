using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class HostConnectionTraceSelfTest
{
    internal static async Task Run()
    {
        int checks = 0;
        void Check(bool ok, string label) { if (!ok) throw new Exception(label); checks++; Console.WriteLine("PASS " + label); }
        const string secret = "synthetic-private-token-address-path";
        var records = new List<HostConnectionDiagnostics.Failure>();
        var trace = new HostConnectionTrace(records.Add, default, default) { Authenticated = true, Channel = HostConnectionChannel.Video };
        Check(trace.DiagnosticId.Length == 32 && trace.DiagnosticId.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') &&
            trace.DiagnosticId != new HostConnectionTrace(null, default, default).DiagnosticId, "diagnostic nonce is fresh public fixed-shape data");
        using (var blocked = new BlockedReceipt())
        {
            bool canceled = false;
            try { await VideoStream.ReadReceiptWithTimeout(blocked, 0, default, TimeSpan.FromMilliseconds(20), trace); }
            catch (OperationCanceledException) { canceled = true; }
            Check(canceled && records is [{ Phase: "ReceiptRead", DeadlineExpired: true, StopCause: "None" }],
                "actual receipt deadline records its first phase without changing cancellation behavior");
        }
        trace.Failure(HostFailurePhase.PayloadWrite, new IOException(secret, new SocketException(10053)));
        Check(records.Count == 1 && records[0].DiagnosticId == trace.DiagnosticId,
            "secondary transport abort cannot overwrite the first receipt failure or correlation nonce");
        Check(!JsonSerializer.Serialize(records).Contains(secret), "typed phases and numeric metadata exclude raw exception content");
        records.Clear();
        var probe = new HostConnectionTrace(records.Add, default, default);
        probe.Failure(HostFailurePhase.Connection, new EndOfStreamException(secret));
        Check(records.Count == 0, "preauthentication identity probe closure remains quiet");
        using (var service = new CancellationTokenSource())
        {
            service.Cancel();
            var stopping = new HostConnectionTrace(records.Add, service.Token, default) { Authenticated = true };
            stopping.Failure(HostFailurePhase.ReceiptRead, new OperationCanceledException(secret), true);
            Check(records is [{ StopCause: "ServiceShutdown", DeadlineExpired: false }], "service shutdown is distinct from a local deadline");
        }
        records.Clear();
        using (var session = new CancellationTokenSource())
        {
            bool beforeCancellation = false;
            var authorization = new HostConnectionTrace(f => { beforeCancellation = !session.IsCancellationRequested; records.Add(f); }, default, session.Token)
                { Authenticated = true, Channel = HostConnectionChannel.Video };
            authorization.AuthorizationFailure(SeedValidationOutcome.Unavailable);
            session.Cancel();
            authorization.Failure(HostFailurePhase.Connection, new OperationCanceledException(secret));
            Check(beforeCancellation && records is [{ Phase: "AuthValidation", StopCause: "AuthValidationUnavailable", Reason: "AuthValidationUnavailable" }],
                "validation unavailability is recorded before fail-closed cancellation and survives the outer catch");
        }
        records.Clear();
        var rejected = new HostConnectionTrace(records.Add, default, default) { Authenticated = true };
        rejected.AuthorizationFailure(SeedValidationOutcome.Accepted);
        Check(records.Count == 0, "accepted validation never creates an authorization failure");
        rejected.AuthorizationFailure(SeedValidationOutcome.Rejected);
        Check(records is [{ StopCause: "AuthValidationRejected" }] && !JsonSerializer.Serialize(records).Contains(secret),
            "revocation is a fixed reason distinct from validation unavailability");
        Check(Host.SeedFailureOutcome(new NestRequestFailed(HttpStatusCode.Forbidden, secret)) == SeedValidationOutcome.Rejected &&
            Host.SeedFailureOutcome(new IOException(secret)) == SeedValidationOutcome.Unavailable &&
            Host.SeedFailureOutcome(new OperationCanceledException(secret)) == SeedValidationOutcome.Unavailable,
            "seed failure classification preserves rejection versus fail-closed availability outcomes");
        records.Clear();
        var valid = new HostConnectionTrace(records.Add, default, default) { Authenticated = true };
        using (var receipt = new MemoryStream(new byte[8])) await VideoStream.ReadReceiptWithTimeout(receipt, 0, default, trace: valid);
        Check(records.Count == 0, "successful receipt reading produces no failure diagnostics");
        Console.WriteLine($"Host connection phase checks passed: {checks}; synthetic streams only, no network, GPU or desktop.");
    }

    private sealed class BlockedReceipt : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        { await Task.Delay(Timeout.Infinite, ct); return 0; }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
