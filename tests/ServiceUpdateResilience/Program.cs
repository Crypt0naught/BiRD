using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using BetterRemoteDesktop;

// Exercise the production verifier and updater task-consumption path. The shims
// below replace live service/account/filesystem locations; no host is contacted.
using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
string publicKey = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
var release = new BrdUpdateRelease(BrdUpdate.Service, BrdUpdate.Sequence + 1,
    DateTimeOffset.UtcNow.AddHours(1), 10, new string('A', 64));
byte[] payload = JsonSerializer.SerializeToUtf8Bytes(release, Wire.Json);
byte[] signature = signer.SignData(payload, HashAlgorithmName.SHA256);
byte[] valid = Envelope(payload, signature);
byte[] tamperedSignature = (byte[])signature.Clone();
tamperedSignature[0] ^= 1;
byte[] tampered = Envelope(payload, tamperedSignature);
int passed = 0;

Check(BrdUpdate.VerifyManifest(valid, BrdUpdate.Service, publicKey, DateTimeOffset.UtcNow) == release,
    "a correctly signed manifest remains accepted");
try
{
    BrdUpdate.VerifyManifest(tampered, BrdUpdate.Service, publicKey, DateTimeOffset.UtcNow);
    throw new Exception("Tampered manifest was accepted.");
}
catch (InvalidDataException ex)
{
    Check(ex.Message == "The update manifest signature is invalid.", "a tampered signature remains rejected");
}

await RejectedCheck("tampered-signature", () =>
    BrdUpdate.VerifyManifest(tampered, BrdUpdate.Service, publicKey, DateTimeOffset.UtcNow));
await RejectedCheck("oversized-manifest", () =>
    BrdUpdate.VerifyManifest(new byte[BrdUpdate.ManifestLimit + 1], BrdUpdate.Service, publicKey, DateTimeOffset.UtcNow));
await RejectedCheck("malformed-json", () =>
    BrdUpdate.VerifyManifest("{"u8.ToArray(), BrdUpdate.Service, publicKey, DateTimeOffset.UtcNow));
await RejectedCheck("wrong-component", () =>
    BrdUpdate.VerifyManifest(valid, BrdUpdate.Viewer, publicKey, DateTimeOffset.UtcNow));
await RejectedCheck("canceled-check", () => throw new OperationCanceledException());
await RejectedCheck("network-failure", () => throw new HttpRequestException("Synthetic network failure."));

// Preserve the distinction between a rejected update and an unexpected defect.
using (var updater = new ServiceUpdates(CancellationToken.None))
{
    Set(updater, "check", Task.FromException<BrdUpdate.Staged?>(new NullReferenceException("Synthetic unexpected defect.")));
    try { updater.Tick(null, null); throw new Exception("Unexpected defect was swallowed."); }
    catch (NullReferenceException) { Check(true, "unexpected defects are not silently swallowed"); }
    Check(Get(updater, "check") is null, "faulted task ownership is released even for an unexpected defect");
}
Console.WriteLine($"PASS: {passed} service update resilience assertions; synthetic files: {WindowsHostService.Root}");
return;

byte[] Envelope(byte[] body, byte[] signed) => JsonSerializer.SerializeToUtf8Bytes(new BrdUpdateEnvelope(body, signed), Wire.Json);
void Check(bool condition, string description)
{
    if (!condition) throw new Exception("FAIL: " + description);
    passed++;
    Console.WriteLine("PASS: " + description);
}
async Task RejectedCheck(string name, Func<object?> verify)
{
    using var updater = new ServiceUpdates(CancellationToken.None);
    WindowsHostService.Messages.Clear();
    // The actual verifier fails on a background task, just as Prepare does.
    Task<BrdUpdate.Staged?> pending = Task.Run(new Func<BrdUpdate.Staged?>(() =>
    {
        verify();
        throw new Exception("The rejected fixture unexpectedly passed verification.");
    }));
    try { await pending; }
    catch (Exception ex) when (ex is InvalidDataException or JsonException or OperationCanceledException or HttpRequestException) { }
    Set(updater, "check", pending);
    Set(updater, "manual", true);
    Check(!updater.Tick(null, null), name + ": rejection does not escape the updater tick or begin installation");
    Check(Get(updater, "check") is null && Get(updater, "staged") is null && Equals(Get(updater, "manual"), false),
        name + ": failed check, candidate, and manual request are cleared");
    Check(ServiceUpdates.ReadProgress()?.Stage == "Failed" && WindowsHostService.Messages.Count > 0,
        name + ": failure is visible in progress and the service log");
    for (int i = 0; i < 3; i++) Check(!updater.Tick(null, null), name + ": subsequent supervisor tick continues " + (i + 1));
}
void Set(ServiceUpdates updater, string name, object value) =>
    typeof(ServiceUpdates).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(updater, value);
object? Get(ServiceUpdates updater, string name) =>
    typeof(ServiceUpdates).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(updater);

namespace BetterRemoteDesktop
{
    internal static class Wire { internal static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web); }
    public sealed record CloudEndpoint(string Url, string HostId, string Key);
    internal static class NestUpdateTrust { internal static string? Read(string relay) => null; }
    internal static class NestProtocol { internal static Uri AccountUri(string relay) => new(relay); }
    internal static class CloudTransport
    {
        internal static IEnumerable<CloudEndpoint> ReadHostEndpoints(string directory) => [];
    }
    internal static class WindowsHostService
    {
        internal static string Root { get; } = Path.Combine(AppContext.BaseDirectory, "fixture-" + Guid.NewGuid().ToString("N"));
        internal static string StateDirectory => Path.Combine(Root, "State");
        internal static List<string> Messages { get; } = [];
        internal static void Log(string message) => Messages.Add(message);
    }
    internal static class ConsoleWorker
    {
        internal sealed class WorkerProcess { internal bool HasExited => false; }
        internal sealed class UpdateEvents
        {
            internal EventWaitHandle Manual { get; } = new(false, EventResetMode.ManualReset);
            internal EventWaitHandle Request { get; } = new(false, EventResetMode.ManualReset);
            internal EventWaitHandle Ready { get; } = new(false, EventResetMode.ManualReset);
        }
    }
}
