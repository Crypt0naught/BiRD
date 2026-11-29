using System.Text.Json;

namespace BetterRemoteDesktop;

internal sealed record BirdsEyeDesign(int Format, int RowHeight, float NameFontPoints, float VersionFontPoints,
    BirdsEyeDesign.Column[] Columns, Dictionary<string, string> Labels)
{
    internal sealed record Column(string Key, int Width, string? Icon);
    internal static BirdsEyeDesign Shared { get; } = Read();
    internal int Width(string key) => Columns.Single(c => c.Key == key).Width;
    private static BirdsEyeDesign Read()
    {
        using var source = typeof(BirdsEyeDesign).Assembly.GetManifestResourceStream("BiRD.BirdsEye.Design.json")
            ?? throw new InvalidDataException("Missing shared Bird's Eye design.");
        var value = JsonSerializer.Deserialize<BirdsEyeDesign>(source, Wire.Json)
            ?? throw new InvalidDataException("Missing shared Bird's Eye design.");
        if (value.Format != 1 || value.Columns is null || value.Labels is null || value.RowHeight is < 48 or > 100 ||
            value.NameFontPoints is < 8 or > 24 || value.VersionFontPoints is < 8 or > 24 ||
            !value.Columns.Select(c => c.Key).SequenceEqual(new[] { "online", "machine", "viewers", "activity", "notice", "local" }) ||
            value.Columns.Any(c => c.Width is < 0 or > 100) || value.Width("machine") != 0 ||
            new[] { "title", "search", "versionPrefix", "offlineVersionPrefix", "unknownVersion", "unknownViewers", "verifiedLocal" }.Any(k => !value.Labels.ContainsKey(k)))
            throw new InvalidDataException("Invalid shared Bird's Eye design.");
        return value;
    }
}
