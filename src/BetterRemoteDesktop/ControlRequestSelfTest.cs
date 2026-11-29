namespace BetterRemoteDesktop;

internal static class ControlRequestSelfTest
{
    internal static void Run(string output, bool native)
    {
        Directory.CreateDirectory(output);
        Viewer.TestRequestAttention();
        var account = new ControlAccount(new Uri("https://fixture.invalid"), "codex");
        var lease = new ControlLease(TimeProvider.System);
        var human = new ControlLease.Session();
        var cli = new ControlLease.Session { ClientKind = "cli", Identity = account };
        lease.Take(human, account);
        lease.Ask(cli, account, _ => throw new InvalidOperationException("Must not transfer without approval."));
        var pending = lease.State(human);
        Check(lease.Owner == human && lease.State(cli).Waiting && pending.Requester is { Name: "codex", Verified: true },
            "same-account CLI waits and identifies its verified requesting account");
        string id = pending.Incoming!;
        lease.Decide(human, id, false, () => throw new InvalidOperationException("Deny must retain control."));
        Check(lease.Owner == human && !lease.State(cli).Waiting && lease.State(cli).Notice!.Contains("declined"),
            "deny retains the human lease and reports the declined request");
        lease.Ask(cli, account, _ => { });
        var next = lease.State(human);
        AgentSelfTest.Reject(() => lease.Decide(human, id, true, () => { }), "a stale dialog cannot approve the replacement request");
        bool released = false;
        lease.Decide(human, next.Incoming!, true, () => released = true);
        Check(released && lease.Owner == cli && lease.State(cli).Granted, "transfer releases prior input before granting CLI control");

        var gate = new AgentSessionCli.InputGate();
        long before = gate.Epoch;
        gate.Request();
        gate.Observe(false, waiting: true);
        Check(!gate.Granted && gate.Paused, "a pending request cannot send input");
        gate.Observe(true);
        Check(gate.Granted && !gate.Paused && gate.Epoch > before, "approval activates a fresh input epoch");
        AgentSelfTest.Reject(() => gate.Require(new(Guid.NewGuid().ToString(), "click", before),
            System.Diagnostics.Stopwatch.GetTimestamp()), "input queued before approval stays invalid");
        gate.Pause(); gate.Request(); gate.Observe(false);
        Check(!gate.Requested && !gate.Granted, "denial clears request intent without acquiring control");

        using var button = new ControlRequestButton();
        using var plus = new Bitmap(button.Image!);
        button.SetPending(true, "codex");
        using var minus = new Bitmap(button.Image!);
        Check(button.Pending && button.Blinking && button.Enabled && button.AccessibleName?.Contains("Respond") == true,
            "pending control changes the usual icon into a blinking response button");
        Check(plus.GetPixel(69, 43).A > 0 && minus.GetPixel(69, 43).A == 0,
            "the pending icon removes the vertical plus stroke to display minus");
        using (var normalSquare = new Bitmap(96, 96))
        using (var invertedSquare = new Bitmap(96, 96))
        {
            using (var graphics = Graphics.FromImage(normalSquare))
                button.PaintPending(graphics, new Rectangle(0, 0, 96, 96), new Rectangle(6, 6, 84, 84), false);
            using (var graphics = Graphics.FromImage(invertedSquare))
                button.PaintPending(graphics, new Rectangle(0, 0, 96, 96), new Rectangle(6, 6, 84, 84), true);
            var normalCorner = normalSquare.GetPixel(0, 0);
            var inverseCorner = invertedSquare.GetPixel(0, 0);
            Check(normalCorner.A == 255 && inverseCorner.A == 255 && normalCorner.R + inverseCorner.R == 255 &&
                normalCorner.G + inverseCorner.G == 255 && normalCorner.B + inverseCorner.B == 255,
                "blink inverts the complete opaque square including its corners");
            normalSquare.Save(Path.Combine(output, "request-normal-square.png"));
            invertedSquare.Save(Path.Combine(output, "request-inverted-square.png"));
        }
        var flashes = new List<(nint Window, bool Active)>();
        var attention = new TaskbarRequestAttention((window, active) => flashes.Add((window, active)));
        object first = new(), second = new();
        attention.Set(first, 1); attention.Set(second, 1); attention.Set(first, 0);
        Check(flashes.SequenceEqual(new[] { ((nint)1, true) }), "multiple pending tabs keep one taskbar alert until all requests finish");
        attention.Set(second, 0);
        Check(flashes.Last() == ((nint)1, false), "final response clears the taskbar alert");
        using (var strip = new ControlRequestToolStrip { AutoSize = false, Size = new Size(480, 58), ImageScalingSize = new Size(38, 38), GripStyle = ToolStripGripStyle.Hidden })
        {
            AppAppearance.StyleStrip(strip);
            var last = new ToolStripButton { Image = plus, DisplayStyle = ToolStripItemDisplayStyle.Image };
            var tab = new ToolStripButton("Machine tab");
            button.AlertEnd = last;
            strip.Items.AddRange([button, last, tab]);
            try
            {
                strip.CreateControl(); strip.PerformLayout();
                using var on = new Bitmap(strip.Width, strip.Height);
                strip.DrawToBitmap(on, new Rectangle(Point.Empty, strip.Size));
                on.Save(Path.Combine(output, "request-toolbar-on.png"));
                Check(on.GetPixel(1, 1).ToArgb() == Color.LimeGreen.ToArgb(), "pending request outlines the whole control region in green");
                Check(on.GetPixel(strip.Width - 2, 1).ToArgb() != Color.LimeGreen.ToArgb(), "one border ends at the controls rather than surrounding machine tabs");
                button.AdvanceBlink();
                using var off = new Bitmap(strip.Width, strip.Height);
                strip.DrawToBitmap(off, new Rectangle(Point.Empty, strip.Size));
                Check(off.GetPixel(1, 1).ToArgb() != Color.LimeGreen.ToArgb(), "toolbar border blinks with the inverted request square");
                on.Save(Path.Combine(output, "request-toolbar-on.png"));
                off.Save(Path.Combine(output, "request-toolbar-off.png"));
            }
            finally { strip.Items.Remove(button); button.AlertEnd = null; }
        }
        button.SetPending(false);
        Check(!button.Pending && !button.Blinking, "approval, denial or expiry stops blinking");

        var dialogState = new ControlState(true, false, id, null, Requester: pending.Requester);
        using var dialog = new ControlRequestDialog(id, dialogState, () => dialogState);
        var buttons = Descendants(dialog).OfType<Button>().ToArray();
        Check(buttons.Any(b => b.Text == "Transfer control" && b.DialogResult == DialogResult.Yes) &&
            buttons.Any(b => b.Text == "Deny" && b.DialogResult == DialogResult.No),
            "the dialog offers explicit transfer and deny actions");
        if (native)
        {
            dialog.Show();
            Application.DoEvents();
            using var image = new Bitmap(dialog.Width, dialog.Height);
            dialog.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
            image.Save(Path.Combine(output, "control-request-dialog.png"));
            dialog.Close();
        }
        plus.Save(Path.Combine(output, "request-plus.png"));
        minus.Save(Path.Combine(output, "request-minus.png"));
        Console.WriteLine("Control request checks passed.");

        static IEnumerable<Control> Descendants(Control control) => control.Controls.Cast<Control>()
            .SelectMany(child => new[] { child }.Concat(Descendants(child)));
        static void Check(bool value, string name) => AgentSelfTest.Check(value, name);
    }
}

public sealed partial class Viewer
{
    internal static void TestRequestAttention()
    {
        using var viewer = new Viewer(new Connection("127.0.0.1", 1, "", ""), "Offline request fixture");
        viewer.inputs = System.Threading.Channels.Channel.CreateUnbounded<InputWork>();
        int requests = 0;
        viewer.ControlRequestReceived += (_, _) => requests++;
        var first = new ControlState(true, false, "first", null);
        viewer.ShowControl(first);
        viewer.ShowControl(first);
        AgentSelfTest.Check(requests == 1, "incoming request activates its Viewer tab once rather than on every poll");
        viewer.ShowControl(new(true, false, null, null));
        viewer.ShowControl(new(true, false, "second", null));
        AgentSelfTest.Check(requests == 2, "a later incoming request activates its tab again");
        viewer.ShowControl(new(false, true, null, null));
        AgentSelfTest.Check(requests == 2, "outgoing requests do not activate a different connection tab");
        viewer.inputs = null;
    }
}
