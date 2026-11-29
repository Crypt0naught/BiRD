using System.Diagnostics;

namespace BetterRemoteDesktop.Client;

internal sealed partial class ConnectionPicker
{
    internal static void TestSingleConnection()
    {
        int checks = 0;
        void Check(bool value, string name)
        { if (!value) throw new InvalidOperationException(name); checks++; Console.WriteLine("PASS " + name); }
        const string relay = "wss://fixture.invalid/relay";
        var endpoint = new Connection("127.0.0.1", 1, new string('A', 64), "fixture-only")
            { Cloud = [new("Fixture", relay, "host-a", new string('k', 32))] };
        using var window = new ConnectionPicker(new ConnectionLibrary(Path.Combine(Path.GetTempPath(),
            "brd-single-tab-" + Guid.NewGuid().ToString("N"))), preview: true)
            { StartPosition = FormStartPosition.Manual, Location = new(-20000, -20000), ShowInTaskbar = false };
        window.Show(); Application.DoEvents();
        var original = new SavedConnection(Guid.NewGuid(), "First profile", endpoint);
        var viewer = new Viewer(endpoint, original.Name, tabbed: true) { TopLevel = false };
        var page = new TabPage(original.Name); page.Controls.Add(viewer);
        window.sessions.Add(original.Id, page); window.workspace.TabPages.Add(page);

        Check(viewer.ShowsMachine(endpoint with { Route = "cloud", Host = "192.0.2.10", Token = "another-fixture-token" }),
            "Route, address and access-token changes do not create another machine identity");
        Check(viewer.ShowsNestHost("wss://FIXTURE.invalid:443/relay", "host-a"),
            "Nest host identity normalizes the existing relay URI without probing");
        Check(!viewer.ShowsNestHost(relay, "host-b"), "A different Nest host remains a different tab");
        Check(!viewer.ShowsMachine(endpoint with { Cloud = [new("Fixture", relay, "host-b", new string('k', 32))] }),
            "Explicitly different machines in the same Nest are not merged even with a copied certificate");
        Check(viewer.ShowsMachine(endpoint with { Cloud = [], Fingerprint = new string('a', 64), Route = "direct" }),
            "A direct saved alias matches the same pinned host certificate");
        Check(!viewer.ShowsMachine(endpoint with { Cloud = [], Fingerprint = new string('B', 64) }),
            "Matching address alone cannot merge different pinned machines");
        Check(viewer.ShowsMachine(endpoint with { Cloud = null! }),
            "Legacy direct metadata without a cloud list still matches its pinned certificate");
        Check(viewer.ShowsMachine(endpoint with { Cloud = [null!] }),
            "Malformed optional cloud entries do not break a valid direct identity comparison");
        using (var unknown = new Viewer(new("127.0.0.1", 1, "", "fixture-only"), "Unknown", tabbed: true))
            Check(!unknown.ShowsMachine(new("127.0.0.1", 1, "", "fixture-only")),
                "Missing identities cannot make unrelated profiles share a tab");

        var alias = original with { Id = Guid.NewGuid(), Name = "Another profile", Endpoint = endpoint with { Route = "cloud" } };
        window.OpenSession(alias);
        Check(window.sessions.Count == 1 && window.workspace.SelectedTab == page && window.ActiveViewer == viewer,
            "Opening another profile for the same machine selects the original viewer instance");
        window.workspace.SelectedTab = window.connections;
        window.OpenSession(original);
        Check(window.sessions.Count == 1 && window.workspace.SelectedTab == page,
            "Repeated opening of the same saved connection focuses its existing tab");
        var host = new NestAdminMachine("host-a", "Fixture host", true, true, false, null, null, false);
        int requests = 0;
        Task<NestReply> Unexpected(NestCommand _, CancellationToken __)
        { requests++; throw new InvalidOperationException("An open host must not request another profile."); }
        Pump(window.OpenAdminDesktop(host, Unexpected, relay));
        Check(requests == 0 && window.sessions.Count == 1 && window.workspace.SelectedTab == page,
            "Bird's Eye activates an open machine before making any connection request");

        // A saved-profile open can finish while the admin connection request is pending.
        window.sessions.Remove(original.Id); window.workspace.TabPages.Remove(page);
        var pending = new TaskCompletionSource<NestReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<NestReply> Delayed(NestCommand _, CancellationToken __) { requests++; return pending.Task; }
        var first = window.OpenAdminDesktop(host, Delayed, relay);
        var duplicate = window.OpenAdminDesktop(host, Delayed, relay);
        Check(requests == 1 && duplicate.IsCompleted && !first.IsCompleted,
            "Repeated attempts while a machine is opening share one pending request");
        window.sessions.Add(original.Id, page); window.workspace.TabPages.Add(page);
        pending.SetResult(new(Profiles: [new(Guid.NewGuid(), "Returned profile", endpoint, Version: 1)]));
        Pump(first);
        Check(window.sessions.Count == 1 && window.workspace.SelectedTab == page && window.ActiveViewer == viewer,
            "A late connection result reuses a tab opened through another entry point");
        Check(window.openingAdminHosts.Count == 0, "Completed opens release their pending marker");

        window.sessions.Remove(original.Id); window.workspace.TabPages.Remove(page);
        var stale = new TaskCompletionSource<NestReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleOpen = window.OpenAdminDesktop(host, (_, _) => stale.Task, relay);
        window.sessions.Add(original.Id, page); window.workspace.TabPages.Add(page);
        window.OpenSession(original); // A later, already-open tab selection wins.
        var selected = window.desktopRequest;
        stale.SetResult(new(Profiles: [new(Guid.NewGuid(), "Late profile", endpoint, Version: 1)]));
        Pump(staleOpen);
        Check(window.desktopRequest == selected && window.workspace.SelectedTab == page && window.sessions.Count == 1,
            "An earlier pending connection cannot replace a later explicit tab selection");

        window.sessions.Remove(original.Id); window.workspace.TabPages.Remove(page);
        Task<NestReply> Failed(NestCommand _, CancellationToken __) => Task.FromException<NestReply>(new IOException("Fixture failure"));
        bool failed = false; try { Pump(window.OpenAdminDesktop(host, Failed, relay)); } catch (IOException) { failed = true; }
        Check(failed && window.openingAdminHosts.Count == 0 && window.sessions.Count == 0,
            "A failed open releases its marker without retaining a phantom tab");
        window.sessions.Add(original.Id, page);
        window.workspace.TabPages.Add(page);
        _ = viewer.Handle;
        var pendingSession = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        typeof(Viewer).GetField("session", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(viewer, pendingSession.Task);
        viewer.FormClosed += (_, _) => window.sessions.Remove(original.Id);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.FormClosed += (_, _) => exited.TrySetResult();
        window.exitViewer();
        Check(window.closing && !exited.Task.IsCompleted, "the explicit update exit waits for an active desktop session");
        pendingSession.SetResult();
        Pump(exited.Task);
        Check(window.sessions.Count == 0 && viewer.IsDisposed,
            "the viewer exits after the active desktop session drains instead of leaving the updater waiting");
        Console.WriteLine($"Single-connection tests passed: {checks}. Offscreen UI and fake requests only; no host connection or input.");

        static void Pump(Task task)
        {
            var watch = Stopwatch.StartNew();
            while (!task.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(5))
            { Application.DoEvents(); Thread.Sleep(1); }
            if (!task.IsCompleted) throw new TimeoutException("Fixture continuation did not finish.");
            task.GetAwaiter().GetResult();
        }
    }
}
