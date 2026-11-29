namespace BetterRemoteDesktop;

internal static class NestHandoffSelfTest
{
    internal static void Run()
    {
        int checks = 0;
        void Check(bool passed, string description)
        { if (!passed) throw new InvalidOperationException(description); checks++; Console.WriteLine("PASS " + description); }
        Check(new Uri(NestProtocol.DefaultRelay).Host.EndsWith(".invalid", StringComparison.Ordinal), "generic defaults do not point to an existing owner's Nest");
        Check(NestProtocol.McpDownloadUri("wss://first.example.invalid:9443/relay").AbsoluteUri == "https://first.example.invalid:9443/download/mcp/",
            "MCP download uses the selected Nest authority and HTTPS port");
        Check(NestProtocol.McpDownloadUri("ws://127.0.0.1:47991/relay").AbsoluteUri == "http://127.0.0.1:47991/download/mcp/",
            "isolated local Nest handoffs retain their own loopback port");
        foreach (string relay in new[] { "wss://first.example.invalid/relay", "wss://second.example.invalid/relay" })
        {
            string handoff = NestProtocol.CodexSeedHandoff(new("synthetic-seed", DateTimeOffset.UtcNow.AddMinutes(1)), relay, "Fixture computer");
            string other = relay.Contains("first.", StringComparison.Ordinal) ? "second.example.invalid" : "first.example.invalid";
            Check(handoff.Contains(NestProtocol.McpDownloadUri(relay).AbsoluteUri, StringComparison.Ordinal) && !handoff.Contains(other, StringComparison.Ordinal) &&
                handoff.Contains("nest-register", StringComparison.Ordinal) && handoff.Contains("nest-login", StringComparison.Ordinal) &&
                handoff.Contains("nest-session-status", StringComparison.Ordinal),
                "a generated seed handoff stays within its Nest and covers new login creation and session reuse");
        }
        string guide = NestProtocol.McpHandoffGuide("wss://first.example.invalid/relay");
        Check(guide.Contains("STDIO", StringComparison.Ordinal) && guide.Contains("job-tagged", StringComparison.Ordinal) &&
            guide.Contains("observer", StringComparison.Ordinal) && guide.Contains("CLI", StringComparison.Ordinal) && guide.Contains("does not wake", StringComparison.Ordinal),
            "MCP handoffs explain setup, capabilities and CLI boundaries");
        Check(guide.Contains("bird_register", StringComparison.Ordinal) && guide.Contains("bird_inbox_alerts", StringComparison.Ordinal) &&
            guide.Contains("ssh-shell", StringComparison.Ordinal) && guide.Contains("wg-register", StringComparison.Ordinal) &&
            guide.Contains("read your inbox directly", StringComparison.Ordinal),
            "MCP handoffs summarize registration, messaging, SSH, WireGuard and inbox reading");
        foreach (string invalid in new[] { "wss://user:secret@first.example.invalid/relay", "wss://first.example.invalid/relay?token=synthetic" })
        {
            bool refused = false;
            try { _ = NestProtocol.McpDownloadUri(invalid); } catch (ArgumentException) { refused = true; }
            Check(refused, "MCP download derivation refuses credential-bearing relay URLs");
        }
        Console.WriteLine($"Nest handoff self-test passed: {checks}.");
    }

    internal static void RunDeployment()
    {
        int checks = 0;
        void Check(bool passed, string description)
        { if (!passed) throw new InvalidOperationException(description); checks++; Console.WriteLine("PASS " + description); }
        string root = Path.Combine(Path.GetTempPath(), "brd-handoff-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string empty = Path.Combine(root, "unselected");
            Directory.CreateDirectory(empty);
            bool refused = false;
            try { HostDeployment.Stage(empty, null, "physical"); } catch (InvalidOperationException) { refused = true; }
            Check(refused && !File.Exists(Path.Combine(empty, "host-only.json")), "a generic fresh host cannot enroll into a publisher's default Nest");
            foreach (string site in new[] { "first", "second" })
            {
                string directory = Path.Combine(root, site); Directory.CreateDirectory(directory);
                string relay = $"wss://{site}.example.invalid/relay", ticket = Path.Combine(root, site + ".json");
                File.WriteAllText(ticket, System.Text.Json.JsonSerializer.Serialize(new HostDeploymentTicket(relay, new string('A', 64), "physical"), Wire.Json));
                HostDeployment.Stage(directory, ticket, "physical");
                HostDeployment.Stage(directory, null, "physical");
                Check(HostDeployment.PublicStatus(directory).Relay == relay, "ticket-based host staging and repeat setup retain the issuing Nest");
            }
        }
        finally
        {
            if (Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) &&
                Path.GetFileName(root).StartsWith("brd-handoff-test-", StringComparison.Ordinal)) Directory.Delete(root, true);
        }
        Console.WriteLine($"Isolated Nest host staging tests passed: {checks}. No installed state or services used.");
    }
}
