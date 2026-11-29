using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace BetterRemoteDesktop;

// Coordinates tray icon and workstation resource server ownership across concurrent BiRD binaries
// in the same Windows user session (Viewer, ServiceTray, Host-Only panel) so the newest binary
// always owns shared TCP resource ports, the tray icon, and the Resources panel.
public static class SessionBinaryElection
{
    public const string RoleViewer = "viewer";
    public const string RoleServiceTray = "service-tray";
    public const string RoleHostPanel = "host-panel";

    internal sealed record LeaderRecord(
        int Pid,
        long StartTimeUtcTicks,
        string Version,
        long Sequence,
        string Role,
        long HeartbeatUtcTicks);

    private static readonly object Gate = new();
    private static readonly TimeSpan StaleHeartbeat = TimeSpan.FromSeconds(12);
    private static readonly int CurrentPid = Environment.ProcessId;
    private static readonly long CurrentStartUtcTicks = ReadOwnStartUtcTicks();
    private static readonly Version CurrentBinaryVersion = ReadOwnVersion();
    private static readonly long CurrentSequence = BrdUpdate.Sequence;

    private static volatile bool currentlyLeader;
    private static EventWaitHandle? showEvent;
    private static RegisteredWaitHandle? showRegistration;
    private static Action? showCallback;

    public static bool IsCurrentlyLeader => currentlyLeader;
    internal static string CurrentVersionString => CurrentBinaryVersion.ToString();

    private static string LeaderFilePath => Path.Combine(Identity.DefaultDirectory, "session-leader.json");
    private static string LeaderMutexName => TrayIconLease.UserSessionName("SessionLeader");
    private static string ShowResourcesEventName => TrayIconLease.UserSessionName("ShowResources");

    private static long ReadOwnStartUtcTicks()
    {
        try
        {
            using var p = Process.GetCurrentProcess();
            return p.StartTime.ToUniversalTime().Ticks;
        }
        catch { return DateTimeOffset.UtcNow.UtcTicks; }
    }

    private static Version ReadOwnVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(SessionBinaryElection).Assembly;
        string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+');
            int dash = info.IndexOf('-');
            int cut = (plus >= 0 && dash >= 0) ? Math.Min(plus, dash) : Math.Max(plus, dash);
            string core = cut >= 0 ? info[..cut] : info;
            if (Version.TryParse(core, out var parsed))
                return NormalizeVersion(parsed);
        }
        return NormalizeVersion(asm.GetName().Version ?? new Version(0, 1, 0, 0));
    }

    internal static Version NormalizeVersion(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build), Math.Max(0, v.Revision));

    internal static int RolePriority(string? role) => role switch
    {
        RoleViewer => 2,
        RoleServiceTray => 1,
        RoleHostPanel => 0,
        _ => 0
    };

    // Returns > 0 if candidate strictly outranks incumbent, < 0 if incumbent strictly outranks candidate, 0 if equal rank.
    internal static int CompareRank(
        string candidateVersion, long candidateSequence, string candidateRole,
        string incumbentVersion, long incumbentSequence, string incumbentRole)
    {
        var vA = Version.TryParse(candidateVersion, out var pa) ? NormalizeVersion(pa) : new Version(0, 0, 0, 0);
        var vB = Version.TryParse(incumbentVersion, out var pb) ? NormalizeVersion(pb) : new Version(0, 0, 0, 0);
        int cmp = vA.CompareTo(vB);
        if (cmp != 0) return cmp;
        cmp = candidateSequence.CompareTo(incumbentSequence);
        if (cmp != 0) return cmp;
        return RolePriority(candidateRole).CompareTo(RolePriority(incumbentRole));
    }

    public static void RegisterShowResourcesHandler(Action onShow)
    {
        lock (Gate)
        {
            showCallback = onShow;
            UpdateShowEventRegistrationLocked(currentlyLeader);
        }
    }

    public static bool TrySignalLeaderShowResources()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(ShowResourcesEventName, out var ev))
                return false;
            using (ev)
            {
                ev.Set();
                return true;
            }
        }
        catch { return false; }
    }

    public static bool RefreshLeadership(string role) =>
        RefreshLeadershipCore(role, LeaderFilePath, LeaderMutexName, CurrentPid, CurrentStartUtcTicks,
            CurrentVersionString, CurrentSequence, DateTimeOffset.UtcNow.UtcTicks, IsProcessAlive);

    internal static bool RefreshLeadershipCore(
        string role,
        string filePath,
        string mutexName,
        int selfPid,
        long selfStartUtcTicks,
        string selfVersion,
        long selfSequence,
        long nowUtcTicks,
        Func<int, long, bool> processAliveCheck)
    {
        bool isSelfProcess = selfPid == CurrentPid && string.Equals(filePath, LeaderFilePath, StringComparison.OrdinalIgnoreCase);
        bool won = false;
        try
        {
            using var mutex = new Mutex(false, mutexName);
            bool acquired = false;
            try
            {
                try { acquired = mutex.WaitOne(250); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) return isSelfProcess && currentlyLeader;

                LeaderRecord? existing = ReadLeaderLocked(filePath);
                bool incumbentAlive = existing is not null &&
                    (existing.Pid == selfPid ||
                     ((nowUtcTicks - existing.HeartbeatUtcTicks) < StaleHeartbeat.Ticks &&
                      processAliveCheck(existing.Pid, existing.StartTimeUtcTicks)));

                if (!incumbentAlive || existing is null || existing.Pid == selfPid)
                {
                    won = true;
                }
                else
                {
                    int cmp = CompareRank(selfVersion, selfSequence, role, existing.Version, existing.Sequence, existing.Role);
                    won = cmp > 0;
                }

                if (won)
                {
                    var next = new LeaderRecord(selfPid, selfStartUtcTicks, selfVersion, selfSequence, role, nowUtcTicks);
                    WriteLeaderLocked(filePath, next);
                }
            }
            finally
            {
                if (acquired)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
            }
        }
        catch
        {
            // Never stall or fail closed if mutex/filesystem is momentarily busy; preserve last state.
            return isSelfProcess ? currentlyLeader : false;
        }

        if (isSelfProcess)
        {
            lock (Gate)
            {
                if (currentlyLeader != won)
                {
                    currentlyLeader = won;
                    UpdateShowEventRegistrationLocked(won);
                }
                else if (won && showEvent is null && showCallback is not null)
                {
                    UpdateShowEventRegistrationLocked(true);
                }
            }
        }
        return won;
    }

    public static void Relinquish()
    {
        lock (Gate)
        {
            currentlyLeader = false;
            UpdateShowEventRegistrationLocked(false);
        }
        RelinquishCore(LeaderFilePath, LeaderMutexName, CurrentPid);
    }

    internal static void RelinquishCore(string filePath, string mutexName, int selfPid)
    {
        try
        {
            using var mutex = new Mutex(false, mutexName);
            bool acquired = false;
            try
            {
                try { acquired = mutex.WaitOne(250); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) return;
                var existing = ReadLeaderLocked(filePath);
                if (existing is not null && existing.Pid == selfPid && File.Exists(filePath))
                    File.Delete(filePath);
            }
            finally
            {
                if (acquired)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
            }
        }
        catch { }
    }

    private static void UpdateShowEventRegistrationLocked(bool enable)
    {
        if (enable && showCallback is not null)
        {
            if (showEvent is not null) return;
            try
            {
                showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowResourcesEventName);
                showRegistration = ThreadPool.RegisterWaitForSingleObject(
                    showEvent,
                    static (_, timedOut) =>
                    {
                        if (timedOut || !currentlyLeader) return;
                        Action? cb;
                        lock (Gate) cb = showCallback;
                        try { cb?.Invoke(); } catch { }
                    },
                    state: null,
                    millisecondsTimeOutInterval: Timeout.Infinite,
                    executeOnlyOnce: false);
            }
            catch
            {
                DisposeShowEventLocked();
            }
        }
        else
        {
            DisposeShowEventLocked();
        }
    }

    private static void DisposeShowEventLocked()
    {
        try { showRegistration?.Unregister(null); } catch { }
        showRegistration = null;
        try { showEvent?.Dispose(); } catch { }
        showEvent = null;
    }

    private static bool IsProcessAlive(int pid, long expectedStartUtcTicks)
    {
        if (pid <= 0) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return false;
            long actual = p.StartTime.ToUniversalTime().Ticks;
            return Math.Abs(actual - expectedStartUtcTicks) < TimeSpan.FromSeconds(5).Ticks;
        }
        catch { return false; }
    }

    private static LeaderRecord? ReadLeaderLocked(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return null;
            string json = File.ReadAllText(filePath);
            return JsonSerializer.Deserialize<LeaderRecord>(json, Wire.Json);
        }
        catch { return null; }
    }

    private static void WriteLeaderLocked(string filePath, LeaderRecord record)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(record, Wire.Json));
            File.Move(tmp, filePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
