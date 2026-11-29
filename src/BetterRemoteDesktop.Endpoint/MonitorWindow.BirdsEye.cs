using BetterRemoteDesktop;

namespace BetterRemoteDesktop.Endpoint;

internal sealed partial class MonitorWindow
{
    private NestViewerWindow? nestViewer;

    private void OpenBirdsEye(bool preview = false)
    {
        if (nestViewer is { IsDisposed: false }) { nestViewer.Show(); nestViewer.Activate(); return; }
        nestViewer = new NestViewerWindow(async _ =>
        {
            if (preview) return BirdInventory(machineInventory);
            var reply = await Post<NestEnrollmentCommand, NestEnrollmentReply>("/admin/enrollments", new("list", IncludeAssigned: true));
            return BirdInventory(reply.Machines);
        }, (command, _) => Post<NestCommand, NestReply>("/admin/seeds", command));
        nestViewer.Show(this);
    }

    private static NestAdminMachine[] BirdInventory(NestEnrollmentInfo[] inventory) => inventory.Select(m =>
        new NestAdminMachine(m.Id, m.Name, m.Allowed, m.Online, m.NotForCodex,
            MachineCard.Fresh(m) ? m.Report?.Controller : null, m.LastCheckIn, m.Report is not null,
            MachineCard.Fresh(m) ? m.Report?.Viewers : null, MachineCard.Fresh(m) ? m.Report?.Activity : null, m.ReviewRequired,
            m.LocalTarget, m.Report?.Version, m.Report?.Build, m.RecentActivityAt, m.RecentTriggers, m.RecentCodexTriggers,
            m.Report?.VideoCapacity, MachineCard.Fresh(m) ? m.Report?.VideoTiming : null)).ToArray();
}
