using Timer = System.Threading.Timer;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    private readonly object reminderLifecycle = new();
    private Timer? reminderTimer;
    private bool remindersStopped;
    private int reminderTickRunning;

    internal void StartReminderScheduler()
    {
        lock (reminderLifecycle)
        {
            // Controlled-clock test stores only advance through explicit TickReminders.
            if (sessionClock is not null || remindersStopped || reminderTimer is not null) return;
            reminderTimer = new Timer(_ =>
            {
                if (Interlocked.Exchange(ref reminderTickRunning, 1) != 0) return;
                try { TickReminders(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException)
                {
                    // Never log private reminder text, paths, credentials or SQL.
                    System.Diagnostics.Trace.TraceWarning("Nest reminder delivery deferred: " + ex.GetType().Name);
                }
                finally { Volatile.Write(ref reminderTickRunning, 0); }
            }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
        }
    }

    internal void StopReminderScheduler()
    {
        Timer? stopped;
        lock (reminderLifecycle)
        {
            remindersStopped = true;
            stopped = reminderTimer;
            reminderTimer = null;
        }
        // Join outside account/collaboration locks before either store is disposed.
        stopped?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    internal int TickReminders()
    {
        lock (gate)
        {
            if (collaboration is null && !File.Exists(Path.Combine(CollaborationDirectory, "collaboration.db"))) return 0;
            return Collaboration.TickReminders(name => FindAccount(name) is { Banned: false, MustChange: false, Collaboration: true });
        }
    }
}
