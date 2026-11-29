using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace BetterRemoteDesktop;

// Manages BiRD-owned native Windows SMB shares and hardened per-Nest-user local bridge
// accounts (BS_<user>_<hash>). Runs inside the elevated LocalSystem Host service.
// Pre-existing SMB shares created outside BiRD are never modified or deleted.
public sealed class HostSmbManager
{
    public const string StoreFileName = "smb-bridge.bin";
    public const string ManagedAccountCommentPrefix = "BiRD managed SMB bridge account for Nest user ";
    public const string ManagedShareRemarkPrefix = "BiRD managed share";

    private const int MaxStoreBytes = 2 * 1024 * 1024;
    private const uint ShareAccessRead = 0x001200A9;   // FILE_GENERIC_READ | FILE_GENERIC_EXECUTE
    private const uint ShareAccessChange = 0x001301BF; // Read + Write + Delete
    private const uint ShareAccessFull = 0x001F01FF;   // FILE_ALL_ACCESS
    private const uint Shi1005AccessBasedDirEnum = 0x0800;

    private const uint UfScript = 0x0001;
    private const uint UfPasswdCantChange = 0x0040;
    private const uint UfNormalAccount = 0x0200;
    private const uint UfDontExpirePasswd = 0x10000;
    private const uint UserPrivUser = 1;
    private const uint StypeDiskTree = 0;
    private const uint ShiUsesUnlimited = 0xFFFFFFFF;

    private const int NerrSuccess = 0;
    private const int NerrUserExists = 2224;
    private const int NerrUserNotFound = 2221;
    private const int NerrNetNameNotFound = 2310;
    private const int NerrClientNameNotFound = 2312;

    private const string SpecialAccountsKeyPath =
        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon\SpecialAccounts\UserList";

    private static readonly string[] BridgeAccountRights =
    [
        "SeNetworkLogonRight",
        "SeDenyInteractiveLogonRight",
        "SeDenyRemoteInteractiveLogonRight",
        "SeDenyBatchLogonRight",
        "SeDenyServiceLogonRight"
    ];

    public sealed record ManagedSmbAccount(
        string NestUsername,
        string SamUsername,
        string Sid,
        string Password,
        DateTimeOffset CreatedUtc);

    public sealed record ManagedSmbShare(
        Guid ResourceId,
        string ShareName,
        string LocalPath,
        string AccessMode,
        string OwnerSid,
        string[] AuthorizedUsers,
        string[] AppliedBridgeSids,
        bool LocalUserAceAdded,
        DateTimeOffset UpdatedUtc);

    private sealed record SmbBridgeStore(
        int Format,
        ManagedSmbAccount[] Accounts,
        ManagedSmbShare[] Shares);

    public sealed record CallerIdentity(string Sid, string DisplayName, bool IsAdmin, string[]? GroupSids = null);

    private readonly string stateDirectory;
    private readonly bool protectForService;
    private readonly Action<string>? log;
    private readonly object gate = new();
    private List<ManagedSmbAccount> accounts = [];
    private List<ManagedSmbShare> shares = [];
    private bool loaded;

    public HostSmbManager(string stateDirectory, bool protectForService = true, Action<string>? log = null)
    {
        this.stateDirectory = Path.GetFullPath(stateDirectory);
        this.protectForService = protectForService;
        this.log = log;
    }

    private string StorePath => Path.Combine(stateDirectory, StoreFileName);

    public static string FormatBridgeSamName(string nestUsername)
    {
        if (string.IsNullOrWhiteSpace(nestUsername))
            throw new ArgumentException("Nest username is required.", nameof(nestUsername));
        string normalized = nestUsername.Trim().ToLowerInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes("bird-smb-bridge:" + normalized));
        string suffix = Convert.ToHexString(hash.AsSpan(0, 2)).ToLowerInvariant(); // 4 hex chars
        var sb = new StringBuilder(12);
        foreach (char c in normalized)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                sb.Append(c);
                if (sb.Length >= 12) break;
            }
        }
        string middle = sb.Length > 0 ? sb.ToString() : "user";
        // "BS_" (3) + up to 12 + "_" (1) + 4 = max 20 chars (Windows SAM account limit).
        return $"BS_{middle}_{suffix}";
    }

    public static bool IsManagedBridgeSamName(string? sam)
    {
        if (string.IsNullOrWhiteSpace(sam) || sam.Length is < 9 or > 20) return false;
        if (!sam.StartsWith("BS_", StringComparison.Ordinal)) return false;
        int lastUnderscore = sam.LastIndexOf('_');
        if (lastUnderscore < 4 || sam.Length - lastUnderscore - 1 != 4) return false;
        for (int i = 3; i < lastUnderscore; i++)
        {
            if (!char.IsAsciiLetterOrDigit(sam[i])) return false;
        }
        for (int i = lastUnderscore + 1; i < sam.Length; i++)
        {
            char c = sam[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
        }
        return true;
    }

    public static string GenerateRandomPassword(int length = 30)
    {
        if (length < 16) length = 16;
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string digits = "23456789";
        const string symbols = "!@#$%^&*-_=+";
        const string all = upper + lower + digits + symbols;

        char[] chars = new char[length];
        chars[0] = upper[RandomNumberGenerator.GetInt32(upper.Length)];
        chars[1] = lower[RandomNumberGenerator.GetInt32(lower.Length)];
        chars[2] = digits[RandomNumberGenerator.GetInt32(digits.Length)];
        chars[3] = symbols[RandomNumberGenerator.GetInt32(symbols.Length)];
        for (int i = 4; i < length; i++)
            chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];
        for (int i = length - 1; i > 0; i--)
        {
            int j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string(chars);
    }

    public static string SanitizeShareName(string? displayName)
    {
        var sb = new StringBuilder(60);
        foreach (char c in (displayName ?? "").Trim())
        {
            if (char.IsControl(c) || c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '[' or ']' or ';' or '+' or '=' or ',')
                continue;
            sb.Append(c);
            if (sb.Length >= 56) break;
        }
        string cleaned = sb.ToString().Trim().TrimEnd('.', '$');
        return cleaned.Length > 0 ? cleaned : "BiRD Share";
    }

    public static string PickNonCollidingShareName(string requestedDisplayName, IEnumerable<string> existingWindowsShares)
    {
        var existing = new HashSet<string>(existingWindowsShares.Where(s => !string.IsNullOrWhiteSpace(s)), StringComparer.OrdinalIgnoreCase);
        string baseName = SanitizeShareName(requestedDisplayName);
        if (!existing.Contains(baseName)) return baseName;
        string birdCandidate = baseName.Length <= 49 ? $"{baseName} (BiRD)" : baseName[..49].TrimEnd() + " (BiRD)";
        if (!existing.Contains(birdCandidate)) return birdCandidate;
        for (int i = 2; i <= 999; i++)
        {
            string suffix = $" (BiRD {i})";
            string prefix = baseName.Length <= 56 - suffix.Length ? baseName : baseName[..(56 - suffix.Length)].TrimEnd();
            string candidate = prefix + suffix;
            if (!existing.Contains(candidate)) return candidate;
        }
        return $"BiRD_{Guid.NewGuid():N}"[..20];
    }

    public static bool IsProtectedSystemPath(string fullPath)
    {
        string norm = NormalizeDirectoryPath(fullPath);
        string? root = Path.GetPathRoot(norm);
        if (string.IsNullOrEmpty(root)) return true;

        // Use pure environment variables (never Shell32 SHGetKnownFolderPath) so this is safe
        // while LocalSystem in Session 0 is impersonating an interactive pipe caller.
        string winDir = Environment.GetEnvironmentVariable("SystemRoot") ?? Path.Combine(root, "Windows");
        string progFiles = Environment.GetEnvironmentVariable("ProgramFiles") ?? Path.Combine(root, "Program Files");
        string progFiles86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? Path.Combine(root, "Program Files (x86)");
        string progData = Environment.GetEnvironmentVariable("ProgramData") ?? Path.Combine(root, "ProgramData");

        string[] blockedRoots =
        [
            winDir,
            progFiles,
            progFiles86,
            Path.Combine(progData, "BetterRemoteDesktop"),
            Path.Combine(progData, "BRD Endpoint"),
            Path.Combine(root, "Recovery"),
            Path.Combine(root, "System Volume Information"),
            Path.Combine(root, "$Recycle.Bin")
        ];

        foreach (string blocked in blockedRoots)
        {
            if (string.IsNullOrWhiteSpace(blocked)) continue;
            string bNorm = NormalizeDirectoryPath(blocked);
            if (norm.Equals(bNorm, StringComparison.OrdinalIgnoreCase) ||
                norm.StartsWith(bNorm + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static string NormalizeDirectoryPath(string path)
    {
        string full = Path.GetFullPath(path.Trim());
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            return root;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    // Step 1 (runs INSIDE pipe.RunAsClient): captures caller SID/groups/admin flag and verifies
    // the caller's token can open/enumerate the folder using only already-loaded CoreLib APIs
    // (never triggers CLR assembly loads from SYSTEM-only service directories while impersonating).
    public static (bool Ok, CallerIdentity? Caller, string? Error) CaptureImpersonatedCaller(string? fullPath)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is null)
            return (false, null, "Could not resolve calling Windows user identity.");

        var principal = new WindowsPrincipal(identity);
        bool isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator) || identity.IsSystem;
        var groupSids = new List<string>();
        if (identity.Groups is not null)
        {
            foreach (var g in identity.Groups) groupSids.Add(g.Value);
        }
        var caller = new CallerIdentity(identity.User.Value, identity.Name, isAdmin, groupSids.ToArray());

        if (!string.IsNullOrWhiteSpace(fullPath))
        {
            try
            {
                using var enumerator = Directory.EnumerateFileSystemEntries(fullPath).GetEnumerator();
                _ = enumerator.MoveNext();
            }
            catch (UnauthorizedAccessException)
            {
                return (false, caller, "You do not have permission to access this folder.");
            }
            catch (Exception ex)
            {
                return (false, caller, "Could not verify folder access: " + ex.Message);
            }
        }

        return (true, caller, null);
    }

    // Full path + caller authorization check; safe to run outside impersonation (as LocalSystem)
    // after CaptureImpersonatedCaller, OR directly in self-tests.
    public static (bool Ok, CallerIdentity? Caller, string? Error) AuthorizeCallerForFolder(
        string? rawPath,
        string? accessMode,
        Action<Action>? runAsClient = null)
    {
        using var dirHandle = TryOpenVerifiedDirectoryForInspection(rawPath, out string? fullPath, out string? pathError);
        if (pathError is not null)
            return (false, null, pathError);

        (bool Ok, CallerIdentity? Caller, string? Error) captured = (false, null, "Could not inspect caller identity.");
        if (runAsClient is not null)
            runAsClient(() => captured = CaptureImpersonatedCaller(fullPath));
        else
            captured = CaptureImpersonatedCaller(fullPath);

        if (!captured.Ok || captured.Caller is null)
            return captured;

        var caller = captured.Caller;
        if (dirHandle is null || string.IsNullOrWhiteSpace(fullPath))
            return (true, caller, null);

        string? root = Path.GetPathRoot(fullPath);
        string? osRoot = Path.GetPathRoot(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows");
        if (!caller.IsAdmin && !string.IsNullOrEmpty(root) && !string.IsNullOrEmpty(osRoot) &&
            string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(root, osRoot, StringComparison.OrdinalIgnoreCase))
            return (false, caller, "Sharing the Windows OS drive root requires Administrator privileges.");

        if (!caller.IsAdmin)
        {
            bool readWrite = string.Equals(accessMode, HostResourceProtocol.AccessReadWrite, StringComparison.OrdinalIgnoreCase);
            bool callerAllowed = CallerOwnsOrControlsFolder(dirHandle, fullPath, caller, readWrite);
            if (!callerAllowed)
                return (false, caller, readWrite
                    ? "You must own or have write/change-permissions access to share this folder as Read / Write."
                    : "You must own or have permission to manage access on this folder before sharing it.");
        }

        return (true, caller, null);
    }

    public static (bool Ok, CallerIdentity? Caller, string? Error) InspectAndAuthorizeCaller(
        string? rawPath,
        string? accessMode) =>
        AuthorizeCallerForFolder(rawPath, accessMode, runAsClient: null);

    private static VerifiedDirectoryHandle? TryOpenVerifiedDirectoryForInspection(
        string? rawPath,
        out string? finalPath,
        out string? error)
    {
        finalPath = null;
        error = null;
        if (string.IsNullOrWhiteSpace(rawPath))
            return null;

        string trimmed = rawPath.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            error = "Network paths cannot be re-shared.";
            return null;
        }

        string normalized;
        try { normalized = NormalizeDirectoryPath(trimmed); }
        catch (Exception ex)
        {
            error = "Invalid folder path: " + ex.Message;
            return null;
        }

        try
        {
            var handle = VerifiedDirectoryHandle.OpenForInspection(normalized);
            finalPath = handle.FinalPath;
            return handle;
        }
        catch (FileNotFoundException)
        {
            error = "The selected folder does not exist.";
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            error = "The selected folder does not exist.";
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            error = ex.Message;
            return null;
        }
        catch (IOException ex)
        {
            error = ex.Message;
            return null;
        }
        catch (Exception ex)
        {
            error = "Invalid folder path: " + ex.Message;
            return null;
        }
    }

    private static bool CallerOwnsOrControlsFolder(VerifiedDirectoryHandle dirHandle, string fullPath, CallerIdentity caller, bool requireWrite)
    {
        try
        {
            string? driveRoot = Path.GetPathRoot(fullPath);
            if (!string.IsNullOrEmpty(driveRoot))
            {
                var drive = new DriveInfo(driveRoot);
                if (!string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                {
                    // Non-NTFS removable media has no NTFS owner/DACL; successful directory access above suffices.
                    return true;
                }
            }

            var sec = GetDirectorySecurityFromHandle(dirHandle.Handle, AccessControlSections.Owner | AccessControlSections.Access);
            var ownerSid = sec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            var callerSids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { caller.Sid };
            if (caller.GroupSids is not null)
            {
                foreach (var g in caller.GroupSids) callerSids.Add(g);
            }

            bool isOwner = ownerSid is not null && string.Equals(ownerSid.Value, caller.Sid, StringComparison.OrdinalIgnoreCase);
            bool hasChangePerms = false;
            bool hasWrite = false;
            bool deniedWrite = false;
            bool deniedRead = false;

            foreach (FileSystemAccessRule rule in sec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
            {
                if (rule.IdentityReference is not SecurityIdentifier sid || !callerSids.Contains(sid.Value))
                    continue;
                if (rule.AccessControlType == AccessControlType.Deny)
                {
                    if ((rule.FileSystemRights & (FileSystemRights.WriteData | FileSystemRights.Modify | FileSystemRights.FullControl)) != 0)
                        deniedWrite = true;
                    if ((rule.FileSystemRights & (FileSystemRights.ReadData | FileSystemRights.ListDirectory)) != 0)
                        deniedRead = true;
                }
                else if (rule.AccessControlType == AccessControlType.Allow)
                {
                    if ((rule.FileSystemRights & (FileSystemRights.ChangePermissions | FileSystemRights.FullControl)) != 0)
                        hasChangePerms = true;
                    if ((rule.FileSystemRights & (FileSystemRights.Modify | FileSystemRights.FullControl | FileSystemRights.Write)) != 0)
                        hasWrite = true;
                }
            }

            if (deniedRead) return false;
            if (requireWrite && (deniedWrite || (!hasWrite && !isOwner))) return false;
            if (isOwner || hasChangePerms) return true;

            // Also allow sharing folders inside the caller's own Windows profile when they hold Modify/Write access.
            string? userProfile = TryGetUserProfilePathBySid(caller.Sid);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                string profNorm = NormalizeDirectoryPath(userProfile);
                if (fullPath.StartsWith(profNorm + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && hasWrite && !deniedWrite)
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string? TryGetUserProfilePathBySid(string? sidValue)
    {
        if (string.IsNullOrWhiteSpace(sidValue)) return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sidValue}");
            return key?.GetValue("ProfileImagePath") as string;
        }
        catch { return null; }
    }

    private void EnsureLoadedLocked()
    {
        if (loaded) return;
        loaded = true;
        try
        {
            var store = PrivateNestFile.Read<SmbBridgeStore>(StorePath, MaxStoreBytes);
            if (store is { Format: 1 })
            {
                accounts = store.Accounts?.Where(a => a is not null && !string.IsNullOrWhiteSpace(a.NestUsername)).ToList() ?? [];
                shares = store.Shares?.Where(s => s is not null && s.ResourceId != Guid.Empty).ToList() ?? [];
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"SMB bridge store could not be read ({ex.GetType().Name}: {ex.Message}); starting fresh.");
            accounts = [];
            shares = [];
        }
    }

    private void SaveLocked()
    {
        Directory.CreateDirectory(stateDirectory);
        var snapshot = new SmbBridgeStore(1, accounts.ToArray(), shares.ToArray());
        PrivateNestFile.Write(StorePath, snapshot, MaxStoreBytes);
        if (protectForService)
        {
            try
            {
                var security = new FileSecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    FileSystemRights.FullControl, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    FileSystemRights.FullControl, AccessControlType.Allow));
                new FileInfo(StorePath).SetAccessControl(security);
            }
            catch { }
        }
    }

    public NestSmbCredential[] GetActiveBridgeCredentials()
    {
        lock (gate)
        {
            EnsureLoadedLocked();
            var activeUsers = new HashSet<string>(
                shares.SelectMany(s => s.AuthorizedUsers),
                StringComparer.OrdinalIgnoreCase);
            return accounts
                .Where(a => activeUsers.Contains(a.NestUsername))
                .Select(a => new NestSmbCredential(a.NestUsername, a.SamUsername, a.Password))
                .ToArray();
        }
    }

    public ManagedSmbShare[] ListManagedShares()
    {
        lock (gate)
        {
            EnsureLoadedLocked();
            return shares.ToArray();
        }
    }

    public (bool Ok, string? EffectiveShareName, string? Error) UpsertShare(
        Guid resourceId,
        string displayName,
        string localPath,
        string accessMode,
        string[] sharedWith,
        CallerIdentity caller)
    {
        if (resourceId == Guid.Empty)
            return (false, null, "Invalid resource ID.");
        if (accessMode is not (HostResourceProtocol.AccessReadOnly or HostResourceProtocol.AccessReadWrite))
            return (false, null, "Access mode must be read-only or read-write.");

        string normalizedPath;
        try { normalizedPath = NormalizeDirectoryPath(localPath); }
        catch (Exception ex) { return (false, null, "Invalid folder path: " + ex.Message); }

        string[] normalizedUsers = (sharedWith ?? [])
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (normalizedUsers.Length == 0)
        {
            var (removedOk, removeErr) = RemoveShare(resourceId, caller);
            return (removedOk, null, removeErr);
        }

        using var dirHandle = TryOpenVerifiedDirectoryForAclMutation(normalizedPath, out string? verifiedPath, out string? pathErr);
        if (dirHandle is null || string.IsNullOrWhiteSpace(verifiedPath))
            return (false, null, pathErr ?? "The selected folder could not be opened safely.");
        normalizedPath = verifiedPath;

        if (!caller.IsAdmin)
        {
            bool requireWrite = accessMode == HostResourceProtocol.AccessReadWrite;
            if (!CallerOwnsOrControlsFolder(dirHandle, normalizedPath, caller, requireWrite))
                return (false, null, "You do not have permission to manage access on this folder.");
        }

        lock (gate)
        {
            EnsureLoadedLocked();

            var existing = shares.FirstOrDefault(s => s.ResourceId == resourceId);
            if (existing is not null && !caller.IsAdmin &&
                !string.Equals(existing.OwnerSid, caller.Sid, StringComparison.OrdinalIgnoreCase))
            {
                return (false, null, "Only the user who created this share or an Administrator can modify it.");
            }

            // Ensure per-Nest-user hardened local bridge accounts exist.
            var authorizedAccounts = new List<ManagedSmbAccount>(normalizedUsers.Length);
            foreach (string nestUser in normalizedUsers)
            {
                var acct = EnsureBridgeAccountLocked(nestUser);
                authorizedAccounts.Add(acct);
            }

            // Pick a non-colliding SMB share name without ever disturbing shares created outside BiRD.
            string shareName;
            bool shareAlreadyExists = false;
            if (existing is not null)
            {
                shareName = existing.ShareName;
                if (!string.Equals(existing.LocalPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
                {
                    // Folder target changed: clean up old SMB share and old NTFS ACEs first.
                    RemoveWindowsShareSafe(existing.ShareName);
                    RemoveStaleNtfsAcesLocked(existing.LocalPath, existing.AppliedBridgeSids, excludeResourceId: resourceId);
                }
                else
                {
                    shareAlreadyExists = WindowsShareExists(shareName);
                }
            }
            else
            {
                var allWinShares = EnumerateAllWindowsShareNames();
                shareName = PickNonCollidingShareName(displayName, allWinShares);
            }

            bool readWrite = accessMode == HostResourceProtocol.AccessReadWrite;
            var ownerSid = new SecurityIdentifier(caller.Sid);
            var bridgeSids = authorizedAccounts.Select(a => new SecurityIdentifier(a.Sid)).ToArray();

            // 1. Apply NTFS permissions on the verified open handle (immune to junction/TOCTOU swaps).
            bool localAceAdded = existing?.LocalUserAceAdded ?? false;
            ApplyNtfsPermissions(dirHandle.Handle, normalizedPath, ownerSid, bridgeSids, readWrite, ref localAceAdded);

            // Remove any BS_* SIDs that were previously granted on this folder but revoked now.
            if (existing is not null && string.Equals(existing.LocalPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
            {
                var currentSidSet = new HashSet<string>(bridgeSids.Select(s => s.Value), StringComparer.OrdinalIgnoreCase);
                string[] revokedSids = existing.AppliedBridgeSids.Where(s => !currentSidSet.Contains(s)).ToArray();
                if (revokedSids.Length > 0)
                {
                    RemoveStaleNtfsAcesLocked(normalizedPath, revokedSids, excludeResourceId: resourceId, dirHandle);
                    foreach (string revokedSid in revokedSids)
                    {
                        var revokedAcct = accounts.FirstOrDefault(a => string.Equals(a.Sid, revokedSid, StringComparison.OrdinalIgnoreCase));
                        if (revokedAcct is not null) CloseSmbSessionsForUser(revokedAcct.SamUsername);
                    }
                }
            }

            // 2. Create or update the Windows SMB share with strict per-user ACL + Access-Based Enumeration.
            byte[] sdBytes = BuildShareSecurityDescriptor(ownerSid, bridgeSids, readWrite);
            string remark = $"{ManagedShareRemarkPrefix}: {SanitizeShareName(displayName)}";
            if (shareAlreadyExists)
            {
                UpdateWindowsShareSecurity(shareName, sdBytes);
            }
            else
            {
                CreateWindowsShare(shareName, normalizedPath, remark, sdBytes);
            }

            // If we could not hold exclusive non-delete share lock, verify the path still points to the same file ID.
            if (!dirHandle.HasDeleteLock && !dirHandle.MatchesCurrentPath())
            {
                RemoveWindowsShareSafe(shareName);
                return (false, null, "Folder changed or became a reparse point during SMB share creation.");
            }
            EnableAccessBasedEnumeration(shareName);

            var updated = new ManagedSmbShare(
                resourceId,
                shareName,
                normalizedPath,
                accessMode,
                existing?.OwnerSid ?? caller.Sid,
                normalizedUsers,
                bridgeSids.Select(s => s.Value).ToArray(),
                localAceAdded,
                DateTimeOffset.UtcNow);

            int idx = shares.FindIndex(s => s.ResourceId == resourceId);
            if (idx >= 0) shares[idx] = updated;
            else shares.Add(updated);

            CleanupUnusedAccountsLocked();
            SaveLocked();
            log?.Invoke($"Managed SMB share '\\\\{Environment.MachineName}\\{shareName}' -> '{normalizedPath}' ({accessMode}) synced for {normalizedUsers.Length} Nest user(s).");
            return (true, shareName, null);
        }
    }

    public (bool Ok, string? Error) RemoveShare(Guid resourceId, CallerIdentity caller)
    {
        lock (gate)
        {
            EnsureLoadedLocked();
            int idx = shares.FindIndex(s => s.ResourceId == resourceId);
            if (idx < 0) return (true, null);

            var existing = shares[idx];
            if (!caller.IsAdmin && !string.Equals(existing.OwnerSid, caller.Sid, StringComparison.OrdinalIgnoreCase))
                return (false, "Only the user who created this share or an Administrator can remove it.");

            RemoveWindowsShareSafe(existing.ShareName);
            RemoveStaleNtfsAcesLocked(existing.LocalPath, existing.AppliedBridgeSids, excludeResourceId: resourceId);
            foreach (string sid in existing.AppliedBridgeSids)
            {
                var acct = accounts.FirstOrDefault(a => string.Equals(a.Sid, sid, StringComparison.OrdinalIgnoreCase));
                if (acct is not null) CloseSmbSessionsForUser(acct.SamUsername);
            }

            shares.RemoveAt(idx);
            CleanupUnusedAccountsLocked();
            SaveLocked();
            log?.Invoke($"Removed BiRD-managed SMB share '{existing.ShareName}'.");
            return (true, null);
        }
    }

    public void ReconcileFromActiveResources(IEnumerable<NestResourceItem> publishedResources, CallerIdentity? caller = null)
    {
        lock (gate)
        {
            EnsureLoadedLocked();
            var activeIds = new HashSet<Guid>(
                publishedResources
                    .Where(r => r.Protocol == HostResourceProtocol.ProtocolSmb && r.ManagedSmb && r.SharedWith.Length > 0)
                    .Select(r => r.Id));
            var stale = shares
                .Where(s => !activeIds.Contains(s.ResourceId) &&
                    (caller is null || caller.IsAdmin || string.Equals(s.OwnerSid, caller.Sid, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            if (stale.Length == 0) return;

            foreach (var s in stale)
            {
                RemoveWindowsShareSafe(s.ShareName);
                RemoveStaleNtfsAcesLocked(s.LocalPath, s.AppliedBridgeSids, excludeResourceId: s.ResourceId);
                shares.RemoveAll(x => x.ResourceId == s.ResourceId);
                log?.Invoke($"Pruned unshared BiRD-managed SMB share '{s.ShareName}'.");
            }
            CleanupUnusedAccountsLocked();
            SaveLocked();
        }
    }

    public void CleanupAllOnUninstall()
    {
        lock (gate)
        {
            EnsureLoadedLocked();
            foreach (var s in shares.ToArray())
            {
                RemoveWindowsShareSafe(s.ShareName);
                RemoveNtfsAcesForSids(s.LocalPath, s.AppliedBridgeSids);
            }
            shares.Clear();

            foreach (var a in accounts.ToArray())
            {
                DeleteBridgeAccount(a.SamUsername, a.Sid);
            }
            accounts.Clear();

            // Also sweep any orphaned BS_* accounts created by BiRD whose comment matches our prefix.
            foreach (var orphan in EnumerateOrphanedBridgeAccounts())
            {
                DeleteBridgeAccount(orphan, TryResolveLocalSid(orphan)?.Value);
            }

            try { if (File.Exists(StorePath)) File.Delete(StorePath); } catch { }
            log?.Invoke("Cleaned up all BiRD-managed SMB shares and bridge accounts.");
        }
    }

    private ManagedSmbAccount EnsureBridgeAccountLocked(string nestUsername)
    {
        var existing = accounts.FirstOrDefault(a => string.Equals(a.NestUsername, nestUsername, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            // Verify account still exists in Windows SAM; recreate if an admin removed it manually.
            var resolvedSid = TryResolveLocalSid(existing.SamUsername);
            if (resolvedSid is not null)
            {
                EnsureAccountHardening(existing.SamUsername, resolvedSid);
                if (!string.Equals(existing.Sid, resolvedSid.Value, StringComparison.OrdinalIgnoreCase))
                {
                    existing = existing with { Sid = resolvedSid.Value };
                    int idx = accounts.FindIndex(a => string.Equals(a.NestUsername, nestUsername, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0) accounts[idx] = existing;
                }
                return existing;
            }
            accounts.Remove(existing);
        }

        string sam = FormatBridgeSamName(nestUsername);
        string password = GenerateRandomPassword();
        string fullName = $"BiRD Share ({nestUsername})";
        string comment = ManagedAccountCommentPrefix + nestUsername;

        var info = new USER_INFO_1
        {
            usri1_name = sam,
            usri1_password = password,
            usri1_priv = UserPrivUser,
            usri1_home_dir = null,
            usri1_comment = comment,
            usri1_flags = UfScript | UfNormalAccount | UfPasswdCantChange | UfDontExpirePasswd,
            usri1_script_path = null
        };

        int status = NetUserAdd(null, 1, ref info, out _);
        if (status == NerrUserExists)
        {
            bool ownedByBird = false;
            if (NetUserGetInfo(null, sam, 1, out nint existingPtr) == NerrSuccess && existingPtr != 0)
            {
                try
                {
                    var existingUser = Marshal.PtrToStructure<USER_INFO_1>(existingPtr);
                    ownedByBird = existingUser.usri1_comment?.StartsWith(ManagedAccountCommentPrefix, StringComparison.Ordinal) ?? false;
                }
                finally { NetApiBufferFree(existingPtr); }
            }
            if (!ownedByBird)
                throw new InvalidOperationException($"Local account '{sam}' already exists and is not managed by BiRD.");

            var pwInfo = new USER_INFO_1003 { usri1003_password = password };
            int pwStatus = NetUserSetInfo(null, sam, 1003, ref pwInfo, out _);
            if (pwStatus != NerrSuccess)
                throw new Win32Exception(pwStatus, $"Could not rotate password for BiRD Share account '{sam}' (error {pwStatus}).");
            var cmtInfo = new USER_INFO_1007 { usri1007_comment = comment };
            _ = NetUserSetInfo(null, sam, 1007, ref cmtInfo, out _);
        }
        else if (status != NerrSuccess)
        {
            throw new Win32Exception(status, $"Could not create BiRD Share local account '{sam}' (error {status}).");
        }

        var fnInfo = new USER_INFO_1011 { usri1011_full_name = fullName };
        _ = NetUserSetInfo(null, sam, 1011, ref fnInfo, out _);

        var sid = TryResolveLocalSid(sam)
            ?? throw new InvalidOperationException($"Created BiRD Share account '{sam}', but could not resolve its Windows SID.");
        EnsureAccountHardening(sam, sid);

        var created = new ManagedSmbAccount(nestUsername, sam, sid.Value, password, DateTimeOffset.UtcNow);
        accounts.Add(created);
        log?.Invoke($"Provisioned hardened SMB bridge account '{sam}' for Nest user '{nestUsername}'.");
        return created;
    }

    private void CleanupUnusedAccountsLocked()
    {
        var stillUsed = new HashSet<string>(
            shares.SelectMany(s => s.AuthorizedUsers),
            StringComparer.OrdinalIgnoreCase);

        foreach (var acct in accounts.Where(a => !stillUsed.Contains(a.NestUsername)).ToArray())
        {
            DeleteBridgeAccount(acct.SamUsername, acct.Sid);
            accounts.Remove(acct);
            log?.Invoke($"Removed unused SMB bridge account '{acct.SamUsername}' for Nest user '{acct.NestUsername}'.");
        }
    }

    private void DeleteBridgeAccount(string samUsername, string? sidString)
    {
        CloseSmbSessionsForUser(samUsername);
        try
        {
            SecurityIdentifier? sid = !string.IsNullOrWhiteSpace(sidString)
                ? new SecurityIdentifier(sidString)
                : TryResolveLocalSid(samUsername);
            if (sid is not null) RemoveAllLsaRights(sid);
        }
        catch { }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(SpecialAccountsKeyPath, writable: true);
            key?.DeleteValue(samUsername, throwOnMissingValue: false);
        }
        catch { }

        int delStatus = NetUserDel(null, samUsername);
        if (delStatus != NerrSuccess && delStatus != NerrUserNotFound)
            log?.Invoke($"Warning: NetUserDel('{samUsername}') returned {delStatus}.");
    }

    private static void EnsureAccountHardening(string samUsername, SecurityIdentifier sid)
    {
        // 1. Hide from Windows sign-in / lock screen.
        using (var key = Registry.LocalMachine.CreateSubKey(SpecialAccountsKeyPath))
        {
            key?.SetValue(samUsername, 0, RegistryValueKind.DWord);
        }

        // 2. Grant network logon and explicitly deny interactive/RDP/batch/service logons.
        AddLsaRights(sid, BridgeAccountRights);
    }

    private void RemoveStaleNtfsAcesLocked(
        string localPath,
        string[] candidateSids,
        Guid excludeResourceId,
        VerifiedDirectoryHandle? openHandle = null)
    {
        if (candidateSids.Length == 0 || !Directory.Exists(localPath)) return;
        string norm = NormalizeDirectoryPath(localPath);
        var keptSids = new HashSet<string>(
            shares
                .Where(s => s.ResourceId != excludeResourceId &&
                            string.Equals(NormalizeDirectoryPath(s.LocalPath), norm, StringComparison.OrdinalIgnoreCase))
                .SelectMany(s => s.AppliedBridgeSids),
            StringComparer.OrdinalIgnoreCase);

        string[] toRemove = candidateSids.Where(s => !keptSids.Contains(s)).ToArray();
        if (toRemove.Length > 0) RemoveNtfsAcesForSids(norm, toRemove, openHandle);
    }

    private static void ApplyNtfsPermissions(
        SafeFileHandle folderHandle,
        string folderPath,
        SecurityIdentifier ownerSid,
        SecurityIdentifier[] bridgeSids,
        bool readWrite,
        ref bool localUserAceAdded)
    {
        string? driveRoot = Path.GetPathRoot(folderPath);
        if (string.IsNullOrEmpty(driveRoot)) return;
        try
        {
            var drive = new DriveInfo(driveRoot);
            if (!string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                return; // FAT32/exFAT has no NTFS ACLs; SMB share ACL still enforces Read vs Change.
        }
        catch { return; }

        var sec = GetDirectorySecurityFromHandle(folderHandle, AccessControlSections.Access);

        // Ensure the sharing local user retains inheritable Full Control (including over files created remotely by BS_*).
        bool ownerAlreadyHasFull = false;
        foreach (FileSystemAccessRule rule in sec.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow &&
                rule.IdentityReference is SecurityIdentifier sid &&
                sid.Equals(ownerSid) &&
                (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl &&
                (rule.InheritanceFlags & (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit)) ==
                (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit))
            {
                ownerAlreadyHasFull = true;
                break;
            }
        }
        if (!ownerAlreadyHasFull)
        {
            sec.AddAccessRule(new FileSystemAccessRule(
                ownerSid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            localUserAceAdded = true;
        }

        FileSystemRights bridgeRights = readWrite
            ? FileSystemRights.Modify
            : FileSystemRights.ReadAndExecute;

        foreach (var bridgeSid in bridgeSids)
        {
            sec.PurgeAccessRules(bridgeSid);
            sec.AddAccessRule(new FileSystemAccessRule(
                bridgeSid,
                bridgeRights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
        }

        SetDirectoryDaclOnHandle(folderHandle, sec);
    }

    private static void RemoveNtfsAcesForSids(string folderPath, string[] sidStrings, VerifiedDirectoryHandle? openHandle = null)
    {
        if (sidStrings.Length == 0 || !Directory.Exists(folderPath)) return;
        try
        {
            string? driveRoot = Path.GetPathRoot(folderPath);
            if (!string.IsNullOrEmpty(driveRoot) &&
                !string.Equals(new DriveInfo(driveRoot).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                return;

            VerifiedDirectoryHandle? owned = null;
            try
            {
                SafeFileHandle handle;
                if (openHandle is not null)
                {
                    handle = openHandle.Handle;
                }
                else
                {
                    owned = VerifiedDirectoryHandle.OpenForAclMutation(folderPath);
                    handle = owned.Handle;
                }
                var sec = GetDirectorySecurityFromHandle(handle, AccessControlSections.Access);
                foreach (string s in sidStrings)
                {
                    try { sec.PurgeAccessRules(new SecurityIdentifier(s)); } catch { }
                }
                SetDirectoryDaclOnHandle(handle, sec);
            }
            finally
            {
                owned?.Dispose();
            }
        }
        catch { }
    }

    private static byte[] BuildShareSecurityDescriptor(
        SecurityIdentifier ownerSid,
        SecurityIdentifier[] bridgeSids,
        bool readWrite)
    {
        var dacl = new DiscretionaryAcl(isContainer: false, isDS: false, capacity: 3 + bridgeSids.Length);
        dacl.AddAccess(AccessControlType.Allow, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), unchecked((int)ShareAccessFull), InheritanceFlags.None, PropagationFlags.None);
        dacl.AddAccess(AccessControlType.Allow, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), unchecked((int)ShareAccessFull), InheritanceFlags.None, PropagationFlags.None);
        dacl.AddAccess(AccessControlType.Allow, ownerSid, unchecked((int)ShareAccessFull), InheritanceFlags.None, PropagationFlags.None);

        int bridgeMask = unchecked((int)(readWrite ? ShareAccessChange : ShareAccessRead));
        foreach (var sid in bridgeSids)
            dacl.AddAccess(AccessControlType.Allow, sid, bridgeMask, InheritanceFlags.None, PropagationFlags.None);

        var sd = new CommonSecurityDescriptor(
            isContainer: false,
            isDS: false,
            ControlFlags.DiscretionaryAclPresent,
            owner: new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            group: new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            systemAcl: null,
            discretionaryAcl: dacl);

        byte[] binary = new byte[sd.BinaryLength];
        sd.GetBinaryForm(binary, 0);
        return binary;
    }

    private static void CreateWindowsShare(string shareName, string localPath, string remark, byte[] sdBytes)
    {
        var pin = GCHandle.Alloc(sdBytes, GCHandleType.Pinned);
        try
        {
            var info = new SHARE_INFO_502
            {
                shi502_netname = shareName,
                shi502_type = StypeDiskTree,
                shi502_remark = remark,
                shi502_permissions = 0,
                shi502_max_uses = ShiUsesUnlimited,
                shi502_current_uses = 0,
                shi502_path = localPath,
                shi502_passwd = null,
                shi502_reserved = 0,
                shi502_security_descriptor = pin.AddrOfPinnedObject()
            };
            int status = NetShareAdd(null, 502, ref info, out _);
            if (status != NerrSuccess)
                throw new Win32Exception(status, $"Could not create Windows SMB share '{shareName}' (error {status}).");
        }
        finally { pin.Free(); }
    }

    private static void UpdateWindowsShareSecurity(string shareName, byte[] sdBytes)
    {
        var pin = GCHandle.Alloc(sdBytes, GCHandleType.Pinned);
        try
        {
            var info = new SHARE_INFO_1501
            {
                shi1501_reserved = 0,
                shi1501_security_descriptor = pin.AddrOfPinnedObject()
            };
            int status = NetShareSetInfo(null, shareName, 1501, ref info, out _);
            if (status != NerrSuccess)
                throw new Win32Exception(status, $"Could not update SMB permissions on '{shareName}' (error {status}).");
        }
        finally { pin.Free(); }
    }

    private static void EnableAccessBasedEnumeration(string shareName)
    {
        try
        {
            if (NetShareGetInfo(null, shareName, 1005, out nint ptr) == NerrSuccess && ptr != 0)
            {
                try
                {
                    var info = Marshal.PtrToStructure<SHARE_INFO_1005>(ptr);
                    info.shi1005_flags |= Shi1005AccessBasedDirEnum;
                    _ = NetShareSetInfo(null, shareName, 1005, ref info, out _);
                }
                finally { NetApiBufferFree(ptr); }
            }
        }
        catch { }
    }

    private static void RemoveWindowsShareSafe(string shareName)
    {
        int status = NetShareDel(null, shareName, 0);
        if (status != NerrSuccess && status != NerrNetNameNotFound)
        {
            // Retry silently ignored; share may already be absent.
        }
    }

    public static string? TryResolveExistingSharePath(string? shareName)
    {
        if (string.IsNullOrWhiteSpace(shareName)) return null;
        if (NetShareGetInfo(null, shareName.Trim(), 2, out nint ptr) == NerrSuccess && ptr != 0)
        {
            try
            {
                var info = Marshal.PtrToStructure<SHARE_INFO_2>(ptr);
                return string.IsNullOrWhiteSpace(info.shi2_path) ? null : info.shi2_path.Trim();
            }
            finally { NetApiBufferFree(ptr); }
        }
        return null;
    }

    private static bool WindowsShareExists(string shareName)
    {
        if (NetShareGetInfo(null, shareName, 0, out nint ptr) == NerrSuccess && ptr != 0)
        {
            NetApiBufferFree(ptr);
            return true;
        }
        return false;
    }

    private static string[] EnumerateAllWindowsShareNames()
    {
        var names = new List<string>();
        nint ptr = 0;
        try
        {
            if (NetShareEnum(null, 0, out ptr, -1, out int read, out _, 0) == NerrSuccess && ptr != 0)
            {
                int size = Marshal.SizeOf<SHARE_INFO_0>();
                for (int i = 0; i < read; i++)
                {
                    var item = Marshal.PtrToStructure<SHARE_INFO_0>(IntPtr.Add(ptr, i * size));
                    if (!string.IsNullOrWhiteSpace(item.shi0_netname))
                        names.Add(item.shi0_netname);
                }
            }
        }
        finally { if (ptr != 0) NetApiBufferFree(ptr); }
        return names.ToArray();
    }

    private static string[] EnumerateOrphanedBridgeAccounts()
    {
        var found = new List<string>();
        nint ptr = 0;
        try
        {
            const uint filterNormalAccount = 0x0002;
            if (NetUserEnum(null, 1, filterNormalAccount, out ptr, -1, out int read, out _, 0) == NerrSuccess && ptr != 0)
            {
                int size = Marshal.SizeOf<USER_INFO_1>();
                for (int i = 0; i < read; i++)
                {
                    var u = Marshal.PtrToStructure<USER_INFO_1>(IntPtr.Add(ptr, i * size));
                    if (IsManagedBridgeSamName(u.usri1_name) &&
                        (u.usri1_comment?.StartsWith(ManagedAccountCommentPrefix, StringComparison.Ordinal) ?? false))
                    {
                        found.Add(u.usri1_name);
                    }
                }
            }
        }
        catch { }
        finally { if (ptr != 0) NetApiBufferFree(ptr); }
        return found.ToArray();
    }

    private static void CloseSmbSessionsForUser(string samUsername)
    {
        try
        {
            int status = NetSessionDel(null, null, samUsername);
            if (status != NerrSuccess && status != NerrClientNameNotFound)
            {
                // Ignore if no active sessions exist for this bridge user.
            }
        }
        catch { }
    }

    private static SecurityIdentifier? TryResolveLocalSid(string samUsername)
    {
        try
        {
            var nt = new NTAccount(Environment.MachineName, samUsername);
            return nt.Translate(typeof(SecurityIdentifier)) as SecurityIdentifier;
        }
        catch
        {
            return null;
        }
    }

    private static void AddLsaRights(SecurityIdentifier sid, string[] rights)
    {
        var attrs = new LSA_OBJECT_ATTRIBUTES();
        uint openStatus = LsaOpenPolicy(IntPtr.Zero, ref attrs, PolicyLookupNames | PolicyCreateAccount, out nint policy);
        if (openStatus != 0) throw new Win32Exception((int)LsaNtStatusToWinError(openStatus), "Could not open local security policy.");
        try
        {
            byte[] sidBytes = new byte[sid.BinaryLength];
            sid.GetBinaryForm(sidBytes, 0);
            var sidPin = GCHandle.Alloc(sidBytes, GCHandleType.Pinned);
            var allocatedStrings = new List<nint>(rights.Length);
            try
            {
                var lsaRights = new LSA_UNICODE_STRING[rights.Length];
                for (int i = 0; i < rights.Length; i++)
                {
                    nint strPtr = Marshal.StringToHGlobalUni(rights[i]);
                    allocatedStrings.Add(strPtr);
                    lsaRights[i] = new LSA_UNICODE_STRING
                    {
                        Length = (ushort)(rights[i].Length * 2),
                        MaximumLength = (ushort)((rights[i].Length + 1) * 2),
                        Buffer = strPtr
                    };
                }
                uint addStatus = LsaAddAccountRights(policy, sidPin.AddrOfPinnedObject(), lsaRights, (uint)lsaRights.Length);
                if (addStatus != 0)
                    throw new Win32Exception((int)LsaNtStatusToWinError(addStatus), "Could not harden BiRD Share account logon rights.");
            }
            finally
            {
                foreach (var p in allocatedStrings) Marshal.FreeHGlobal(p);
                sidPin.Free();
            }
        }
        finally { _ = LsaClose(policy); }
    }

    private static void RemoveAllLsaRights(SecurityIdentifier sid)
    {
        var attrs = new LSA_OBJECT_ATTRIBUTES();
        uint openStatus = LsaOpenPolicy(IntPtr.Zero, ref attrs, PolicyLookupNames | PolicyCreateAccount, out nint policy);
        if (openStatus != 0) return;
        try
        {
            byte[] sidBytes = new byte[sid.BinaryLength];
            sid.GetBinaryForm(sidBytes, 0);
            var sidPin = GCHandle.Alloc(sidBytes, GCHandleType.Pinned);
            try { _ = LsaRemoveAccountRights(policy, sidPin.AddrOfPinnedObject(), allRights: true, null, 0); }
            finally { sidPin.Free(); }
        }
        finally { _ = LsaClose(policy); }
    }

    // --- Win32 Interop (netapi32.dll & advapi32.dll) ---

    private const uint PolicyCreateAccount = 0x00000010;
    private const uint PolicyLookupNames = 0x00000800;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1
    {
        public string usri1_name;
        public string usri1_password;
        public uint usri1_password_age;
        public uint usri1_priv;
        public string? usri1_home_dir;
        public string? usri1_comment;
        public uint usri1_flags;
        public string? usri1_script_path;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1003 { public string usri1003_password; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1007 { public string usri1007_comment; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1011 { public string usri1011_full_name; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHARE_INFO_0 { public string? shi0_netname; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHARE_INFO_2
    {
        public string? shi2_netname;
        public uint shi2_type;
        public string? shi2_remark;
        public uint shi2_permissions;
        public uint shi2_max_uses;
        public uint shi2_current_uses;
        public string? shi2_path;
        public string? shi2_passwd;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHARE_INFO_502
    {
        public string shi502_netname;
        public uint shi502_type;
        public string? shi502_remark;
        public uint shi502_permissions;
        public uint shi502_max_uses;
        public uint shi502_current_uses;
        public string shi502_path;
        public string? shi502_passwd;
        public uint shi502_reserved;
        public nint shi502_security_descriptor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SHARE_INFO_1005 { public uint shi1005_flags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SHARE_INFO_1501
    {
        public uint shi1501_reserved;
        public nint shi1501_security_descriptor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LSA_OBJECT_ATTRIBUTES
    {
        public int Length;
        public nint RootDirectory;
        public nint ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LSA_UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserAdd(string? serverName, int level, ref USER_INFO_1 buf, out uint parmErr);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserSetInfo(string? serverName, string userName, int level, ref USER_INFO_1003 buf, out uint parmErr);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserSetInfo(string? serverName, string userName, int level, ref USER_INFO_1007 buf, out uint parmErr);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserSetInfo(string? serverName, string userName, int level, ref USER_INFO_1011 buf, out uint parmErr);

    private static VerifiedDirectoryHandle? TryOpenVerifiedDirectoryForAclMutation(
        string normalizedPath,
        out string? finalPath,
        out string? error)
    {
        finalPath = null;
        error = null;
        try
        {
            var handle = VerifiedDirectoryHandle.OpenForAclMutation(normalizedPath);
            finalPath = handle.FinalPath;
            return handle;
        }
        catch (FileNotFoundException)
        {
            error = "The selected folder does not exist.";
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            error = "The selected folder does not exist.";
            return null;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private static DirectorySecurity GetDirectorySecurityFromHandle(SafeFileHandle handle, AccessControlSections sections)
    {
        uint securityInfo = 0;
        if ((sections & AccessControlSections.Owner) != 0) securityInfo |= OwnerSecurityInformation;
        if ((sections & AccessControlSections.Group) != 0) securityInfo |= GroupSecurityInformation;
        if ((sections & AccessControlSections.Access) != 0) securityInfo |= DaclSecurityInformation;

        uint err = GetSecurityInfo(handle, SeFileObject, securityInfo, out _, out _, out _, out _, out nint pSd);
        if (err != 0)
            throw new Win32Exception((int)err, $"Could not read directory security descriptor (error {err}).");
        try
        {
            uint len = GetSecurityDescriptorLength(pSd);
            if (len == 0) throw new Win32Exception("Invalid security descriptor length.");
            byte[] sdBytes = new byte[len];
            Marshal.Copy(pSd, sdBytes, 0, (int)len);
            var sec = new DirectorySecurity();
            sec.SetSecurityDescriptorBinaryForm(sdBytes, sections);
            return sec;
        }
        finally
        {
            _ = LocalFree(pSd);
        }
    }

    private static void SetDirectoryDaclOnHandle(SafeFileHandle handle, DirectorySecurity sec)
    {
        byte[] sdBytes = sec.GetSecurityDescriptorBinaryForm();
        var rawSd = new RawSecurityDescriptor(sdBytes, 0);
        RawAcl? dacl = rawSd.DiscretionaryAcl;
        byte[] daclBytes = dacl is not null ? new byte[dacl.BinaryLength] : [];
        dacl?.GetBinaryForm(daclBytes, 0);

        uint info = DaclSecurityInformation |
            (sec.AreAccessRulesProtected ? ProtectedDaclSecurityInformation : UnprotectedDaclSecurityInformation);

        var pin = daclBytes.Length > 0 ? GCHandle.Alloc(daclBytes, GCHandleType.Pinned) : default;
        try
        {
            nint daclPtr = daclBytes.Length > 0 ? pin.AddrOfPinnedObject() : 0;
            uint err = SetSecurityInfo(handle, SeFileObject, info, 0, 0, daclPtr, 0);
            if (err != 0)
                throw new Win32Exception((int)err, $"Could not update directory ACL (error {err}).");
        }
        finally
        {
            if (pin.IsAllocated) pin.Free();
        }
    }

    private sealed class VerifiedDirectoryHandle : IDisposable
    {
        private const uint FileListDirectory = 0x00000001;
        private const uint ReadControl = 0x00020000;
        private const uint WriteDac = 0x00040000;
        private const uint FileShareRead = 0x00000001;
        private const uint FileShareWrite = 0x00000002;
        private const uint FileShareDelete = 0x00000004;
        private const uint OpenExisting = 3;
        private const uint FileFlagBackupSemantics = 0x02000000;
        private const uint FileFlagOpenReparsePoint = 0x00200000;
        private const uint FileAttributeDirectory = 0x00000010;
        private const uint FileAttributeReparsePoint = 0x00000400;
        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int ErrorAccessDenied = 5;
        private const int ErrorSharingViolation = 32;

        public SafeFileHandle Handle { get; }
        public string FinalPath { get; }
        public bool HasDeleteLock { get; }
        private readonly BY_HANDLE_FILE_INFORMATION fileInfo;

        private VerifiedDirectoryHandle(SafeFileHandle handle, string finalPath, bool hasDeleteLock, BY_HANDLE_FILE_INFORMATION fileInfo)
        {
            Handle = handle;
            FinalPath = finalPath;
            HasDeleteLock = hasDeleteLock;
            this.fileInfo = fileInfo;
        }

        public static VerifiedDirectoryHandle OpenForInspection(string normalizedPath) =>
            OpenCore(normalizedPath, ReadControl | FileListDirectory, lockDelete: false);

        public static VerifiedDirectoryHandle OpenForAclMutation(string normalizedPath) =>
            OpenCore(normalizedPath, ReadControl | WriteDac | FileListDirectory, lockDelete: true);

        private static VerifiedDirectoryHandle OpenCore(string normalizedPath, uint access, bool lockDelete)
        {
            uint flags = FileFlagBackupSemantics | FileFlagOpenReparsePoint;
            bool hasDeleteLock = lockDelete;
            SafeFileHandle? handle = CreateFileW(
                normalizedPath,
                access,
                lockDelete ? (FileShareRead | FileShareWrite) : (FileShareRead | FileShareWrite | FileShareDelete),
                0,
                OpenExisting,
                flags,
                0);

            if (handle.IsInvalid && lockDelete && Marshal.GetLastWin32Error() == ErrorSharingViolation)
            {
                handle.Dispose();
                hasDeleteLock = false;
                handle = CreateFileW(
                    normalizedPath,
                    access,
                    FileShareRead | FileShareWrite | FileShareDelete,
                    0,
                    OpenExisting,
                    flags,
                    0);
            }

            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                handle.Dispose();
                if (err is ErrorFileNotFound or ErrorPathNotFound)
                    throw new DirectoryNotFoundException("The selected folder does not exist.");
                if (err == ErrorAccessDenied)
                    throw new UnauthorizedAccessException("Access to the selected folder was denied.");
                throw new Win32Exception(err, $"Could not open folder '{normalizedPath}' (error {err}).");
            }

            try
            {
                if (!GetFileInformationByHandle(handle, out var info))
                {
                    int err = Marshal.GetLastWin32Error();
                    throw new Win32Exception(err, $"Could not inspect folder handle (error {err}).");
                }
                if ((info.dwFileAttributes & FileAttributeReparsePoint) != 0)
                    throw new IOException("Reparse points and symbolic links cannot be shared.");
                if ((info.dwFileAttributes & FileAttributeDirectory) == 0)
                    throw new IOException("The selected path is not a directory.");

                string finalPath = ResolveFinalDosPath(handle);
                EmbeddedSsh.RejectReparseAncestors(finalPath);
                if (IsProtectedSystemPath(finalPath))
                    throw new IOException("Protected Windows or BiRD system folders cannot be shared.");

                var owned = handle;
                handle = null;
                return new VerifiedDirectoryHandle(owned, finalPath, hasDeleteLock, info);
            }
            finally
            {
                handle?.Dispose();
            }
        }

        public bool MatchesCurrentPath()
        {
            try
            {
                using var current = OpenForInspection(FinalPath);
                return current.fileInfo.dwVolumeSerialNumber == fileInfo.dwVolumeSerialNumber &&
                       current.fileInfo.nFileIndexHigh == fileInfo.nFileIndexHigh &&
                       current.fileInfo.nFileIndexLow == fileInfo.nFileIndexLow;
            }
            catch
            {
                return false;
            }
        }

        private static string ResolveFinalDosPath(SafeFileHandle handle)
        {
            char[] buf = new char[1024];
            uint len = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, 0);
            if (len >= buf.Length)
            {
                buf = new char[len + 1];
                len = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, 0);
            }
            if (len == 0 || len >= buf.Length)
            {
                int err = Marshal.GetLastWin32Error();
                throw new Win32Exception(err, $"Could not resolve canonical path for folder (error {err}).");
            }
            string raw = new string(buf, 0, (int)len);
            if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Network paths cannot be re-shared.");
            if (raw.StartsWith(@"\\?\", StringComparison.Ordinal))
                raw = raw[4..];
            return NormalizeDirectoryPath(raw);
        }

        public void Dispose() => Handle.Dispose();
    }

    private const int SeFileObject = 1;
    private const uint OwnerSecurityInformation = 0x00000001;
    private const uint GroupSecurityInformation = 0x00000002;
    private const uint DaclSecurityInformation = 0x00000004;
    private const uint UnprotectedDaclSecurityInformation = 0x20000000;
    private const uint ProtectedDaclSecurityInformation = 0x80000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME { public uint dwLowDateTime; public uint dwHighDateTime; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint dwFileAttributes;
        public FILETIME ftCreationTime;
        public FILETIME ftLastAccessTime;
        public FILETIME ftLastWriteTime;
        public uint dwVolumeSerialNumber;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint nNumberOfLinks;
        public uint nFileIndexHigh;
        public uint nFileIndexLow;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        nint lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, nint hTemplateFile);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint hMem);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, int objectType, uint securityInfo,
        out nint ppsidOwner, out nint ppsidGroup, out nint ppDacl, out nint ppSacl, out nint ppSecurityDescriptor);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll")]
    private static extern uint SetSecurityInfo(SafeFileHandle handle, int objectType, uint securityInfo,
        nint psidOwner, nint psidGroup, nint pDacl, nint pSacl);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityDescriptorLength(nint pSecurityDescriptor);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetInfo(string? serverName, string userName, int level, out nint bufPtr);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserDel(string? serverName, string userName);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserEnum(string? serverName, int level, uint filter, out nint bufPtr, int prefMaxLen,
        out int entriesRead, out int totalEntries, nint resumeHandle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetShareAdd(string? serverName, int level, ref SHARE_INFO_502 buf, out uint parmErr);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetShareSetInfo(string? serverName, string netName, int level, ref SHARE_INFO_1501 buf, out uint parmErr);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetShareSetInfo(string? serverName, string netName, int level, ref SHARE_INFO_1005 buf, out uint parmErr);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetShareGetInfo(string? serverName, string netName, int level, out nint bufPtr);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetShareDel(string? serverName, string netName, int reserved);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetShareEnum(string? serverName, int level, out nint bufPtr, int prefMaxLen,
        out int entriesRead, out int totalEntries, nint resumeHandle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetSessionDel(string? serverName, string? uncClientName, string? userName);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(nint buffer);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll")]
    private static extern uint LsaOpenPolicy(nint systemName, ref LSA_OBJECT_ATTRIBUTES objectAttributes, uint desiredAccess, out nint policyHandle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll")]
    private static extern uint LsaAddAccountRights(nint policyHandle, nint accountSid, LSA_UNICODE_STRING[] userRights, uint countOfRights);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll")]
    private static extern uint LsaRemoveAccountRights(nint policyHandle, nint accountSid, [MarshalAs(UnmanagedType.U1)] bool allRights,
        LSA_UNICODE_STRING[]? userRights, uint countOfRights);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll")]
    private static extern uint LsaClose(nint objectHandle);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("advapi32.dll")]
    private static extern uint LsaNtStatusToWinError(uint status);
}
