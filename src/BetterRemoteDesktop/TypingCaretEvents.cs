using System.Diagnostics;

namespace BetterRemoteDesktop;

// No provider or caret lookup runs inside a WinEvent callback. Invalidation is
// immediate; a bounded, coalesced read primes the existing UIA cache afterwards.
internal sealed partial class TypingCaretEvents : IDisposable
{
    internal interface IPlatform : IDisposable
    {
        bool AttachNormalDesktop();
        IDisposable Subscribe(Action<uint, int, bool> notification);
        void Pump(WaitHandle wake, int milliseconds);
    }
    private readonly Action invalidate;
    private readonly Action<long> refresh;
    private readonly Func<IPlatform> platform;
    private readonly Func<long> clock;
    private readonly object gate = new();
    private readonly AutoResetEvent wake = new(false);
    private Thread? thread;
    private long revision, demandAt;
    private bool demanded, disposed;

    internal TypingCaretEvents(Action invalidate, Action<long> refresh, Func<IPlatform>? platform = null, Func<long>? clock = null, bool consoleSession = false)
    {
        this.invalidate = invalidate;this.refresh = refresh;
        this.platform = platform ?? (() => new WindowsPlatform(consoleSession));this.clock = clock ?? Stopwatch.GetTimestamp;
    }
    // Called only for authenticated optional text-focus requests. No subscribers
    // means no hooks or provider work; a lost/disconnected viewer expires in 2 s.
    internal void Demand(long desktopRevision)
    {
        lock (gate)
        {
            if (disposed) return;
            revision = desktopRevision;demandAt = clock();demanded = true;
            if (thread is null)
            {
                thread = new Thread(Run) { IsBackground = true, Name = "BRD caret events" };
                thread.Start();
            }
            wake.Set();
        }
    }
    private void Run()
    {
        var state = new EventState(invalidate, clock);
        IPlatform? native = null;IDisposable? hooks = null;
        long retryAt = 0;
        try
        {
            native = platform();
            while (true)
            {
                long? desired;
                lock (gate)
                {
                    if (disposed) break;
                    desired = demanded && Stopwatch.GetElapsedTime(demandAt, clock()) < TimeSpan.FromSeconds(2) ? revision : null;
                }
                try
                {
                    bool available = desired is not null && native.AttachNormalDesktop();
                    long? scope = available ? desired : null;
                    if (state.Scope != scope)
                    {
                        hooks?.Dispose();hooks = null;
                        state.Bind(null);
                        if (scope is not null && clock() >= retryAt)
                        {
                            hooks = native.Subscribe((id, obj, related) =>
                            {
                                if (Relevant(id, obj, related)) state.Changed();
                            });
                            state.Bind(scope);
                        }
                    }
                    if (state.TakeRefresh() is { } current)
                    {
                        // Read starts at most one asynchronous UIA query. It does
                        // not wait for that provider or use the input dispatcher.
                        refresh(current);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or
                    System.Runtime.InteropServices.ExternalException)
                {
                    hooks?.Dispose();hooks = null;state.Bind(null);
                    retryAt = clock() + Stopwatch.Frequency;
                }
                native.Pump(wake, state.Pending ? 20 : 100);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or
            System.Runtime.InteropServices.ExternalException)
        {
            // Optional monitoring failure leaves the ordinary bounded reader
            // available. It must not become an unhandled Host thread failure.
            invalidate();
        }
        finally
        {
            // WinEvent removal must run on the installation thread, even after
            // partial registration failure or a desktop/session boundary.
            hooks?.Dispose();state.Bind(null);native?.Dispose();
        }
    }
    internal static bool Relevant(uint id, int obj, bool related) =>
        id is 0x0003 or 0x0020 || // Foreground and input desktop changes.
        id == 0x8014 && related || // TEXTSELECTIONCHANGED belongs to the active target.
        (related || obj == -8) && (id is 0x8000 or 0x8001 or 0x8002 or 0x8003 or 0x8005 or
            0x8006 or 0x8007 or 0x8008 or 0x8009 or 0x800A or 0x800B or 0x800E or 0x8015);
    internal static bool SessionAllowed(uint process, uint activeConsole, bool consoleWorker) =>
        process != 0 && (!consoleWorker || process == activeConsole);

    internal sealed class HookSet : IDisposable
    {
        private readonly List<nint> handles = [];
        private readonly Action<nint> remove;
        private readonly int owner = Environment.CurrentManagedThreadId;
        internal HookSet(Func<uint, uint, nint> install, Action<nint> remove)
        {
            this.remove = remove;
            try
            {
                foreach (var (first, last) in new (uint, uint)[] { (3, 3), (0x20, 0x20), (0x8000, 0x8015) })
                {
                    nint handle = install(first, last);
                    if (handle == 0) throw new System.ComponentModel.Win32Exception();
                    handles.Add(handle);
                }
            }
            catch { Dispose();throw; }
        }
        public void Dispose()
        {
            if (Environment.CurrentManagedThreadId != owner) throw new InvalidOperationException("Caret hooks belong to their message-pump thread.");
            foreach (nint handle in handles) remove(handle);
            handles.Clear();
        }
    }

    public void Dispose()
    {
        Thread? owner;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;owner = thread;wake.Set();
        }
        owner?.Join();wake.Dispose();
    }

    internal sealed class EventState(Action invalidate, Func<long> clock)
    {
        internal long? Scope { get; private set; }
        internal bool Pending { get; private set; }
        private long due;
        internal void Bind(long? scope)
        {
            if (Scope == scope) return;
            Scope = scope;invalidate();Pending = scope is not null;due = clock();
        }
        internal void Changed()
        {
            if (Scope is null) return;
            invalidate();
            // Leading-edge debounce: an endless burst cannot postpone refresh.
            if (!Pending) { due = clock() + Stopwatch.Frequency * 32 / 1000;Pending = true; }
        }
        internal long? TakeRefresh()
        {
            if (!Pending || clock() < due) return null;
            Pending = false;return Scope;
        }
    }
}
