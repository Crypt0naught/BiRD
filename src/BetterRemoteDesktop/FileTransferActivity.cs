namespace BetterRemoteDesktop;

public sealed partial class Host
{
    private IDisposable TrackFileTransfer(ControlLease.Session session)
    {
        lock (inputGate) { session.FileTransferring = true; session.FileTransferExpires = null; viewerRegistry.RecordActivity(session); }
        return new FileActivity(this, session);
    }
    private sealed class FileActivity(Host host, ControlLease.Session session) : IDisposable
    {
        public void Dispose()
        { lock (host.inputGate) { session.FileTransferring = false; host.viewerRegistry.RecordActivity(session); } }
    }
}
