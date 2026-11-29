using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using BetterRemoteDesktop;
using Microsoft.AspNetCore.HttpOverrides;

namespace BetterRemoteDesktop.Endpoint;

public sealed record Enrollment(string Id, string Name, string HostKey, string ViewerKey, string? MachineKind = null,
    string? RelayUrl = null, DateTimeOffset? EnrolledAt = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeploymentProof { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PublicDeployment { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NotForCodex { get; init; }
    public DateTimeOffset? PreviewUntil { get; init; }
    [JsonIgnore]
    public bool WorkerEligible => PreviewUntil is null && !NotForCodex && MachineKind is "vm" or "physical";
}
public sealed record EndpointConfig(string AdminKey, Enrollment[] Hosts, string[] Allow, string[] Deny, bool AllowOnly = false, int MaxConnections = 1024)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeploymentPermit[]? DeploymentPermits { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NestDeploymentSettings? DeploymentSettings { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeploymentRequest[]? DeploymentRequests { get; init; }
    public int UploadBudgetKbps { get; init; } = 10_000;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DownloadBudgetKbps { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LocalOnly { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AgenticEnabled { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? WireGuardEnabled { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? QuicRelayEnabled { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? QuicRelayPort { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QuicRelayHost { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? MediaHubEnabled { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? WebViewerEnabled { get; init; }
    public static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public static EndpointConfig Load(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonSerializer.Deserialize<EndpointConfig>(file, Wire.Json) ?? throw new InvalidDataException("Missing Nest configuration.");
            }
            catch (IOException) when (attempt < 4) { Thread.Sleep(10); }
        }
    }

    public void Save(string path)
    {
        string staged = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, this, Wire.Json);
                file.Flush(flushToDisk: true);
            }
            File.Move(staged, path, true);
        }
        finally { File.Delete(staged); }
    }

    internal static EndpointConfig Update(string path, Func<EndpointConfig, EndpointConfig> change)
    {
        long start = Stopwatch.GetTimestamp();
        FileStream held;
        while (true)
        {
            try { held = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); break; }
            catch (IOException) when (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(2)) { Thread.Sleep(25); }
        }
        using (held)
        {
            var current = Load(path);
            var next = change(current);
            if (!ReferenceEquals(next, current)) next.Save(path);
            return next;
        }
    }
}

public sealed record AdminCommand(string Op, string? Value = null);
