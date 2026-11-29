using System.Text.Json;

namespace BetterRemoteDesktop;

// An optional, expiring administrator override for unbenchmarked hardware.
// Qualified hardware uses native dimensions through the ordinary policy.
internal sealed record NativeVideoTrial(DateTimeOffset ExpiresUtc)
{
    private const string FileName = "native-video-trial.json";
    internal const int InitialBitrate = 3_000_000, MaximumBitrate = 4_500_000;
    internal bool Active(DateTimeOffset now) => ExpiresUtc > now && ExpiresUtc <= now.AddHours(2);
    internal static bool Fits(Size size) => size.Width is >= 48 and <= 1920 && size.Height is >= 48 and <= 1088 &&
        size.Width % 2 == 0 && size.Height % 2 == 0;
    internal static NativeVideoTrial? Read(string directory, DateTimeOffset now)
    {
        try
        {
            var trial = JsonSerializer.Deserialize<NativeVideoTrial>(File.ReadAllText(Path.Combine(directory, FileName)), Wire.Json);
            return trial?.Active(now) == true ? trial : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
    internal static NativeVideoTrial Arm(string directory, int minutes)
    {
        if (minutes is < 1 or > 120) throw new ArgumentOutOfRangeException(nameof(minutes), "Use 1 to 120 minutes.");
        var trial = new NativeVideoTrial(DateTimeOffset.UtcNow.AddMinutes(minutes));
        string path = Path.Combine(directory, FileName), temporary = path + "." + Guid.NewGuid().ToString("N");
        try { File.WriteAllText(temporary, JsonSerializer.Serialize(trial, Wire.Json)); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return trial;
    }
    internal static void Disarm(string directory) => File.Delete(Path.Combine(directory, FileName));
}
