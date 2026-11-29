using System.Drawing.Imaging;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class ViewerMetadataSelfTest
{
    internal static void Run(string output)
    {
        int passed = 0;
        void Check(bool value, string name)
        { if (!value) throw new InvalidOperationException(name); passed++; Console.WriteLine("PASS " + name); }
        void Reject(Action action, string name)
        {
            try { action(); } catch (Exception ex) when (ex is ArgumentException or InvalidDataException) { Check(true, name); return; }
            throw new InvalidOperationException("Accepted invalid metadata: " + name);
        }
        var old = JsonSerializer.Deserialize<ConnectedViewer>("{\"id\":\"old\",\"name\":\"Older viewer\",\"verified\":false,\"controlling\":false}", Wire.Json)!;
        Check(old.Version is null && old.InteractionPlatform is null, "legacy viewer fields remain unknown");
        var oldRequest = JsonSerializer.Deserialize<Request>("{\"op\":\"viewer-register\",\"text\":\"Older viewer\"}", Wire.Json)!;
        Check(oldRequest.ClientVersion is null && oldRequest.InteractionPlatform is null, "legacy registration stays readable");
        string version = "1.0.25+" + new string('a', 40), thread = Guid.NewGuid().ToString();
        var session = new ControlLease.Session();
        ViewerRegistry.Identify(session, "Agent fixture", null, "codex", version, "android");
        var registry = new ViewerRegistry(); registry.Add(session, "synthetic-only"); registry.Attach(session.ViewerLink, "synthetic-only");
        var lease = new ControlLease(TimeProvider.System);
        Check(registry.Snapshot(lease.Owner) is { BadgeActor.Version: var actual, BadgeActor.InteractionPlatform: "android", BadgeActive: false, Controller: null } && actual == version && session.Agent is null,
            "display metadata alone cannot bind a chat, glow or acquire control");
        session.Agent = new(thread, "Fixture chat");
        Check(registry.Snapshot(lease.Owner) is { BadgeActive: true, Controller: null }, "bound observer glows without control");
        lease.Take(session);
        var presence = registry.Snapshot(lease.Owner);
        Check(presence is { Controller.Version: var controllerVersion, Controller.InteractionPlatform: "android", Activity.Actor.Version: var activityVersion } &&
            controllerVersion == version && activityVersion == version && presence.Viewers.Single().AgentThread == thread, "controller, activity and viewer retain their own metadata");
        var roundTrip = ViewerPresence.Read(JsonSerializer.SerializeToElement(new { presence }, Wire.Json))!;
        Check(roundTrip.Controller == presence.Controller && roundTrip.Activity == presence.Activity && roundTrip.Viewers.SequenceEqual(presence.Viewers), "presence wire round trip preserves versions and Android marker");
        Check(presence.BadgeDescription.EndsWith(" · Android link"), "Android agent has an explicit accessible description");
        foreach (string invalid in new[] { new string('v', 129), "v\nnext", "v\u202enext" })
        {
            Reject(() => ViewerRegistry.Identify(session, "Changed", null, "cli", invalid), "invalid version rejected before identity mutation");
            Check(session.DisplayName == "Agent fixture" && session.ClientKind == "codex" && session.ClientVersion == version && session.InteractionPlatform == "android" && lease.Owner == session,
                "rejected metadata leaves identity and lease unchanged");
            Reject(() => ViewerPresence.Read(JsonSerializer.SerializeToElement(new { presence = presence with { Viewers = [old with { Version = invalid }] } }, Wire.Json)), "invalid forwarded version rejected");
        }
        Reject(() => ViewerRegistry.Identify(session, "Changed", null, "codex", version, "windows"), "unknown interaction platform rejected");
        Check(ViewerClientMetadata.ValidVersion(new string('v', 128)), "128 character version is supported");
        foreach (string? kind in new string?[] { null, "cli" })
        {
            var human = new ControlLease.Session(); ViewerRegistry.Identify(human, "Phone viewer", null, kind, "0.1.5", "android");
            Check(human.InteractionPlatform is null && human.ClientVersion == "0.1.5", "non-agent Android metadata is normalized away without losing actual viewer version");
        }
        var registration = ViewerClientMetadata.ForRegistration(new(ViewerRegistry.Register));
        Check(registration.ViewerPlatform == "windows" &&
            ViewerClientMetadata.ForRegistration(new(ViewerRegistry.Register, ViewerPlatform: "android-tv")).ViewerPlatform == "android-tv" &&
            ViewerClientMetadata.ValidViewerPlatform("web") &&
            ViewerClientMetadata.ValidViewerPlatform(null) && !ViewerClientMetadata.ValidViewerPlatform("unknown"),
            "desktop registration identifies Windows and preserves an explicit supported viewer platform");
        Check(registration.ClientVersion == ViewerClientMetadata.CurrentVersion && !string.IsNullOrWhiteSpace(registration.ClientVersion) && registration.ClientVersion != "Unknown", "registration reports actual running build");
        Check(registration.ClientVersion == System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(System.Reflection.Assembly.GetEntryAssembly()!)?.InformationalVersion,
            "reported build belongs to the running executable rather than its referenced core");
        Check(ViewerClientMetadata.ForRegistration(new(ViewerRegistry.Register, ClientVersion: "0.1.5")).ClientVersion == "0.1.5", "explicit client build is retained");
        Check(ViewerClientMetadata.ForRegistration(new("status")).ClientVersion is null, "other operations carry no extra registration or metadata");
        var report = new NestHostReport("", "Fixture", "1", "1", [], [], presence.Controller, presence.Viewers, presence.Activity);
        Check(report.Valid() && JsonSerializer.Deserialize<NestHostReport>(JsonSerializer.Serialize(report, Wire.Json), Wire.Json)!.Controller == presence.Controller,
            "host report accepts and preserves metadata");
        Check(!(report with { Controller = presence.Controller! with { Version = new string('x', 129) } }).Valid(), "host report rejects oversized forwarded version");

        Directory.CreateDirectory(output);
        using var preview = new Bitmap(700, 200);
        using var canvas = Graphics.FromImage(preview); canvas.Clear(Color.FromArgb(36, 42, 49));
        using var font = new Font("Segoe UI", 11); using var white = new SolidBrush(Color.White);
        int column = 0;
        foreach (var (label, actor, active) in new[] {
            ("Ordinary Codex", presence.BadgeActor! with { InteractionPlatform = null }, false),
            ("Human phone", old with { InteractionPlatform = "android" }, false),
            ("Android agent", presence.BadgeActor!, false),
            ("Connected Android", presence.BadgeActor!, true) })
        {
            CodexBadge.Paint(canvas, Color.White, new(40 + column * 170, 30, 64, 64), active, actor);
            canvas.DrawString(label, font, white, 10 + column * 170, 120); column++;
        }
        preview.Save(Path.Combine(output, "android-agent-badges.png"), ImageFormat.Png);
        foreach (var color in new[] { Color.White, Color.Black })
        foreach (int size in new[] { 16, 24, 32, 64 })
        {
            using var normal = Render(size, color, null);
            using var human = Render(size, color, old with { InteractionPlatform = "android" });
            using var android = Render(size, color, presence.BadgeActor);
            bool sameHuman = true, sameTop = true, bottomDiffers = false;
            for (int y = 0; y < size; y++) for (int x = 0; x < size; x++)
            {
                sameHuman &= normal.GetPixel(x, y) == human.GetPixel(x, y);
                if (y < size / 2) sameTop &= normal.GetPixel(x, y) == android.GetPixel(x, y);
                else bottomDiffers |= normal.GetPixel(x, y) != android.GetPixel(x, y);
            }
            Check(sameHuman && sameTop && bottomDiffers, $"{size}px {(color == Color.White ? "dark" : "light")} badge: human unchanged, Android overlay confined to bottom half");
        }
        Console.WriteLine($"Viewer metadata checks passed: {passed}.");
    }

    private static Bitmap Render(int size, Color color, ConnectedViewer? actor)
    {
        var result = new Bitmap(size, size);
        using var graphics = Graphics.FromImage(result);
        CodexBadge.Paint(graphics, color, new(0, 0, size, size), actor: actor);
        return result;
    }
}
