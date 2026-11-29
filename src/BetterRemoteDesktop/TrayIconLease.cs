using System.Security.Principal;

namespace BetterRemoteDesktop;

public sealed class TrayIconLease(NotifyIcon icon) : IDisposable
{
    private static readonly string Scope = UserSessionName("Tray");
    private static string WindowName => Scope + ".Window";
    private readonly Mutex owner = new(false, Scope + ".Owner");
    private bool visible;
    public bool IsVisible => visible;

    public static string UserSessionName(string purpose)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return $@"Local\BetterRemoteDesktop.{identity.User!.Value}.{purpose}";
    }

    internal static EventWaitHandle RegisterWindow() => new(false, EventResetMode.ManualReset, WindowName);

    public static bool HasWindow()
    {
        if (!EventWaitHandle.TryOpenExisting(WindowName, out var window)) return false;
        window.Dispose();
        return true;
    }

    public void Update(bool show)
    {
        if (show == visible) return;
        if (show)
        {
            try { if (!owner.WaitOne(0)) return; }
            catch (AbandonedMutexException) { }
            visible = true;
            icon.Visible = true;
        }
        else
        {
            icon.Visible = false;
            visible = false;
            owner.ReleaseMutex();
        }
    }

    public void Dispose()
    {
        Update(false);
        owner.Dispose();
    }
}
