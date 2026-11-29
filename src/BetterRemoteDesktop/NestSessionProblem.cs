namespace BetterRemoteDesktop;

internal sealed class NestSessionProblem(string code, string message, string action, int? nativeErrorCode = null) : IOException(message)
{
    internal string Code { get; } = code;
    internal string Action { get; } = action;
    internal int? NativeErrorCode { get; } = nativeErrorCode;
}
