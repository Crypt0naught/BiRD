using System.Globalization;
using System.Reflection;

namespace BetterRemoteDesktop;

// Display metadata, never an account identity or a control grant.
public static class ViewerClientMetadata
{
    public const int MaxVersionLength = 128;
    public static string CurrentVersion { get; } = RunningVersion();
    public static bool ValidVersion(string? value) => value is null || value.Length <= MaxVersionLength &&
        !value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format);
    public static bool ValidPlatform(string? value) => value is null or "android";
    public static bool ValidViewerPlatform(string? value) => value is null or "windows" or "android" or "android-tv" or "web";
    internal static Request ForRegistration(Request request) => request.Op == ViewerRegistry.Register
        ? request with { ClientVersion = string.IsNullOrWhiteSpace(request.ClientVersion) ? CurrentVersion : request.ClientVersion,
            ViewerPlatform = request.ViewerPlatform ?? "windows" } : request;

    private static string RunningVersion()
    {
        var entry = Assembly.GetEntryAssembly();
        var assembly = entry?.GetName().Name is "brd" or "brd-client" or "brd-dev" or "brd-endpoint"
            ? entry : typeof(ViewerClientMetadata).Assembly;
        string value = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString() ?? "Unknown";
        return ValidVersion(value) && !string.IsNullOrWhiteSpace(value) ? value : "Unknown";
    }
}
