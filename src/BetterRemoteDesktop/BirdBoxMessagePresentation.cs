using System.Text.RegularExpressions;

namespace BetterRemoteDesktop;

// Display-only, extractive highlights. The stored/transmitted body is never changed.
internal static partial class BirdBoxMessagePresentation
{
    internal sealed record View(string Text, bool IsExcerpt);
    private const int HighlightBudget = 720;

    internal static View Readable(string original)
    {
        // Ordinary conversation, short code and links are already readable. Do
        // not treat a URL, a version number or a lone identifier as metadata.
        int identifiers = HashOrId().Matches(original).Count;
        bool jobPrefix = JobPrefix().IsMatch(original);
        int metadataLabels = MetadataLabel().Matches(original).Count;
        bool dense = original.Length > 1000 && (jobPrefix || identifiers >= 2 && metadataLabels >= 2) ||
            original.Length > 500 && identifiers >= 5 && metadataLabels > 0;
        if (!jobPrefix && original.Contains("```", StringComparison.Ordinal)) return new(original, false);
        if (!dense) return new(original, false);

        string withoutEnvelope = JobPrefix().Replace(original, "", 1);
        var sentences = Sentences().Split(withoutEnvelope).SelectMany(text => Clauses().Split(text))
            .Select(text => text.Trim().TrimEnd(';', ','))
            .Select(text => CaseInventory().IsMatch(text) && RunStatus().Match(text) is { Success: true } run ? run.Value : text)
            .Select((text, index) => new Sentence(text, index)).Where(item => item.Text.Length > 0).ToArray();
        var candidates = sentences.Where(item => !TechnicalInventory(item.Text) && item.Text.Length <= 320)
            .Select(item => (Item: item, Score: Score(item))).ToArray();
        if (candidates.Length == 0) return new(original, false);

        var chosen = new List<Sentence>();
        int used = 0;
        foreach (var candidate in candidates.OrderByDescending(item => item.Score).ThenBy(item => item.Item.Index))
        {
            if (candidate.Score < 20 || chosen.Count >= 5 || used + candidate.Item.Text.Length > HighlightBudget) continue;
            chosen.Add(candidate.Item); used += candidate.Item.Text.Length + 2;
        }
        // Do not manufacture prose or show disconnected hash fragments when no
        // usable statement survives. The bounded original view remains available.
        if (chosen.Count == 0) return new(original, false);
        string readable = string.Join("\n", chosen.OrderBy(item => item.Index).Select(item => item.Text));
        return new(readable, readable != original);
    }

    private sealed record Sentence(string Text, int Index);

    private static bool TechnicalInventory(string text)
    {
        if (HashOrId().IsMatch(text) || AbsolutePath().IsMatch(text) || MachineToken().IsMatch(text) || CaseInventory().IsMatch(text)) return true;
        if (text.StartsWith("```", StringComparison.Ordinal)) return true;
        // Long slash-delimited inventories and implementation descriptions stay
        // in the original. Short, meaningful constraints remain eligible.
        return text.Count(character => character == '/') >= 3;
    }

    private static int Score(Sentence item)
    {
        string text = item.Text;
        int score = item.Index == 0 ? 65 : item.Index == 1 ? 35 : 0;
        if (ActionOrOutcome().IsMatch(text)) score += 65;
        if (Constraint().IsMatch(text)) score += 55;
        if (text.StartsWith("Data only", StringComparison.OrdinalIgnoreCase)) score += 30;
        if (Implementation().IsMatch(text)) score -= 45;
        return score;
    }

    [GeneratedRegex(@"\b(?:[0-9a-fA-F]{32,}|[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12})\b", RegexOptions.CultureInvariant)]
    private static partial Regex HashOrId();
    [GeneratedRegex(@"\A\s*\[job\s*:[^\]\r\n]{1,512}\]\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JobPrefix();
    [GeneratedRegex(@"(?<=[.!?])\s+(?=[A-Z\[""'])|\r?\n\s*\r?\n", RegexOptions.CultureInvariant)]
    private static partial Regex Sentences();
    [GeneratedRegex(@"(?<=[;,])\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Clauses();
    [GeneratedRegex(@"(?:\b[A-Za-z]:[\\/]|\\\\[^\s\\]+\\|(?<![:/])/(?:home|Users|tmp|var|opt)/)", RegexOptions.CultureInvariant)]
    private static partial Regex AbsolutePath();
    [GeneratedRegex(@"\b(?:job|sha-?256|commit|manifest|receipt|packet|artifact|handoff)\s*(?::|[0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MetadataLabel();
    [GeneratedRegex(@"\b(?:[A-Z][A-Z0-9]*(?:_[A-Z0-9]+){2,}|[qQ][0-9]{3,}|[rR][0-9]+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex MachineToken();
    [GeneratedRegex(@"\bAll\s*[0-9]+\s*cases\b|[0-9]+\s*(?:categories|unsupported|negatives)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CaseInventory();
    [GeneratedRegex(@"(?:new\s+)?(?:manual\s+)?(?:cases|tests)\s+(?:UNRUN|not run)\b[^.!?]*[.!?]?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RunStatus();
    [GeneratedRegex(@"\b(?:please|need(?:ed|s)?|request(?:ed)?|review|verdict|ready|released|blocked|failed|passed|hold|unrun|unmeasured|unverified|unconfirmed)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ActionOrOutcome();
    [GeneratedRegex(@"\b(?:no|not|only|remain(?:s)?|preserv(?:e|ed))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Constraint();
    [GeneratedRegex(@"(?:\b(?:signature|constructor|getter|delegates?|allocat(?:ion|e)|method|PrepareBytes|ComputeChecked|PrepareObservation|SourceFacts)\b|[A-Za-z]\([A-Za-z])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Implementation();
}
