using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal sealed class CloudConnectionException(Exception? inner) : IOException(inner is null
    ? "No cloud relay is configured." : "The configured cloud relay could not open a channel.", inner)
{
    internal bool Retryable => InnerException is not null && CanRetry(InnerException);

    internal static bool CanRetry(Exception cause) => cause is not RelayUpgradeException
        { Status: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound };
}

internal sealed class HostIdentityException(Exception inner) : AuthenticationException("The host certificate does not match the saved connection.", inner);
internal sealed class HostAccessException(Exception inner) : InvalidOperationException("Authentication failed. The computer rejected the saved access key.", inner);

public sealed record ConnectionIssue(string Title, string Detail)
{
    public static ConnectionIssue Describe(Exception failure) => failure switch
    {
        HostIdentityException => new("Identity mismatch", "The computer presented a different identity than the one saved here. Get a fresh pairing from the computer’s administrator."),
        HostAccessException => new("Access rejected", "The computer rejected the desktop access key. Ask the computer’s administrator for a current pairing."),
        AuthenticationException => new("Secure connection failed", "BiRD could not establish a secure connection to the computer."),
        CloudConnectionException { InnerException: RelayUpgradeException { Status: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } } =>
            new("Relay access rejected", "The cloud relay rejected this enrollment. The saved access may have been replaced or revoked."),
        CloudConnectionException { InnerException: RelayUpgradeException { Status: HttpStatusCode.NotFound } } =>
            new("Relay address not found", "Check the relay address under Routing."),
        CloudConnectionException { InnerException: RelayUpgradeException { Status: HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests } } =>
            new("Relay unavailable", "The cloud relay reported that it was unavailable or at capacity."),
        CloudConnectionException { InnerException: null } => new("No relay configured", "Add a cloud relay under Routing or use a direct connection."),
        CloudConnectionException { InnerException: RelayChannelUnavailableException } => new("No relay channel", "The relay closed the connection before it could join the computer. Check that the computer is running BiRD and is checked in."),
        CloudConnectionException { InnerException: OperationCanceledException } => new("Relay timed out", "The cloud relay did not finish opening a channel to the computer."),
        CloudConnectionException => new("Cloud connection failed", "The cloud relay could not open a channel to the computer. Check the relay and the computer’s check-in."),
        ProxyDeniedException => new("Proxy blocked connection", "The network proxy did not allow the direct connection."),
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => new("Direct connection refused", "The address rejected the connection. Check that BiRD Server is listening on the saved port."),
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } => new("Computer address not found", "Check the computer name or address in the saved connection."),
        SocketException { SocketErrorCode: SocketError.TimedOut } => new("Direct connection timed out", "The computer did not answer at its saved address and port."),
        SocketException => new("Direct connection failed", "The computer could not be reached at its saved address and port."),
        VideoStartupTimeoutException => new("No video received", "The computer authenticated, but did not send a video frame in time."),
        VideoDetailUnavailableException => new("High-detail video unavailable", "The computer could not start high-detail video."),
        HevcDecodeException => new("Video could not be decoded", "The viewer could not play the H.265 stream."),
        InvalidOperationException { Message: "This host needs an update to stream H.264." } => new("Host update needed", "Update BiRD Server on the computer to enable video streaming."),
        InvalidOperationException { Message: "No compatible low-latency video decoder is available." } => new("No compatible decoder", "Enable H.264 or H.265 decoding on the viewer computer."),
        TimeoutException { InnerException: { } inner } => Describe(inner),
        TimeoutException or OperationCanceledException => new("Connection timed out", "The connection did not finish in time."),
        ArgumentException or JsonException => new("Invalid connection settings", "Check the saved address and routing settings or import a current pairing."),
        _ => new("Connection interrupted", "BiRD lost the connection to the computer. Check that it is running and reachable.")
    };

    public static string RouteName(Connection connection) => connection.Route switch
    {
        "cloud" => "Cloud only",
        "local-first" => "Local first",
        _ => "Direct only"
    };
}
