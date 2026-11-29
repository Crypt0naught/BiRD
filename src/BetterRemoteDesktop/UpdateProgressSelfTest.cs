using System.Net;

namespace BetterRemoteDesktop;

internal static class UpdateProgressSelfTest
{
    internal static async Task Run()
    {
        byte[] payload = Enumerable.Range(0, 180000).Select(i => (byte)i).ToArray();
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        using var output = new MemoryStream();
        var reports = new List<long>();
        await BrdUpdate.CopyBounded(response, output, payload.Length, CancellationToken.None, reports.Add);
        Check(output.ToArray().SequenceEqual(payload) && reports.First() == 0 && reports.Last() == payload.Length &&
            reports.SequenceEqual(reports.Order()) && reports.All(value => value <= payload.Length),
            "download progress is monotonic and reaches the actual verified package length");
        Check(new BrdUpdateProgress("Downloading", 75, 150).Percent == 50 &&
            new BrdUpdateProgress("Downloading", 75).Percent is null,
            "known download lengths report percentages and unknown lengths remain indeterminate");
        bool rejected = false;
        using var tooLarge = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        try { await BrdUpdate.CopyBounded(tooLarge, Stream.Null, payload.Length - 1, CancellationToken.None); }
        catch (InvalidDataException) { rejected = true; }
        Check(rejected, "progress reporting preserves the signed package size limit");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        rejected = false;
        using var cancelResponse = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        try { await BrdUpdate.CopyBounded(cancelResponse, Stream.Null, payload.Length, cancelled.Token); }
        catch (OperationCanceledException) { rejected = true; }
        Check(rejected, "cancelled downloads stop before installation");
    }

    internal static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        Console.WriteLine("PASS " + description);
    }
}

public sealed partial class Host
{
    internal static void TestManualUpdateControl()
    {
        bool signaled = false;
        var host = new Host("", IPAddress.Loopback, false, false, false, false, null, requestUpdate: () => signaled = true);
        var controller = new ControlLease.Session();
        var observer = new ControlLease.Session();
        host.control.Take(controller);
        bool rejected = false;
        try { host.Handle(new Request(BrdHostAbout.UpdateOperation), observer, null); }
        catch (InvalidOperationException) { rejected = true; }
        UpdateProgressSelfTest.Check(rejected && !signaled, "an observer cannot request a host service update");
        rejected = false;
        try { host.Handle(new Request(BrdHostAbout.UpdateOperation), controller, null); }
        catch (InvalidOperationException) { rejected = true; }
        UpdateProgressSelfTest.Check(BrdUpdate.Enabled ? signaled && !rejected : !signaled && rejected,
            "manual host updates require the controlling session and configured signed updates");

        int restarts = 0;
        var restartHost = new Host("", IPAddress.Loopback, false, false, false, false, null, requestRestart: () => restarts++);
        var otherAccount = new ControlAccount(new Uri("https://nest.example/relay"), "other-user");
        var adminAccount = new ControlAccount(new Uri("https://nest.example/relay"), "admin-user");
        var restartController = new ControlLease.Session();
        var restartObserver = new ControlLease.Session();
        restartHost.control.Take(restartController, otherAccount);
        rejected = false;
        try { restartHost.Handle(new Request(BrdHostAbout.RestartOperation), restartObserver, null); }
        catch (InvalidOperationException) { rejected = true; }
        UpdateProgressSelfTest.Check(rejected && restarts == 0, "an unverified observer cannot restart the host");
        rejected = false;
        try { restartHost.Handle(new Request(BrdHostAbout.RestartOperation), restartObserver, adminAccount); }
        catch (InvalidOperationException) { rejected = true; }
        UpdateProgressSelfTest.Check(rejected && restarts == 0, "remote restart does not interrupt a different controlling user");
        restartHost.Handle(new Request(BrdHostAbout.RestartOperation), restartController, null);
        UpdateProgressSelfTest.Check(restarts == 1, "the controlling session can request a host service restart");
        restartHost.Handle(new Request(BrdHostAbout.RestartOperation), restartObserver, otherAccount);
        UpdateProgressSelfTest.Check(restarts == 2, "a verified session for the same controlling account can restart its host");
        restartHost.control.Drop(restartController);
        restartHost.Handle(new Request(BrdHostAbout.RestartOperation), restartObserver, adminAccount);
        UpdateProgressSelfTest.Check(restarts == 3, "a verified admin session can restart an idle host without taking desktop control");
        var nonServiceHost = new Host("", IPAddress.Loopback, false, false, false, false, null);
        var nonServiceController = new ControlLease.Session();
        nonServiceHost.control.Take(nonServiceController);
        rejected = false;
        try { nonServiceHost.Handle(new Request(BrdHostAbout.RestartOperation), nonServiceController, null); }
        catch (InvalidOperationException) { rejected = true; }
        UpdateProgressSelfTest.Check(rejected, "non-service hosts reject remote restart cleanly");
    }
}
