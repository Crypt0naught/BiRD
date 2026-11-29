using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal static class NestSessionHttpSelfTest
{
    internal static async Task Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "brd-session-http-" + Guid.NewGuid().ToString("N"));
        Identity.ProtectDirectory(root);
        using var stop = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task? hosting = null;
        WebApplication? app = null;
        using var accounts = new NestAccounts(Path.Combine(root, "nest.bin"));
        var counts = new ConcurrentDictionary<string, int>();
        try
        {
            int port = FreePort(), hostPort;
            do { hostPort = FreePort(); } while (port == hostPort);
            string hostState = Path.Combine(root, "synthetic-host");
            var identity = Identity.Create(hostState, hostPort);
            var profile = new NestProfile(Guid.NewGuid(), "Synthetic machine", new("127.0.0.1", hostPort, identity.Fingerprint, identity.Token));
            File.WriteAllText(Path.Combine(root, "profile.json"), JsonSerializer.Serialize(profile, Wire.Json));
            var builder = WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
            builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
            app = builder.Build();
            app.MapPost("/relay", async (HttpContext context) =>
            {
                var command = await context.Request.ReadFromJsonAsync<NestCommand>(Wire.Json, deadline.Token) ?? throw new IOException();
                counts.AddOrUpdate(command.Op, 1, (_, value) => value + 1);
                string header = context.Request.Headers.Authorization.ToString();
                var result = accounts.Execute(command, header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : null, "fixture-" + Guid.NewGuid());
                context.Response.StatusCode = result.Status;
                await context.Response.WriteAsJsonAsync(result.Reply, Wire.Json, deadline.Token);
            });
            // Avoid writing this synthetic Nest's key into any shared user trust directory.
            app.MapGet("/download/updates/key", () => Results.NotFound());
            app.MapGet("/fixture-count/{op}", (string op) => counts.GetValueOrDefault(op).ToString());
            await app.StartAsync(deadline.Token);
            hosting = new Host(hostState, IPAddress.Loopback, true, false, false).Run(stop.Token, _ => { });
            string client = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../BetterRemoteDesktop.Client/bin/Release/net10.0-windows/brd-client.dll"));
            await Child(client, ["--session-http-test", $"ws://127.0.0.1:{port}/relay", root], 0);

            string session = Path.Combine(root, "cli-session.bin");
            var login = accounts.Execute(new("register", "cli_fixture", "synthetic-cli-password"), null, "fixture-cli").Reply.Login!;
            PrivateNestFile.Write(session, new { relay = $"ws://127.0.0.1:{port}/relay", login = login with { Expires = login.Expires.AddDays(30) } }, 8192);
            string core = typeof(NestProtocol).Assembly.Location;
            string status = await Child(core, ["nest-session-status", "--session", session], 0);
            using (var parsed = JsonDocument.Parse(status))
                if (!parsed.RootElement.GetProperty("ok").GetBoolean() || !parsed.RootElement.GetProperty("data").GetProperty("valid").GetBoolean()) throw new Exception("Valid session status failed.");
            if (counts.GetValueOrDefault("login") != 0) throw new Exception("Status attempted an automatic login.");
            Console.WriteLine("PASS fresh CLI process reuses the existing protected session without login or registration");
            using (var stored = PrivateNestFile.Read<JsonDocument>(session, 8192)!)
                if (stored.RootElement.GetProperty("login").GetProperty("expires").GetDateTimeOffset() != login.Expires) throw new Exception("Authoritative CLI deadline was not persisted.");
            Console.WriteLine("PASS authoritative CLI status repairs an incorrect cached future expiry without extending the server deadline");
            accounts.Execute(new("logout"), login.Token, "fixture-logout");
            string rejected = await Child(core, ["nest-session-status", "--session", session], 2);
            if (!rejected.Contains("session-rejected", StringComparison.Ordinal) || counts.GetValueOrDefault("login") != 0) throw new Exception("Rejected-session classification or retry policy failed.");
            Console.WriteLine("PASS CLI revocation reports one typed next action without automatic credential attempts");
            string missing = await Child(core, ["nest-session-status", "--session", Path.Combine(root, "missing.bin")], 2);
            if (!missing.Contains("session-missing", StringComparison.Ordinal)) throw new Exception("Missing session classification failed.");
            Console.WriteLine("PASS missing protected session is distinct from rejected authentication");
            foreach (object invalid in new object[] { new { relay = $"ws://127.0.0.1:{port}/relay", login = (object?)null },
                new { relay = (string?)null, login }, new { relay = $"ws://127.0.0.1:{port}/relay", login = login with { Token = "invalid" } },
                new { relay = $"ws://127.0.0.1:{port}/relay", login = login with { Username = "bad user" } } })
            {
                string malformed = Path.Combine(root, "malformed-" + Guid.NewGuid().ToString("N") + ".bin");
                PrivateNestFile.Write(malformed, invalid, 8192);
                string result = await Child(core, ["nest-session-status", "--session", malformed], 2);
                if (!result.Contains("session-invalid", StringComparison.Ordinal)) throw new Exception("Malformed protected session was not classified.");
            }
            Console.WriteLine("PASS null login, null relay, malformed token and malformed username are classified without raw-data output");
            Console.WriteLine("Nest session HTTP/process integration passed; isolated users, state, TLS host and listeners only.");
        }
        finally
        {
            stop.Cancel(); if (hosting is not null) { try { await hosting; } catch (OperationCanceledException) { } }
            if (app is not null) { await app.StopAsync(); await app.DisposeAsync(); }
            if (Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) &&
                Path.GetFileName(root).StartsWith("brd-session-http-", StringComparison.Ordinal)) Directory.Delete(root, true);
        }
    }

    private static int FreePort() { using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port; }
    private static async Task<string> Child(string assembly, string[] arguments, int expected)
    {
        string exe = Environment.ProcessPath!;
        if (!Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) throw new Exception("Run this fixture through dotnet.");
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(assembly); foreach (string arg in arguments) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        try { await process.WaitForExitAsync(timeout.Token); } catch { process.Kill(entireProcessTree: true); throw; }
        string text = await output;
        if (process.ExitCode != expected) throw new Exception("Synthetic child failed: " + await error + text);
        if (arguments[0] == "--session-http-test") Console.Write(text);
        return text;
    }
}
