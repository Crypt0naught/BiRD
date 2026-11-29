using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed record LanDeploymentProgress(string Stage, int Percent, string Message);
internal static class LanHostDeployment
{
    internal static async Task Push(string address, string username, string password, string package,
        IProgress<LanDeploymentProgress> progress, CancellationToken ct)
    {
        if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.Broadcast) || !LocalNetwork.IsLocalPeer(ip))
            throw new ArgumentException("Enter a target computer's IPv4 address on a directly attached LAN subnet.");
        string canonicalAddress = ip.ToString();
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password)) throw new ArgumentException("Enter an administrator username and password for the target.");
        using var resource = typeof(LanHostDeployment).Assembly.GetManifestResourceStream("BiRD.PushLanHost.ps1")!;
        using var reader = new StreamReader(resource);
        string script = await reader.ReadToEndAsync(ct);
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["PSModulePath"] = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "Modules");
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-OutputFormat", "Text", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Could not start Windows remote administration.");
        using var cancel = ct.Register(() => { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
        // Credentials cross only the private child-process input pipe.
        await process.StandardInput.WriteAsync(JsonSerializer.Serialize(new { address = canonicalAddress, username, password, package }, Wire.Json).AsMemory(), ct);
        process.StandardInput.Close();
        var errors = process.StandardError.ReadToEndAsync(ct);
        bool succeeded = false;
        while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
        {
            var update = JsonSerializer.Deserialize<LanDeploymentProgress>(line, Wire.Json) ?? throw new IOException("Invalid deployment progress.");
            progress.Report(update); succeeded |= update.Stage == "Succeeded";
        }
        await process.WaitForExitAsync(ct); await errors;
        if (process.ExitCode != 0 || !succeeded) throw new IOException("The deployment did not complete. See the status log for the failed stage.");
    }
}
