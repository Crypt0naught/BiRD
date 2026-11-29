using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BetterRemoteDesktop.Endpoint;

internal sealed record NestCaddyStatus(bool Installed, bool Running, string State, string Detail)
{
    internal const string ServiceName = "BetterRemoteDesktopNestCaddy";

    internal static NestCaddyStatus Read()
    {
        using var manager = OpenSCManager(null, null, 1);
        if (manager.IsInvalid) return Unavailable();
        using var service = OpenService(manager, ServiceName, 4);
        if (service.IsInvalid)
            return Marshal.GetLastWin32Error() == 1060
                ? new(false, false, "Disabled", "Nest is not using Caddy.") : Unavailable();
        if (!QueryServiceStatus(service, out var status)) return Unavailable();
        return status.CurrentState switch
        {
            2 => new(true, false, "Starting", "Caddy is starting. HTTPS will be checked when it is ready."),
            3 => new(true, false, "Stopping", "Caddy is stopping."),
            4 => new(true, true, "Checking", "Checking Caddy HTTPS and its connection to this Nest…"),
            _ => new(true, false, "Needs attention", "The Caddy service is not running. Turn it off and on to retry, or check the Nest service.")
        };
    }

    private static NestCaddyStatus Unavailable() => new(false, false, "Needs attention",
        "Caddy service status is unavailable. Open Nest with administrator privileges.");

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint Type, CurrentState, Controls, Win32Exit, ServiceExit, CheckPoint, WaitHint;
    }
    private sealed class ServiceHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenService(ServiceHandle manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(ServiceHandle service, out ServiceStatus status);
    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
