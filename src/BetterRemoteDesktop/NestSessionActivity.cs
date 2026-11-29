namespace BetterRemoteDesktop;

public static class NestSessionActivity
{
    // Input/video/file channels and route copies share one logical user connection.
    public static Func<CancellationToken, Task> Once(Func<CancellationToken, Task> report)
    {
        int attempted = 0;
        return async ct =>
        {
            if (Interlocked.Exchange(ref attempted, 1) != 0) return;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            try { await report(deadline.Token); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or OperationCanceledException or
                UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or ArgumentException)
            { /* Independently authenticated desktops stay open; no automatic credential recovery or retry. */ }
        };
    }
}
