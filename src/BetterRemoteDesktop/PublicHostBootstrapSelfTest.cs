using System.Security.Cryptography;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class PublicHostBootstrapSelfTest
{
    internal static void Run()
    {
        int passed = 0;
        void Check(bool ok, string label) { if (!ok) throw new Exception(label); passed++; Console.WriteLine("PASS " + label); }
        void Reject(Action action, string label)
        { try { action(); } catch (Exception e) when (e is InvalidDataException or InvalidOperationException or ArgumentException) { Check(true, label); return; } throw new Exception(label); }
        var config = new PublicHostBootstrap(1, "wss://nest.example.invalid/relay");
        using var file = new MemoryStream(); file.Write("MZ disposable public installer fixture"u8);
        byte[] prefix = file.ToArray();
        Check(PublicHostBootstrap.Read(file) is null, "Generic installer has no selected Nest");
        config.Append(file);
        Check(PublicHostBootstrap.Read(file) == config && file.ToArray().AsSpan(0, prefix.Length).SequenceEqual(prefix), "Public footer preserves the executable and selects the Nest");
        Check(DeploymentEnvelope.Read(file) is null, "Public metadata is not a private enrollment ticket");
        Check(config.ForInstall(false, false) == config, "Fresh installation selects public approval setup without a JSON file");
        Check(config.ForInstall(true, false) is null, "Existing installation ignores public setup and retains its enrollment");
        Check(config.ForInstall(false, true) is null, "Explicit private ticket takes precedence over public routing");
        Reject(() => config.Append(file), "Duplicate public configuration is refused");
        using var copy = new MemoryStream(); copy.Write(file.ToArray());
        byte[] privateTicket = "private disposable fixture"u8.ToArray();
        DeploymentEnvelope.Append(copy, privateTicket);
        Check(DeploymentEnvelope.Read(copy)!.SequenceEqual(privateTicket) && PublicHostBootstrap.Read(copy) is null,
            "Existing Nest private export can wrap a public installer without changing its private-ticket flow");
        Reject(() => config.Append(copy), "Private ticket can never become a public template");
        foreach (string bad in new[] { "http://example.invalid/relay", "ws://example.invalid/relay", "wss://user:password@example.invalid/relay", "wss://example.invalid/relay?token=secret", "wss://example.invalid/relay#secret", " wss://example.invalid/relay", "wss://example.invalid/relay\n" })
            Reject(() => new PublicHostBootstrap(1, bad).Validate(), "Invalid public relay rejected");
        Reject(() => new PublicHostBootstrap(2, config.Relay).Validate(), "Unknown bootstrap version rejected");
        new PublicHostBootstrap(1, "ws://127.0.0.1:12345/relay").Validate(); Check(true, "Loopback HTTP remains available to disposable fixtures");
        byte[] truncated = file.ToArray(); Array.Clear(truncated, truncated.Length - sizeof(int) - "BiRD public host v1!"u8.Length, sizeof(int));
        using var corrupt = new MemoryStream(truncated);
        Reject(() => PublicHostBootstrap.Read(corrupt), "Malformed public footer length fails closed");

        string root = Path.Combine(Path.GetTempPath(), "bird-public-host-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        try
        {
            string? code = HostDeployment.Stage(root, null, "physical", config.Relay);
            var status = HostDeployment.PublicStatus(root);
            Check(code is { Length: 12 } && status.Status == "Waiting for Nest approval" && status.Relay == config.Relay,
                "Fresh staging creates a pending approval code rather than enrollment credentials");
            string pending = Path.Combine(root, "host-only.json"); byte[] original = File.ReadAllBytes(pending);
            using var json = JsonDocument.Parse(original);
            Check(json.RootElement.GetProperty("approvalRequired").GetBoolean() && json.RootElement.GetProperty("ticket").ValueKind == JsonValueKind.Null,
                "Pending state has no ticket and explicitly requires approval");
            Check(!File.Exists(CloudTransport.SettingsPath(root)), "Staging public metadata cannot grant a host connection");
            Check(HostDeployment.Stage(root, null, "physical", config.Relay) == code && File.ReadAllBytes(pending).SequenceEqual(original),
                "Repeated same-Nest staging preserves the pending proof and code");
            Reject(() => HostDeployment.Stage(root, null, "physical", "wss://other.example.invalid/relay"), "Another Nest cannot replace pending enrollment");
            Check(File.ReadAllBytes(pending).SequenceEqual(original), "Rejected reassignment preserves existing state");
            Reject(() => HostDeployment.Stage(root, null, "physical", "http://other.example.invalid/relay"), "Insecure public staging rejected before writes");
            string ticketFile = Path.Combine(root, "fixture-ticket.json");
            File.WriteAllText(ticketFile, JsonSerializer.Serialize(new HostDeploymentTicket(config.Relay, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), "physical"), Wire.Json));
            Reject(() => HostDeployment.Stage(root, ticketFile, "physical", config.Relay), "Public and private enrollment modes cannot be combined");
            Check(File.ReadAllBytes(pending).SequenceEqual(original), "Invalid mode combination leaves pending state intact");
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine($"Public Host Only tests passed: {passed}.");
    }
}
