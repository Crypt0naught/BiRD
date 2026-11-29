using System.Runtime.CompilerServices;

namespace BetterRemoteDesktop;

public sealed record CodexToolCall(string Id, string Source, string Tool, string? Thread = null)
{
    public bool Valid() => Guid.TryParse(Id, out _) && Source is "mcp" or "cli" && Tool is { Length: > 0 and <= 80 } &&
        char.IsAsciiLetter(Tool[0]) && Tool.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') &&
        (Thread is null || Guid.TryParse(Thread, out _));
}

// One invocation can use several authenticated channels. Each receives the same
// opaque ID once, so reconnects and reporting heartbeats cannot manufacture tools.
internal sealed class CodexToolScope : IDisposable
{
    private sealed class Marker { internal int Taken; }
    private static readonly AsyncLocal<CodexToolScope?> current = new();
    private readonly CodexToolScope? previous;
    private readonly ConditionalWeakTable<Remote, Marker> hosts = new();
    private int nestTaken;
    private CodexToolCall call;
    private CodexToolScope(string source, string tool)
    {
        call = new(Guid.NewGuid().ToString("N"), source, tool);
        if (source == "cli" && Guid.TryParse(Environment.GetEnvironmentVariable("CODEX_THREAD_ID"), out var thread) && thread != Guid.Empty)
            call = call with { Thread = thread.ToString() };
        if (!call.Valid()) throw new ArgumentException("Invalid tool identity.");
        previous = current.Value;
        current.Value = this;
    }
    internal static CodexToolScope Begin(string source, string tool) => new(source, tool);
    internal void Thread(string thread) => call = call with { Thread = Guid.Parse(thread).ToString() };
    internal static CodexToolCall? ForHost(Remote host)
    {
        var scope = current.Value;
        return scope is not null && Interlocked.Exchange(ref scope.hosts.GetValue(host, _ => new Marker()).Taken, 1) == 0 ? scope.call : null;
    }
    internal static CodexToolCall? ForNest()
    {
        var scope = current.Value;
        return scope is not null && Interlocked.Exchange(ref scope.nestTaken, 1) == 0 ? scope.call : null;
    }
    public void Dispose() => current.Value = previous;
}
