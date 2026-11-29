using Microsoft.Win32;

namespace BetterRemoteDesktop;

internal static class SecureAttentionSelfTest
{
    internal static void Run()
    {
        string path = @"Software\BiRD.SecureAttentionTest-" + Guid.NewGuid().ToString("N");
        int passed = 0;
        bool desktopCallerRejected = false;
        try { SecureAttention.SendFromService(); }
        catch (InvalidOperationException) { desktopCallerRejected = true; }
        Verify(desktopCallerRejected, "a desktop process cannot send secure attention through the service-only helper");
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(path);
            key.SetValue("Unrelated", "preserve", RegistryValueKind.String);
            foreach (int? previous in new int?[] { null, 0, 1, 2, 3 })
            {
                key.DeleteValue(SecureAttention.PolicyValue, throwOnMissingValue: false);
                if (previous is { } value) key.SetValue(SecureAttention.PolicyValue, value, RegistryValueKind.DWord);
                int expected = previous is 2 or 3 ? 3 : 1;
                SecureAttention.EnableServicePolicy(key);
                Verify((int?)key.GetValue(SecureAttention.PolicyValue) == expected &&
                    key.GetValueKind(SecureAttention.PolicyValue) == RegistryValueKind.DWord,
                    $"policy {previous?.ToString() ?? "missing"} becomes {expected}");
                SecureAttention.EnableServicePolicy(key);
                Verify((int?)key.GetValue(SecureAttention.PolicyValue) == expected, "repeat setup preserves the allowance");
            }
            foreach (object invalid in new object[] { "1", 4, -1 })
            {
                key.SetValue(SecureAttention.PolicyValue, invalid, invalid is string ? RegistryValueKind.String : RegistryValueKind.DWord);
                bool refused = false;
                try { SecureAttention.EnableServicePolicy(key); }
                catch (InvalidOperationException) { refused = true; }
                Verify(refused && Equals(key.GetValue(SecureAttention.PolicyValue), invalid), "invalid policy is reported without overwriting it");
            }
            key.SetValue(SecureAttention.PolicyValue, 0, RegistryValueKind.DWord);
            using var readOnly = Registry.CurrentUser.OpenSubKey(path, writable: false)!;
            bool denied = false;
            try { SecureAttention.EnableServicePolicy(readOnly); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { denied = true; }
            Verify(denied && (int?)key.GetValue(SecureAttention.PolicyValue) == 0, "a denied write cannot report success");
            key.SetValue(SecureAttention.PolicyValue, 3, RegistryValueKind.DWord);
            SecureAttention.EnableServicePolicy(readOnly);
            Verify((int?)key.GetValue(SecureAttention.PolicyValue) == 3, "compatible policy requires no write");
            Verify((string?)key.GetValue("Unrelated") == "preserve", "unrelated settings are untouched");
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false); }
        Console.WriteLine($"Secure attention policy checks passed: {passed}. Used a temporary user registry key; machine policy was not changed.");

        void Verify(bool condition, string description)
        {
            if (!condition) throw new InvalidOperationException("Secure attention test failed: " + description);
            passed++;
        }
    }
}
