namespace BetterRemoteDesktop;

public sealed record HardwareEncoderStatus(bool Recovering, int Failures, string? FailurePhase,
    int? HResult, DateTimeOffset? LastFailure, string? Backend);
