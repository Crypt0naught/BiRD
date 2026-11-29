namespace BetterRemoteDesktop;

internal enum HostFailurePhase { Connection, Capture, FormatWrite, PayloadWrite, ReceiptRead, AuthValidation }
internal enum HostStopCause { None, ServiceShutdown, ConnectionCancellation, AuthValidationRejected, AuthValidationUnavailable }
internal enum SeedValidationOutcome { Accepted, Rejected, Unavailable }

// A public, non-authorizing nonce correlates the first failure with a client's hello.
// Concurrent receipt failure is recorded before secondary write errors obscure it.
internal sealed class HostConnectionTrace(Action<HostConnectionDiagnostics.Failure>? report,
    CancellationToken serviceStop, CancellationToken connectionStop)
{
    private int reported;
    internal string DiagnosticId { get; } = Guid.NewGuid().ToString("N");
    internal bool Authenticated { get; set; }
    internal HostConnectionChannel Channel { get; set; }

    internal void Failure(HostFailurePhase phase, Exception error, bool deadlineExpired = false)
    {
        if (!Authenticated || Interlocked.CompareExchange(ref reported, 1, 0) != 0) return;
        var cause = serviceStop.IsCancellationRequested ? HostStopCause.ServiceShutdown :
            connectionStop.IsCancellationRequested ? HostStopCause.ConnectionCancellation : HostStopCause.None;
        var failure = HostConnectionDiagnostics.Describe(true, false, Channel, error)! with
        {
            Phase = phase.ToString(), StopCause = cause.ToString(), DiagnosticId = DiagnosticId,
            DeadlineExpired = deadlineExpired && cause == HostStopCause.None
        };
        report?.Invoke(failure);
    }

    internal void AuthorizationFailure(SeedValidationOutcome outcome)
    {
        if (!Authenticated || serviceStop.IsCancellationRequested || connectionStop.IsCancellationRequested ||
            outcome == SeedValidationOutcome.Accepted || Interlocked.CompareExchange(ref reported, 1, 0) != 0) return;
        var cause = outcome == SeedValidationOutcome.Rejected ? HostStopCause.AuthValidationRejected : HostStopCause.AuthValidationUnavailable;
        report?.Invoke(new(DateTimeOffset.UtcNow, Channel.ToString(), "Authorization", cause.ToString(), 0, null,
            Phase: HostFailurePhase.AuthValidation.ToString(), StopCause: cause.ToString(), DiagnosticId: DiagnosticId));
    }
}
