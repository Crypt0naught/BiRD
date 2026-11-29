using System.Text.RegularExpressions;

namespace BetterRemoteDesktop;

public static class CodexSessionDisplayName
{
    public static string Short(string name)
    {
        name = name.Trim();
        if (name.Equals("Director of BiRD Development", StringComparison.OrdinalIgnoreCase)) return "BiRD Director";
        if (name.Equals("TeamA development", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("TeamA development - ", StringComparison.OrdinalIgnoreCase)) return "TeamA";
        if (Regex.IsMatch(name,
            @"^Coordinator(?:\s*[-–—]\s*|\s+)(?:successor\s+)?\d{1,2}/\d{1,2}(?:/\d{2,4})?(?:\s+.*)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return "Coordinator";
        // Repair only the known separator variants in this registered label.
        // Other titles and Human · account names keep their original wording.
        if (new[] { "Worker — ", "Worker – ", "Worker - ", "Worker ΓÇö ", "Worker â€” " }
            .Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))) return "Worker";
        return name;
    }
}
