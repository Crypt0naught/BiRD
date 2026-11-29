namespace BetterRemoteDesktop.Client;

internal sealed partial class ConnectionPicker
{
    internal static async Task TestAdminRouting()
    {
        var settings = new NestRoutingSettings("unassigned", "Unassigned machine", "192.0.2.10", 47990, "cloud", 7);
        int reads = 0, writes = 0; NestCommand? saved = null;
        Task<NestReply> Request(NestCommand command, CancellationToken ct)
        {
            if (command.HostId != settings.HostId) throw new InvalidOperationException("Wrong fixture machine.");
            if (command.Op == "admin-routing-read") { reads++; return Task.FromResult(new NestReply(Routing: settings)); }
            if (command.Op != "admin-routing-save") throw new InvalidOperationException("Routing used a grant or connection operation.");
            writes++; saved = command; return Task.FromResult(new NestReply(Routing: settings with { Route = command.Route! }));
        }
        Check(!await UpdateAdminRouting(settings.HostId, Request, _ => null, default) && reads == 1 && writes == 0,
            "admin routing reads non-assigned machine metadata only and Cancel creates no grant or update");
        Check(!await UpdateAdminRouting(settings.HostId, Request, p => p.Route, default) && writes == 0,
            "unchanged route sends no update");
        bool changed = await UpdateAdminRouting(settings.HostId, Request, _ => "local-first", default);
        Check(changed && writes == 1 && saved == new NestCommand("admin-routing-save", HostId: settings.HostId, Route: "local-first", RouteVersion: 7),
            "Viewer saves only machine ID, chosen route and current version without sending authority or target fields");
        bool refused = false;
        try { await UpdateAdminRouting(settings.HostId, (_, _) => Task.FromException<NestReply>(new InvalidOperationException("Admin required")), _ => throw new Exception("Dialog must not open"), default); }
        catch (InvalidOperationException) { refused = true; }
        Check(refused && writes == 1, "admin refusal propagates without opening a dialog or writing a profile");
        refused = false;
        try { await UpdateAdminRouting(settings.HostId, (_, _) => Task.FromResult(new NestReply()), _ => throw new Exception("Dialog must not open"), default); }
        catch (IOException) { refused = true; }
        Check(refused && writes == 1, "missing routing metadata is rejected before editing or saving");
        refused = false;
        try { await UpdateAdminRouting(settings.HostId, (_, _) => Task.FromResult(new NestReply(Routing: settings with { HostId = "different" })), _ => throw new Exception("Wrong target reached dialog"), default); }
        catch (IOException) { refused = true; }
        Check(refused && writes == 1, "routing metadata for another machine cannot be edited");
        Console.WriteLine("Viewer admin routing checks passed.");
        static void Check(bool pass, string message) { if (!pass) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
    }
}
