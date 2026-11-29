using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace BetterRemoteDesktop;

// Reads and writes receiver-owned embedded-ssh.json with strict path/ACL checks.
internal static class SshConfigurationStore
{
    internal const string FileName = "embedded-ssh.json";
    private const int MaxConfigBytes = 65536;

    internal static EmbeddedSsh.Configuration? ReadOptional(string stateDirectory, CloudEndpoint[] enrollments, bool serviceMode)
    {
        string root = Path.GetFullPath(stateDirectory);
        string path = Path.Combine(root, FileName);
        if (!File.Exists(path)) return null;

        try
        {
            EmbeddedSsh.RejectReparseAncestors(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > MaxConfigBytes) throw new InvalidDataException("Invalid SSH configuration size.");
            if (serviceMode) ValidateServiceFileAcl(stream);

            var config = JsonSerializer.Deserialize<EmbeddedSsh.Configuration>(stream, Wire.Json)
                ?? throw new InvalidDataException("Invalid receiver SSH configuration.");
            EmbeddedSsh.ValidateConfiguration(config);

            if (serviceMode)
            {
                if (!enrollments.Any(e => string.Equals(e.HostId, config.Host, StringComparison.Ordinal)))
                    throw new UnauthorizedAccessException("SSH host enrollment mismatch.");
                using var caller = WindowsIdentity.GetCurrent();
                using var selected = SshWorkerProcess.SelectIdentity(caller, config.Sid);
            }
            else
            {
                using var current = WindowsIdentity.GetCurrent();
                if (current.User?.Value != config.Sid)
                    throw new UnauthorizedAccessException("SSH receiver SID mismatch.");
            }
            return config;
        }
        catch
        {
            return null;
        }
    }

    internal static Dictionary<string, string> ComputeWorkerHashes(string workerScriptPath)
    {
        string root = Path.GetDirectoryName(Path.GetFullPath(workerScriptPath))!;
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string name in EmbeddedSsh.RequiredWorkerFiles)
            hashes[name] = EmbeddedSsh.ComputeSha256(Path.Combine(root, name));
        return hashes;
    }

    internal static void WriteConfiguration(string stateDirectory, EmbeddedSsh.Configuration config, bool protectForService)
    {
        EmbeddedSsh.ValidateConfiguration(config);
        string root = Path.GetFullPath(stateDirectory);
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, FileName);
        EmbeddedSsh.RejectReparseAncestors(root);
        if (File.Exists(path)) EmbeddedSsh.RejectReparseAncestors(path);

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(config, new JsonSerializerOptions(Wire.Json) { WriteIndented = true });
        if (bytes.Length > MaxConfigBytes) throw new InvalidDataException("SSH configuration exceeds size limit.");

        string staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            if (protectForService) ApplyServiceAcl(staged);
            File.Move(staged, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(staged)) File.Delete(staged);
        }
    }

    private static void ApplyServiceAcl(string path)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
    }

    private static void ValidateServiceFileAcl(FileStream file)
    {
        var trusted = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "S-1-5-18", "S-1-5-32-544" };
        var acl = file.GetAccessControl();
        if (new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl is null ||
            acl.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !trusted.Contains(owner.Value))
            throw new UnauthorizedAccessException("Service embedded-ssh.json requires SYSTEM or Administrators owner.");
        const FileSystemRights writeRights = FileSystemRights.Write | FileSystemRights.Delete |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & writeRights) != 0 &&
                !trusted.Contains(((SecurityIdentifier)rule.IdentityReference).Value))
                throw new UnauthorizedAccessException("Service embedded-ssh.json is writable by an untrusted account.");
    }
}
