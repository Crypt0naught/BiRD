using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32;

namespace BetterRemoteDesktop;

internal static class SecureAttention
{
    internal const string Operation = "secure-attention";
    internal const string PolicyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    internal const string PolicyValue = "SoftwareSASGeneration";

    internal static bool PolicyAllowsService
    {
        get
        {
            try
            {
                return Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + PolicyPath, PolicyValue, null) is 1 or 3;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { return false; }
        }
    }

    internal static void ConfigureServicePolicy()
    {
        WindowsHostService.RequireAdministrator();
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var policy = machine.CreateSubKey(PolicyPath, writable: true);
            EnableServicePolicy(policy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException)
        {
            throw new InvalidOperationException("BiRD could not enable remote Ctrl+Alt+Delete. Windows must allow services in the " +
                "'Disable or enable software Secure Attention Sequence' policy (SoftwareSASGeneration). " +
                "Check administrator access and any organization-managed policy before retrying setup.", ex);
        }
    }

    // Run only during explicit installation/update, not on every service start.
    internal static void EnableServicePolicy(RegistryKey policy)
    {
        object? previous = policy.GetValue(PolicyValue);
        if (previous is not null && (previous is not int value || value is < 0 or > 3 ||
            policy.GetValueKind(PolicyValue) != RegistryValueKind.DWord))
            throw new InvalidOperationException("SoftwareSASGeneration has an unsupported value or registry type.");
        // Preserve an existing Ease of Access allowance while adding service support.
        int desired = (previous is int current ? current : 0) | 1;
        if (previous is not int existing || existing != desired)
            policy.SetValue(PolicyValue, desired, RegistryValueKind.DWord);
        if (policy.GetValue(PolicyValue) is not int actual || actual != desired ||
            policy.GetValueKind(PolicyValue) != RegistryValueKind.DWord)
            throw new InvalidOperationException("Windows did not retain the required software secure attention policy.");
    }

    internal static void SendFromService()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        if (!identity.IsSystem || process.SessionId != 0 || identity.ImpersonationLevel != TokenImpersonationLevel.None)
            throw new InvalidOperationException("Send secure attention from the Windows service without impersonation.");
        SendSAS(false);
    }

    [DllImport("sas.dll")]
    private static extern void SendSAS([MarshalAs(UnmanagedType.Bool)] bool asUser);
}
