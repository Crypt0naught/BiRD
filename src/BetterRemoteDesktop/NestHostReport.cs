using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace BetterRemoteDesktop;

public sealed record NestHostReport(string MachineId, string Hostname, string Version, string Build,
    string[] Addresses, string[] Domains, ConnectedViewer? Controller, ConnectedViewer[]? Viewers = null, ViewerActivity? Activity = null,
    LocalNetworkAddress[]? Networks = null, NestRecentTrigger[]? CodexActivities = null, LiveDesktopActivity[]? LiveViews = null,
    HostVideoCapacity? VideoCapacity = null, HostVideoTiming? VideoTiming = null)
{
    // Compare host identity on the Nest machine, without publishing the Windows machine GUID.
    public static string LocalMachineId { get; } = ReadMachineId();
    private static string ReadMachineId()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            return key?.GetValue("MachineGuid") is string id
                ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))) : "";
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return ""; }
    }

    internal static NestHostReport Capture(ConnectedViewer? controller, IPAddress? listen = null)
    {
        var addresses = new List<string>();
        var domains = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
            {
                var properties = nic.GetIPProperties();
                addresses.AddRange(properties.UnicastAddresses.Select(a => a.Address).Where(a => !IPAddress.IsLoopback(a)).Select(a => a.ToString()));
                if (!string.IsNullOrWhiteSpace(properties.DnsSuffix)) domains.Add(Environment.MachineName + "." + properties.DnsSuffix);
            }
        }
        catch (NetworkInformationException) { }
        return new(LocalMachineId, Environment.MachineName, BrdHostAbout.RunningVersion,
            typeof(Host).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? BrdHostAbout.RunningVersion,
            addresses.Distinct().Take(32).ToArray(), domains.Distinct(StringComparer.OrdinalIgnoreCase).Take(16).ToArray(), controller,
            Networks: LocalNetwork.Advertisements().Where(n => listen is null ||
                IPAddress.TryParse(n.Address, out var ip) && ip.AddressFamily == listen.AddressFamily &&
                (listen.Equals(IPAddress.Any) || listen.Equals(IPAddress.IPv6Any) || ip.Equals(listen))).ToArray());
    }

    public bool Valid() => MachineId is { Length: 0 or 64 } && MachineId.All(Uri.IsHexDigit) &&
        Safe(Hostname, 253) && Safe(Version, 80) && Safe(Build, 160) && Addresses is { Length: <= 32 } &&
        Addresses.All(a => a is { Length: <= 64 } && IPAddress.TryParse(a, out _)) && Domains is { Length: <= 16 } &&
        Domains.All(d => d is { Length: <= 253 } && Uri.CheckHostName(d) == UriHostNameType.Dns) &&
        (Networks is null || Networks.Length <= 32 && Networks.All(n => n is not null && IPAddress.TryParse(n.Address, out var ip) &&
            LocalNetwork.Usable(ip) && n.PrefixLength > 0 && n.PrefixLength <= ip.GetAddressBytes().Length * 8)) &&
        (Controller is null || ValidViewer(Controller)) && (Viewers is null || Viewers.Length <= 64 && Viewers.All(ValidViewer)) &&
        (Activity is null || ValidViewer(Activity.Actor) && Activity.Actor.ClientKind is "cli" or "codex") &&
        (CodexActivities is null || CodexActivities.Length <= 64 &&
            CodexActivities.All(value => ValidToolActivity(value) && value.MachineName is null)) &&
        LiveDesktopActivity.Valid(LiveViews, ValidViewer) && (VideoCapacity is null || VideoCapacity.Valid()) &&
        (VideoTiming is null || VideoTiming.Valid());
    public static bool ValidToolActivity(NestRecentTrigger? value) => value is { Kind: "codex-tool", Actor: not null } &&
        value.At >= DateTimeOffset.UnixEpoch && value.At < DateTimeOffset.MaxValue && ValidViewer(value.Actor) &&
        value.Actor.ClientKind is "cli" or "codex" && value.Id is not null && value.Source is not null && value.Tool is not null &&
        new CodexToolCall(value.Id, value.Source, value.Tool).Valid() && value.SessionName is null &&
        (value.MachineName is null || Safe(value.MachineName, 128));
    private static bool ValidViewer(ConnectedViewer? value) => value is not null && Safe(value.Id, 64) && Safe(value.Name, 80) &&
        value.ClientKind is (null or "codex" or "cli") && (value.AgentThread is null || Guid.TryParse(value.AgentThread, out _)) &&
        ViewerClientMetadata.ValidVersion(value.Version) && ViewerClientMetadata.ValidPlatform(value.InteractionPlatform);
    private static bool Safe(string? value, int max) => value is { Length: > 0 } && value.Length <= max && !value.Any(char.IsControl);
}
