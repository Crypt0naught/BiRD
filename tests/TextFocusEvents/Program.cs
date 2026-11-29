global using System.Drawing;
using System.Collections.Concurrent;
using System.Diagnostics;
using BetterRemoteDesktop;

int checks = 0;
void Check(bool value, string name) { if (!value) throw new Exception(name);checks++;Console.WriteLine("PASS " + name); }
void Until(Func<bool> condition)
{
    if (!SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(3))) throw new Exception("Simulated event worker timed out.");
}
long now = Stopwatch.Frequency;
void Advance(int ms) => now += Stopwatch.Frequency * ms / 1000;
int invalidations = 0;
var state = new TypingCaretEvents.EventState(() => invalidations++, () => now);
state.Bind(10);
Check(invalidations == 1 && state.TakeRefresh() == 10, "scope activation schedules a real initial lookup");
state.Changed();
Check(invalidations == 2 && state.TakeRefresh() is null, "event invalidates immediately before deferred lookup");
Advance(20);state.Changed();Advance(12);
Check(state.TakeRefresh() == 10, "move bursts coalesce without indefinitely postponing lookup");
Check(state.TakeRefresh() is null, "unchanged state does not repeat provider work");
state.Changed();state.Bind(null);Advance(40);
Check(state.TakeRefresh() is null && !state.Pending, "desktop loss discards the queued lookup");
int before = invalidations;state.Changed();
Check(invalidations == before, "late events from a removed scope cannot reactivate it");
state.Bind(11);
Check(state.TakeRefresh() == 11, "a new desktop revision cannot reuse the previous lookup scope");
foreach (uint id in new uint[] { 3, 0x20, 0x8005, 0x800B, 0x800E, 0x8015 })
    Check(TypingCaretEvents.Relevant(id, 0, true), $"focus/caret/scroll event {id:X} invalidates related state");
Check(TypingCaretEvents.Relevant(0x8001, -8, false), "destroyed caret still invalidates when its window is already gone");
Check(!TypingCaretEvents.Relevant(0x800B, -9, false) && !TypingCaretEvents.Relevant(0x800C, 0, true), "unrelated pointer and name events do not cause caret queries");
Check(!TypingCaretEvents.SessionAllowed(0, 0, false) && !TypingCaretEvents.SessionAllowed(2, 3, true), "Session 0 and a stale console worker cannot observe focus");
Check(TypingCaretEvents.SessionAllowed(2, 2, true) && TypingCaretEvents.SessionAllowed(4, 2, false), "console workers stay console-scoped while desktop Hosts keep their own session");

var cache = new TypingCaretCache(() => now);
var context = new TypingCaretCache.Context(1, 2, 11);
TypingCaret old = new(new(10, 20, 1, 24), new(0, 0, 500, 500), 1);
var pending = new TaskCompletionSource<TypingCaret?>();int queries = 0;
Task<TypingCaret?> Query() { queries++;return pending.Task; }
cache.Read(context, Query);
var cacheEvents = new TypingCaretEvents.EventState(cache.Invalidate, () => now);cacheEvents.Bind(11);
for (int i = 0; i < 100; i++) { cacheEvents.Changed();cache.Read(context, Query); }
Check(queries == 1, "event storms cannot queue work behind a hung UIA provider");
pending.SetResult(old);
Check(cache.Read(context, Query) is null, "a pre-event asynchronous result cannot revive invalidated coordinates");
pending = new();pending.SetResult(old with { Bounds = new(80, 90, 1, 24) });
Advance(160);cache.Read(context, Query);
Check(cache.Read(context, Query)?.Bounds.X == 80, "a post-event validated lookup can populate the caret cache");

var removed = new List<nint>();int installed = 0;
try { _ = new TypingCaretEvents.HookSet((_, _) => ++installed == 3 ? 0 : installed, removed.Add);throw new Exception("Expected installation failure"); }
catch (System.ComponentModel.Win32Exception) { }
Check(removed.SequenceEqual(new nint[] { 1, 2 }), "partial hook installation releases every successful registration");
removed.Clear();installed = 0;
var hooks = new TypingCaretEvents.HookSet((_, _) => ++installed, removed.Add);
bool rejected = Task.Run(() => { try { hooks.Dispose();return false; } catch (InvalidOperationException) { return true; } }).GetAwaiter().GetResult();
Check(rejected && removed.Count == 0, "another thread cannot remove message-pump hook registrations");
hooks.Dispose();hooks.Dispose();
Check(removed.SequenceEqual(new nint[] { 1, 2, 3 }), "normal hook removal is complete and idempotent");

long workerClock = Stopwatch.GetTimestamp();
var fake = new FakePlatform();var refreshed = new ConcurrentQueue<long>();int factoryCalls = 0, clears = 0;
var watcher = new TypingCaretEvents(() => Interlocked.Increment(ref clears), refreshed.Enqueue,
    () => { Interlocked.Increment(ref factoryCalls);return fake; }, () => Interlocked.Read(ref workerClock));
Check(factoryCalls == 0, "creating a Host watcher does not observe a desktop before authenticated demand");
watcher.Demand(21);Until(() => refreshed.Contains(21));
Check(factoryCalls == 1 && fake.Installs == 1, "first demand creates one dedicated event listener");
fake.Emit(0x800B, -8, true);Until(() => Volatile.Read(ref clears) >= 2);
Check(fake.CallbackThread == fake.Owner && fake.Owner != Environment.CurrentManagedThreadId, "callbacks run on the dedicated registration thread");
Interlocked.Add(ref workerClock, Stopwatch.Frequency * 40 / 1000);fake.Wake();Until(() => refreshed.Count >= 2);
Check(refreshed.Last() == 21, "event worker performs a coalesced safe lookup rather than only dating a cache");
fake.Available = false;fake.Wake();Until(() => fake.Removals == 1);
int calls = refreshed.Count;fake.Emit(0x800B, -8, true);Thread.Sleep(120);
Check(refreshed.Count == calls, "unavailable or secure desktop stops event lookups");
fake.Available = true;watcher.Demand(22);Until(() => refreshed.Contains(22));
Check(fake.Installs == 2 && fake.Removals == 1, "returning desktop revision installs fresh hooks after removing the old set");
Interlocked.Add(ref workerClock, Stopwatch.Frequency * 3);fake.Wake();Until(() => fake.Removals == 2);
Check(refreshed.Count == calls + 1, "expired viewer demand removes hooks without more provider work");
watcher.Demand(23);Until(() => refreshed.Contains(23));watcher.Dispose();watcher.Dispose();
Check(fake.Removals == 3 && fake.Disposed && fake.CleanupThread == fake.Owner, "Host shutdown removes hooks and platform resources on their owning thread");
watcher.Demand(24);
Check(factoryCalls == 1 && fake.Installs == 3, "late demand after shutdown cannot create another listener");

// Exercise text selection through the actual worker callback, cache and delayed
// lookup. A constants-only check would miss a broken dispatch/debounce path.
long selectionClock = Stopwatch.Frequency;
var selectionPlatform = new FakePlatform();var selectionCache = new TypingCaretCache(() => Interlocked.Read(ref selectionClock));
TypingCaret selected = old;int selectionClears = 0, selectionRefreshes = 0, observedX = -1;
Task<TypingCaret?> SelectionQuery() => Task.FromResult<TypingCaret?>(Volatile.Read(ref selected));
using (var selectionWatcher = new TypingCaretEvents(
    () => { selectionCache.Invalidate();Interlocked.Increment(ref selectionClears); },
    _ => { selectionCache.Read(context, SelectionQuery);Volatile.Write(ref observedX, selectionCache.Read(context, SelectionQuery)?.Bounds.X ?? -1);Interlocked.Increment(ref selectionRefreshes); },
    () => selectionPlatform, () => Interlocked.Read(ref selectionClock)))
{
    selectionWatcher.Demand(11);Until(() => Volatile.Read(ref selectionRefreshes) == 1);
    selectionPlatform.Emit(0x8014, 0, false);selectionPlatform.Emit(0x8014, -8, false);
    Until(() => Volatile.Read(ref selectionPlatform.Dispatched) == 2);
    Check(selectionClears == 1 && selectionRefreshes == 1 && selectionCache.Read(context, SelectionQuery)?.Bounds.X == 10,
        "dispatched unrelated text selections leave the cached caret and lookup count unchanged");
    Volatile.Write(ref selected, old with { Bounds = new(80, 90, 1, 24) });
    for (int i = 0; i < 100; i++) selectionPlatform.Emit(0x8014, 0, true);
    Until(() => Volatile.Read(ref selectionPlatform.Dispatched) == 102);
    Check(selectionClears == 101 && selectionRefreshes == 1 && selectionCache.Read(context, SelectionQuery) is null,
        "dispatched text-selection bursts invalidate cached coordinates before the deferred lookup");
    Interlocked.Add(ref selectionClock, Stopwatch.Frequency * 40 / 1000);selectionPlatform.Wake();
    Until(() => Volatile.Read(ref selectionRefreshes) == 2);
    Check(observedX == 80 && selectionRefreshes == 2 && selectionCache.Read(context, SelectionQuery)?.Bounds.X == 80,
        "dispatched text-selection bursts produce one coalesced lookup of the new caret");
}

var failing = new FakePlatform { FailNext = true };
using (var retry = new TypingCaretEvents(() => { }, _ => { }, () => failing))
{
    retry.Demand(30);Until(() => failing.Installs == 1);
    Check(failing.Attempts >= 2 && !failing.Disposed, "hook registration failure degrades safely and retries on the same worker");
}
Check(failing.Disposed && failing.Removals == 1, "registration failure does not bypass later lifecycle cleanup");
var brokenPump = new FakePlatform { FailPump = true };int pumpClears = 0;
using (var optional = new TypingCaretEvents(() => Interlocked.Increment(ref pumpClears), _ => { }, () => brokenPump))
{
    optional.Demand(40);Until(() => brokenPump.Disposed);
    Check(brokenPump.Removals == 1 && pumpClears >= 2, "message-pump failure cleans up and invalidates instead of crashing the Host");
}
Console.WriteLine($"Caret event checks passed: {checks}. Fake Windows events/platform only; no desktop queries, hooks, UI, accounts, input or video.");

sealed class FakePlatform : TypingCaretEvents.IPlatform
{
    private readonly ConcurrentQueue<(uint Id, int Obj, bool Related)> events = new();
    private readonly AutoResetEvent ready = new(false);
    private Action<uint, int, bool>? notification;
    internal volatile bool Available = true, Disposed, FailNext, FailPump;
    internal int Owner, CallbackThread, CleanupThread, Attempts, Installs, Removals, Dispatched;
    public bool AttachNormalDesktop() { Owner = Environment.CurrentManagedThreadId;return Available; }
    public IDisposable Subscribe(Action<uint, int, bool> callback)
    {
        Interlocked.Increment(ref Attempts);
        if (FailNext) { FailNext = false;throw new System.ComponentModel.Win32Exception(); }
        notification = callback;Interlocked.Increment(ref Installs);return new Lease(this);
    }
    internal void Emit(uint id, int obj, bool related) { events.Enqueue((id, obj, related));ready.Set(); }
    internal void Wake() => ready.Set();
    public void Pump(WaitHandle wake, int milliseconds)
    {
        if (FailPump) throw new System.ComponentModel.Win32Exception();
        WaitHandle.WaitAny([wake, ready], milliseconds);
        while (events.TryDequeue(out var item)) { CallbackThread = Environment.CurrentManagedThreadId;notification?.Invoke(item.Id, item.Obj, item.Related);Interlocked.Increment(ref Dispatched); }
    }
    public void Dispose() { CleanupThread = Environment.CurrentManagedThreadId;Disposed = true;ready.Dispose(); }
    private sealed class Lease(FakePlatform owner) : IDisposable
    {
        public void Dispose()
        {
            if (owner.Owner != Environment.CurrentManagedThreadId) throw new Exception("Hook removed from the wrong thread");
            owner.notification = null;Interlocked.Increment(ref owner.Removals);
        }
    }
}
