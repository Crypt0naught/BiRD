using BetterRemoteDesktop;

// No Windows APIs, host connection or user clipboard. The fake boundary counts
// captures separately from publishing, so cancellation during transfer is visible.
var a = new FakeViewer();
a.Complete(a.Action("desktop", false, true));
Check(a.Captures == 1 && a.Publishes == 1, "OFF to ON captures and publishes once");
a.Complete(a.Action("desktop", true, true));
Check(a.Captures == 1, "ON to ON state projection captures nothing");
a.Complete(a.Action("desktop", true, false));
Check(a.Captures == 1, "OFF captures nothing");
a.Complete(a.Action("desktop", false, true));
Check(a.Captures == 2 && a.Publishes == 2, "a second OFF to ON creates one new capture");
var b = new FakeViewer();
b.Complete(b.Action("window", false, true));
Check(b.Captures == 1 && a.Captures == 2, "independent tabs own independent intents");
// Video/window changes and reconnect projections call no explicit action hook.
for (int i = 0; i < 100; i++) b.Refresh();
Check(b.Captures == 1, "window/encoder refresh while FWZ is on does not capture");
var pending = a.Action("desktop", false, true);
a.Action("desktop", true, false);
a.Complete(pending);
Check(a.Captures == 2, "quick OFF cancels a queued activation before capture");
pending = a.Action("window", false, true);
a.Start(pending);
a.Epoch++;
a.Publish(pending);
Check(a.Captures == 3 && a.Publishes == 2, "reconnect/new desktop invalidates in-flight publication");
pending = a.Action("window", false, true);
a.Start(pending);
a.Intent.Cancel();
a.Publish(pending);
Check(a.Publishes == 2, "explicit cancellation discards captured bytes");
a.Enabled = false;
a.Complete(a.Action("desktop", false, true));
Check(a.Captures == 4 && a.Publishes == 2, "disabled sync never captures or publishes");
Console.WriteLine("PASS all fake-boundary mode capture checks; no host or user clipboard contacted.");

static void Check(bool value, string label) { if (!value) throw new Exception(label); Console.WriteLine("PASS " + label); }
sealed class FakeViewer
{
    internal readonly ModeCaptureIntent Intent = new();
    internal int Epoch, Captures, Publishes;
    internal bool Enabled = true;
    internal record Work(ModeCaptureIntent.Ticket Ticket, int Epoch);
    internal Work? Action(string operation, bool before, bool after) => Intent.Change(operation, before, after) is { } ticket ? new(ticket, Epoch) : null;
    internal bool Current(Work? work) => work is not null && Enabled && work.Epoch == Epoch && Intent.IsCurrent(work.Ticket);
    internal void Start(Work? work) { if (Current(work)) Captures++; }
    internal void Publish(Work? work) { if (Current(work)) Publishes++; }
    internal void Complete(Work? work) { Start(work); Publish(work); }
    internal void Refresh() { }
}
