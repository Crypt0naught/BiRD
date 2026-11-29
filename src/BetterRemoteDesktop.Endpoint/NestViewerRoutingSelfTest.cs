using System.Reflection;
using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestViewerWindow
{
    private static void TestRouting()
    {
        var host = new NestAdminMachine("fixture", "Unassigned offline machine", true, false, false, null, null, false);
        var grants = new HashSet<Guid>(); int issued = 0, revoked = 0; bool invalid = false;
        Task<NestReply> Send(NestCommand command, CancellationToken ct)
        {
            if (command.Op == "admin-view-open")
            {
                if (command.HostId != host.Id) throw new IOException("Wrong fixture target.");
                var id = Guid.NewGuid(); grants.Add(id); issued++;
                var endpoint = new Connection("127.0.0.1", 1, new string('A', 64), NestProtocol.BirdSeedKeyPrefix + new string('F', 64))
                { Route = invalid ? "invalid" : "cloud", Cloud = [new("Fixture", "ws://127.0.0.1:1/relay", host.Id, NestProtocol.BirdSeedKeyPrefix + new string('F', 64))] };
                return Task.FromResult(new NestReply(Profiles: [new(id, host.Name, endpoint)]));
            }
            if (command.Op == "admin-view-close") { if (grants.Remove(command.Id)) revoked++; return Task.FromResult(new NestReply()); }
            throw new IOException("Fixture does not authorize input or any other operation.");
        }
        using var window = new NestViewerWindow(_ => Task.FromResult(new[] { host }), Send)
        { StartPosition = FormStartPosition.Manual, Location = new(-20000, -20000), ShowInTaskbar = false };
        window.Show(); Application.DoEvents();
        Pump(window.ConfigureRouting(host, _ => null));
        Check(issued == revoked && grants.Count == 0 && window.routeOverrides.Count == 0 && window.sessions.Count == 0,
            "local Nest can inspect an offline non-assigned machine and revokes the temporary grant on Cancel without opening a Viewer");
        bool refused = false;
        try { Pump(window.ConfigureRouting(host, _ => throw new IOException("Fixture edit failed"))); }
        catch (IOException) { refused = true; }
        Check(refused && issued == revoked && grants.Count == 0, "dialog failure always revokes its temporary local grant");
        invalid = true; refused = false;
        try { Pump(window.ConfigureRouting(host, _ => throw new Exception("Invalid profile reached dialog"))); }
        catch (IOException) { refused = true; }
        Check(refused && issued == revoked && grants.Count == 0, "invalid returned profile is rejected and its issued grant is revoked");
        invalid = false;
        Pump(window.ConfigureRouting(host, _ => "local-first"));
        Check(issued == revoked && grants.Count == 0 && window.routeOverrides[host.Id] == "local-first" && window.sessions.Count == 0,
            "local routing stores only a per-window route override and retains no edit grant");
        Pump(window.OpenDesktop(host)); var original = window.ActiveViewer!;
        Check(Route(original) == "local-first" && grants.Count == 1, "next desktop open applies the route override to fresh temporary authority");
        Pump(window.ConfigureRouting(host, _ => "cloud"));
        int before = issued; Pump(window.OpenDesktop(host));
        Check(window.ActiveViewer == original && Route(original) == "local-first" && issued == before && grants.Count == 1,
            "editing routing preserves the current Viewer and reselecting it does not reconnect");
        Pump(CloseViewer(original)); Pump(window.OpenDesktop(host));
        Check(window.ActiveViewer != original && Route(window.ActiveViewer!) == "cloud" && grants.Count == 1,
            "closing and reopening the desktop applies the changed route");
        Pump(window.CloseWorkspace()); window.Close(); Application.DoEvents();
        Check(grants.Count == 0 && issued == revoked, "closing the window revokes every routing and desktop grant");

        static string Route(Viewer viewer) => ((Connection)typeof(Viewer).GetField("connection", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewer)!).Route;
        static void Pump(Task task)
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!task.IsCompleted && DateTime.UtcNow < deadline) { Application.DoEvents(); Thread.Sleep(10); }
            if (!task.IsCompleted) throw new TimeoutException("Routing fixture timed out.");
            task.GetAwaiter().GetResult(); Application.DoEvents();
        }
        static void Check(bool pass, string message) { if (!pass) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
    }
}
