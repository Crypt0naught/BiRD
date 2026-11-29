using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class NestAccounts
{
    private bool FreshReport(DateTimeOffset seen, bool connected)
    {
        var age = SessionNow - seen;
        return connected && age >= TimeSpan.Zero && age < TimeSpan.FromSeconds(20);
    }

    // Reply-only facts come from this Nest's enrolled Host report. Never trust
    // metadata submitted with an imported/updated profile or infer from HostId.
    private static NestProfile ClearProfileInventory(NestProfile profile) => profile with
    {
        Online = null, HostVersion = null, HostBuild = null, LastCheckIn = null,
        Controller = null, Viewers = null, Activity = null, RecentActivityAt = null, RecentTriggers = null, RecentCodexTriggers = null
    };

    private NestProfile WithProfileInventory(Account account, NestProfile profile, ActivitySessionLookup? names = null)
    {
        var clean = ClearProfileInventory(profile);
        var authorized = profile.Endpoint.Cloud.Select(cloud =>
        {
            var host = findHost?.Invoke(cloud.HostId);
            if (host is null || host.PreviewUntil is not null) return null;
            bool assigned = Wire.SecretEquals(cloud.Key, host.ViewerKey) ||
                grants.Any(grant => grant.Id == profile.Id && grant.HostId == host.Id &&
                    SameName(grant.Owner, account.Username) && (!grant.AdminOnly || account.Role == "Admin") &&
                    Wire.SecretEquals(TokenKey(cloud.Key), grant.KeyHash)) ||
                guestSeeds.Any(seed => seed.Id == profile.Id && seed.HostId == host.Id &&
                    (seed.Expires is null || seed.Expires > SessionNow) && Wire.SecretEquals(cloud.Key, seed.Access));
            return assigned ? host : null;
        }).OfType<Enrollment>().DistinctBy(host => host.Id).ToArray();
        if (authorized is not [var selected]) return clean;
        names ??= ActivitySessionNames(account);
        var report = hostReports.GetValueOrDefault(selected.Id);
        bool connected = online?.Invoke(selected.Id) == true, fresh = FreshReport(report.Seen, connected);
        return clean with
        {
            Online = connected, HostVersion = report.Report?.Version, HostBuild = report.Report?.Build,
            LastCheckIn = report.Report is null ? null : report.Seen,
            Controller = fresh ? report.Report?.Controller : null,
            Viewers = fresh ? report.Report?.Viewers : null, Activity = fresh ? report.Report?.Activity : null,
            RecentActivityAt = RecentActivity(selected.Id)?.At,
            RecentTriggers = WithActivitySessionNames(RecentActivity(selected.Id)?.Triggers, names),
            RecentCodexTriggers = WithActivitySessionNames(RecentActivity(selected.Id)?.CodexTriggers, names)
        };
    }
}
