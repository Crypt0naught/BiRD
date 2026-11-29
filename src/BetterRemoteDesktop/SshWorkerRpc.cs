using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BetterRemoteDesktop;

// Only a complete, bounded negative worker response is a reusable denial.
internal sealed class SshWorkerRequestDeniedException : UnauthorizedAccessException
{
    internal SshWorkerRequestDeniedException() : base("SSH request denied.") { }
}

// One private inherited pipe has one serialized reader/writer. A canceled or
// uncertain exchange permanently retires this channel; it is never resynchronized
// by interpreting a late reply as the next request's response.
internal sealed class SshWorkerRpc
{
    private readonly TextWriter input;
    private readonly TextReader output;
    private readonly Action checkSession, retireOwnedWorker;
    private readonly Func<bool> available;
    private readonly TimeSpan timeout;
    private readonly SemaphoreSlim gate = new(1);
    private readonly CancellationTokenSource unavailableStop = new();
    private readonly object ioSync = new();
    private TaskCompletionSource ioDrained = CompletedSignal();
    private int unavailable, retirementRequested, pendingIo;
    private Exception? retirementFailure;

    internal bool IsUnavailable => Volatile.Read(ref unavailable) != 0;
    internal bool RetirementRequested => Volatile.Read(ref retirementRequested) != 0;
    // Task accounting only: zero does not prove worker/process termination.
    internal int PendingIoCount => Volatile.Read(ref pendingIo);
    internal Exception? RetirementFailure => Volatile.Read(ref retirementFailure);

    private static TaskCompletionSource CompletedSignal()
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        signal.SetResult();
        return signal;
    }

    // Call only after invalidation. Taking the exchange gate first ensures the
    // current exchange can no longer register another returned IO task.
    internal async Task WaitForPendingIoAsync(CancellationToken ct)
    {
        if (!IsUnavailable) throw new InvalidOperationException("Invalidate before draining SSH IO.");
        await gate.WaitAsync(ct).ConfigureAwait(false);
        Task drained;
        try { lock (ioSync) drained = ioDrained.Task; }
        finally { gate.Release(); }
        await drained.WaitAsync(ct).ConfigureAwait(false);
    }

    internal SshWorkerRpc(TextWriter input, TextReader output, Action checkSession,
        Action retireOwnedWorker, Func<bool> available, TimeSpan timeout)
    {
        this.input = input ?? throw new ArgumentNullException(nameof(input));
        this.output = output ?? throw new ArgumentNullException(nameof(output));
        this.checkSession = checkSession ?? throw new ArgumentNullException(nameof(checkSession));
        this.retireOwnedWorker = retireOwnedWorker ?? throw new ArgumentNullException(nameof(retireOwnedWorker));
        this.available = available ?? throw new ArgumentNullException(nameof(available));
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromSeconds(10)) throw new ArgumentOutOfRangeException(nameof(timeout));
        this.timeout = timeout;
    }

    internal async Task<JsonElement> ExchangeAsync(string line, CancellationToken ct)
    {
        if (line is null || line.Length > 60000 || line.Contains('\r') || line.Contains('\n'))
            throw new InvalidDataException("Invalid SSH worker request line.");
        if (IsUnavailable) throw new IOException("SSH worker unavailable.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, unavailableStop.Token);
        deadline.CancelAfter(timeout);
        // A caller canceled while queued owns no pipe operation and must not
        // retire the different request which currently holds this gate.
        await gate.WaitAsync(deadline.Token).ConfigureAwait(false);
        try
        {
            if (IsUnavailable || !available()) throw new IOException("SSH worker unavailable.");
            deadline.Token.ThrowIfCancellationRequested();
            checkSession();
            deadline.Token.ThrowIfCancellationRequested();
            await AwaitIo(input.WriteLineAsync(line.AsMemory(), deadline.Token), deadline.Token).ConfigureAwait(false);
            await AwaitIo(input.FlushAsync(deadline.Token), deadline.Token).ConfigureAwait(false);
            var chars = new char[1];
            var reply = new StringBuilder();
            while (reply.Length <= 65536)
            {
                int read = await AwaitIo(output.ReadAsync(chars.AsMemory(), deadline.Token).AsTask(), deadline.Token).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException();
                if (chars[0] == '\n') break;
                reply.Append(chars[0]);
            }
            if (reply.Length > 65536) throw new InvalidDataException("SSH worker reply too large.");
            using var parsed = JsonDocument.Parse(reply.ToString());
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Invalid SSH worker response.");
            int statusCount = 0;
            foreach (var property in parsed.RootElement.EnumerateObject())
                if (property.NameEquals("ok")) statusCount++;
            if (statusCount != 1 || !parsed.RootElement.TryGetProperty("ok", out var ok) ||
                ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Invalid SSH worker response status.");
            // A completed read can win its race with token cancellation. Neither
            // late success nor late denial is reusable after the deadline.
            var response = parsed.RootElement.Clone();
            deadline.Token.ThrowIfCancellationRequested();
            if (IsUnavailable || !available()) throw new IOException("SSH worker unavailable.");
            // Availability checks are synchronous callbacks and may themselves
            // overlap cancellation. Check again after the callback and clone.
            deadline.Token.ThrowIfCancellationRequested();
            if (ok.ValueKind == JsonValueKind.False) throw new SshWorkerRequestDeniedException();
            return response;
        }
        catch (SshWorkerRequestDeniedException) { throw; }
        catch
        {
            RequestRetirement();
            throw;
        }
        finally { gate.Release(); }
    }

    private async Task AwaitIo(Task operation, CancellationToken ct)
    {
        Observe(operation);
        await operation.WaitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    private async Task<T> AwaitIo<T>(Task<T> operation, CancellationToken ct)
    {
        Observe(operation);
        T result = await operation.WaitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return result;
    }

    private void Observe(Task operation)
    {
        if (operation.IsCompleted)
        {
            _ = operation.Exception;
            return;
        }
        lock (ioSync)
        {
            if (pendingIo++ == 0) ioDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _ = operation.ContinueWith(static (completed, state) =>
        {
            var owner = (SshWorkerRpc)state!;
            _ = completed.Exception; // Also observe a late fault after WaitAsync returned.
            lock (owner.ioSync)
            {
                if (--owner.pendingIo == 0) owner.ioDrained.TrySetResult();
            }
        }, this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // The external owner calls this before normal disposal or its own retirement.
    // It never invokes the retirement callback, avoiding Fail -> Invalidate recursion.
    internal void Invalidate() => MarkUnavailable();

    private bool MarkUnavailable()
    {
        if (Interlocked.Exchange(ref unavailable, 1) != 0) return false;
        try { unavailableStop.Cancel(); }
        catch (Exception error) { Interlocked.CompareExchange(ref retirementFailure, error, null); }
        return true;
    }

    private void RequestRetirement()
    {
        if (!MarkUnavailable()) return; // External owner already owns cleanup.
        Interlocked.Exchange(ref retirementRequested, 1);
        try { retireOwnedWorker(); }
        catch (Exception error)
        {
            // Preserve the exchange failure and keep the channel retired. The
            // owner must separately report cleanup failure/unknown termination.
            Interlocked.CompareExchange(ref retirementFailure, error, null);
        }
    }
}
