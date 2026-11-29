using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace BetterRemoteDesktop.Dev;

internal static class DevProgram
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["version"] or ["--version"]) return PrintVersion();
        if (args.Length > 0 && args[0] is "doctor" or "connect" or "diagnose" or "profiles" or "run")
            return CodexCli.Run(args);
        if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
        {
            Console.WriteLine("""
BetterRemoteDesktop Dev

  brd-dev version                 Build identity, SHA-256, and local capabilities
  brd-dev time-check [--connection connection.json | --session FILE --machine ID]
  brd-dev doctor --state ABSOLUTE_PERSISTENT_DIRECTORY
  brd-dev connect --state DIR --name NAME --seed-file FILE [--nest-url WSS_URL]
  brd-dev connect --state DIR --name NAME --connection PAIRING_FILE
  brd-dev connect --state DIR --name NAME --guest-connection PROTECTED_GUEST_FILE
  brd-dev diagnose --state DIR --name NAME
  brd-dev profiles --state DIR
  brd-dev run --state DIR --name NAME -- status|screenshot|live-view|key|text|files [OPTIONS]

  brd-dev status|screenshot|move|click|drag|scroll|key|text --connection connection.json
  brd-dev click --connection connection.json --x 300 --y 240 [--modifiers Ctrl+Shift]
      Use --image-metadata FILE.json with move, click or drag for JPEG pixel coordinates.
      Add --request-control to wait for the controller's approval before sending input.
  brd-dev screenshot --connection connection.json --out screen.jpg [--focused-window] [--quality 90]
  brd-dev live-view --connection connection.json --out latest.jpg [--width 960] [--duration SECONDS] [--text-focus]
  brd-dev files|send-file|save-file --connection connection.json
  brd-dev handoff-target --connection connection.json
  brd-dev handoff-file --connection connection.json --target ID --user-session N --user-sid SID --destination inbox --id GUID --path FILE --length BYTES --sha256 HEX
  brd-dev handoff-status --connection connection.json --target ID --user-session N --user-sid SID --destination inbox --id GUID --name FILE --length BYTES --sha256 HEX
  brd-dev host --listen ADDRESS [--keep-awake] [--share-files]
  brd-dev init [--state DIR] [--port PORT]
  brd-dev export --address ADDRESS --out connection.json [--state DIR]
  brd-dev jobs-init --state DIR --enrollment DIR [--port 47993]
  brd-dev jobs-host --state DIR --tasks tasks.json [--listen IP]
  brd-dev jobs-export --state DIR --out pairing.json [--address LAN_IP]
  brd-dev seed-create --state DIR [--address LAN_IP] [--nest-url WSS_URL]
  brd-dev nest-login|nest-register --session FILE --username NAME (--windows-credential | --password-file FILE) [--nest-url WSS_URL]
  brd-dev nest-import --session FILE --connection pairing.json --id GUID --name NAME
  brd-dev nest-seed --session FILE --seed-file FILE --out pairing.json
  brd-dev nest-seed --seed-file FILE --out guest.bin [--nest-url WSS_URL]
  brd-dev status|screenshot|view|key|text|click --guest-connection guest.bin
  brd-dev nest-assigned --session FILE
  brd-dev nest-session-status --session FILE   Reuse/check an existing login without reading credentials
  brd-dev nest-agents --session FILE [--projects CRS,BiRD]
  brd-dev nest-agent --session FILE --request-file request.json
  brd-dev nest-job --session FILE --request-file job.json
      Read-only JSON: {"op":"job-read","agent":"OWN_AGENT_UUID","jobTag":"EXISTING_TAG"}
  brd-dev nest-agent-watch --session FILE [--after CURSOR] [--timeout SECONDS]
  brd-dev nest-agent-send-file --session FILE --agent-id UUID --recipient UUID --id UUID --path FILE
  brd-dev nest-agent-save-file --session FILE --agent-id UUID --id UUID --out FILE
  brd-dev nest-codex-agent --session FILE --agent-id UUID --codex-url URL --codex-thread UUID --accept-messages [--projects CRS,BiRD]
  brd-dev nest-codex-alerts --session FILE --agent-id UUID --codex-url URL --codex-thread UUID
  brd-dev nest-birdbox-alerts --session FILE --agent-id UUID --codex-thread UUID
  brd-dev agent-session --session FILE --machine ID --codex-url URL --codex-thread UUID
  brd-dev nest-machines --session FILE [--tag testing]
  brd-dev nest-reserve --session FILE --machine ID --id GUID --lease-file FILE [--minutes 30]
  brd-dev nest-release --session FILE --lease-file FILE
  brd-dev job-tasks --connection pairing.json --lease-file FILE
  brd-dev job-start --connection pairing.json --lease-file FILE --id GUID --name TASK
  brd-dev job-status|job-cancel --connection pairing.json --lease-file FILE --id GUID
  brd-dev ssh-gateway --config FILE     OpenSSH forced command for status and approved jobs

Use --session FILE --machine ID for Nest-granted desktop access.
For job commands, --session FILE can replace --connection and uses the machine in the lease.

Desktop hosting and desktop pairing export require an elevated administrator.
Run the desktop host in the signed-in session and the job host under a standard account.
Remote input obeys the host's control lease.
handoff-file requires host userHandoff:1, enabled file sharing and the selected normal console desktop.
It saves to the selected ordinary user's BiRD inbox and verifies saved length/SHA-256; no clipboard or input takeover.
Progress is JSONL on stderr. Lost acknowledgement means unknown delivery; never retry with a new ID blindly.
handoff-status requires userHandoffStatus:1 and observes only the retained UUID's path metadata; it does not verify contents or resend.
Desktop CLI commands automatically report CLI activity to hosts advertising cliActivity.
The normal Codex badge shows CLI activity; a green glow shows a linked agent-session connection.
No Codex account role is required. --agent codex remains an explicit activity label for older compatible hosts.
agent-session starts as an observer. Use its JSONL status/acquire/release commands with the current epoch.
See AGENT-SESSIONS.md for complete launch and control-loss examples.
""");
            return 0;
        }
        if (args[0] is "time-check" or "status" or "screenshot" or "live-view" or "move" or "click" or "drag" or "scroll" or "key" or "text" or "host" or "init" or "export"
            or "files" or "send-file" or "save-file" or "handoff-target" or "handoff-file" or "handoff-status" or "seed-create" or "ssh-gateway" or "view" or "agent-session" || args[0].StartsWith("nest-", StringComparison.Ordinal)
            || args[0].StartsWith("job-", StringComparison.Ordinal) || args[0].StartsWith("jobs-", StringComparison.Ordinal))
            return BetterRemoteDesktop.Program.Main(args);
        Console.Error.WriteLine("Unknown Dev command. Run brd-dev help.");
        return 1;
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Empty assembly location identifies the bundled executable.")]
    private static int PrintVersion()
    {
        var assembly = typeof(DevProgram).Assembly;
        string binary = string.IsNullOrEmpty(assembly.Location) ? Environment.ProcessPath! : assembly.Location;
        using var file = File.OpenRead(binary);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, schema = "bird.cli.version.v1",
            version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? assembly.GetName().Version?.ToString(),
            binary, sha256 = Convert.ToHexString(SHA256.HashData(file)), capabilities = new
            { automaticCliActivity = true, persistentAgentSession = true, observerDefault = true,
                explicitEpochControl = true, focusedScreenshot = true, userHandoff = 1, userHandoffStatus = 1, requiresHostNegotiation = true } }, Wire.Json));
        return 0;
    }
}
