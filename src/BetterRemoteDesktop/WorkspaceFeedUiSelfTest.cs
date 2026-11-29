namespace BetterRemoteDesktop;

internal static class WorkspaceFeedUiSelfTest
{
    internal static void Run(string output)
    {
        Application.EnableVisualStyles(); Directory.CreateDirectory(output);
        var now = DateTimeOffset.Now;
        var actor = new ConnectedViewer("fixture", "alice", true, false, "codex", Guid.NewGuid().ToString());
        var activity = Enumerable.Range(0, 70).Select(i => new NestRecentTrigger("codex-tool", now.AddSeconds(-i), actor,
            i % 2 == 0 ? "mcp" : "cli", i % 2 == 0 ? "bird_live_view" : "status", Guid.NewGuid().ToString(), "Workstation", "Build validation")).ToArray();
        var deduped = WorkspaceFeedPanel.LatestActivity(activity.Concat(activity.Select(e => e with { MachineName = null }))
            .Append(new("codex-tool", now, Source: "mcp", Tool: "bad", Id: "invalid")));
        Check(deduped.Length == 50 && deduped.Select(e => e.Id).Distinct().Count() == 50 && deduped.All(e => e.MachineName == "Workstation"), "activity combines duplicates, retains machine and bounds latest 50");
        var message = new NestAgentMessage(Guid.NewGuid(), Guid.NewGuid(), "alice", Guid.NewGuid(),
            "Please validate the workspace feed and report the result.", "queued", "", now, now);
        NestMessageFeedEntry[] messages = [new(message, "Build validation", "Release reviewer", null)];
        using var window = new Form { ClientSize = new(1350, 750), StartPosition = FormStartPosition.Manual,
            Location = new(-20000, -20000), ShowInTaskbar = false, Text = "BiRD workspace feed fixture" };
        using var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add("Workstation");
        int sends = 0, lookups = 0; Guid? requestId = null; Guid expectedOriginal = default, expectedRecipient = default;
        using var feeds = new WorkspaceFeedTabs(tabs, _ => Task.FromResult(messages), _ => Task.FromResult(activity),
            (original, recipient, id, text, ct) => { sends++; requestId = id;
                Check(original == expectedOriginal && recipient == expectedRecipient, "reply preserves the exact original message and participant recipient");
                if (text == "Known rejection fixture") throw new NestHumanReplyRejectedException("No access to this job.");
                throw new IOException("Fixture uncertain send"); },
            (id, ct) => { lookups++; return Task.FromResult(new NestMessageReceipt(id, "queued")); }, () => "operator");
        using var workspace = new BirdsEyeWorkspace(tabs, _ => Task.FromResult<NestAdminMachine[]>([]),
            _ => Task.CompletedTask, (_, _) => throw new NotSupportedException());
        workspace.Machines.BirdBoxRequested += (_, _) => feeds.Open(WorkspaceFeedTabs.BirdBox);
        workspace.Machines.CodexActivityRequested += (_, _) => feeds.Open(WorkspaceFeedTabs.CodexActivity);
        window.Controls.Add(workspace); window.Show(); Application.DoEvents();
        var buttons = Descendants(workspace.Machines).OfType<Button>().ToArray();
        Check(buttons.Any(b => b.AccessibleName == "BirdBox") && buttons.Any(b => b.AccessibleName == WorkspaceFeedTabs.CodexActivity), "sidebar exposes two named feed icons");
        Check(!Descendants(workspace.Machines).Any(c => c.AccessibleName == "Codex activity" || c is SplitContainer), "sidebar contains no global activity display or divider");
        buttons.Single(b => b.AccessibleName == "BirdBox").PerformClick(); Application.DoEvents();
        var page = tabs.SelectedTab!; var panel = (WorkspaceFeedPanel)page.Controls[0]; Pump(panel.RefreshFeed());
        Check(page.Text == "BirdBox" && feeds.Pages.Length == 1, "BirdBox icon opens a regular workspace tab");
        buttons.Single(b => b.AccessibleName == WorkspaceFeedTabs.CodexActivity).PerformClick(); Application.DoEvents();
        Check(tabs.SelectedTab!.Text == WorkspaceFeedTabs.CodexActivity && feeds.Pages.Length == 2, "activity icon opens a switchable workspace tab");
        feeds.Open("BirdBox"); Check(tabs.SelectedTab == page && tabs.TabCount == 3, "repeated open focuses the existing tab");
        Check(!Descendants(panel).OfType<DataGridView>().Any(), "BirdBox renders conversations instead of a spreadsheet");
        Check(Descendants(panel).OfType<RichTextBox>().Single().Text == message.Text &&
            Descendants(panel).OfType<RichTextBox>().Single().ReadOnly, "conversation shows the actual selectable message text");
        Check(Receipt().Text.Contains("No read receipt"), "queued state has honest receipt wording");
        messages = [new(message with { State = "accepted", Updated = now.AddSeconds(5) }, "Build validation", "Release reviewer", Guid.NewGuid())];
        var until = DateTime.UtcNow.AddSeconds(2.4); while (DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(10); }
        Check(Receipt().Text.Contains("Acknowledged · accepted"), "live polling refreshes state without a new message");
        messages = [new(message with { Id = Guid.NewGuid(), Text = "A new message arrived", Created = now.AddMinutes(1) }, "Release reviewer", "Build validation", null), .. messages];
        Pump(panel.RefreshFeed());
        var feedConversation = Descendants(panel).OfType<BirdBoxConversation>().Single();
        Check(Descendants(panel).OfType<RichTextBox>().Count() == 2 && Equals(feedConversation.Controls[0].Tag, messages[0].Message.Id),
            "new messages appear at the top of the open feed");
        var composer = Descendants(panel).OfType<BirdBoxReplyComposer>().Single();
        Check(Descendants(panel).OfType<LinkLabel>().Count(l => l.Text == "Reply") == 2, "each message has a Reply link");
        Save("workspace-birdbox.png");
        expectedOriginal = messages[0].Message.Id; expectedRecipient = messages[0].Message.Sender;
        composer.ReplyTo(messages[0]);
        Check(Descendants(composer).OfType<Label>().Any(l => l.Text.Contains("Sending as operator (human)")), "reply composer identifies the signed-in human");
        Descendants(composer).OfType<TextBox>().Single().Text = "This is an authorized operator reply.";
        Descendants(composer).OfType<Button>().Single(b => b.AccessibleName == "Send BirdBox reply").PerformClick();
        Application.DoEvents();
        Check(sends == 1 && requestId is not null && !Descendants(composer).OfType<TextBox>().Single().Enabled,
            "uncertain send retains its UUID and freezes the draft without automatic resend");
        Save("workspace-birdbox-reply.png");
        Descendants(composer).OfType<Button>().Single(b => b.Text == "Check receipt").PerformClick(); Application.DoEvents();
        Check(lookups == 1 && sends == 1 && !composer.Visible, "receipt lookup resolves the existing send without resending");
        composer.ReplyTo(messages[0]); Descendants(composer).OfType<TextBox>().Single().Text = "Known rejection fixture";
        Descendants(composer).OfType<Button>().Single(b => b.AccessibleName == "Send BirdBox reply").PerformClick(); Application.DoEvents();
        Check(sends == 2 && Descendants(composer).OfType<TextBox>().Single().Enabled &&
            Descendants(composer).OfType<Label>().Any(l => l.Text.StartsWith("Reply was not sent:")),
            "known rejection keeps the draft editable and does not claim uncertain delivery");
        Descendants(composer).OfType<Button>().Single(b => b.Text == "Cancel").PerformClick();
        var ownHuman = messages[0] with { SenderName = "Human · operator", Message = messages[0].Message with { SenderKind = "human", SenderOwner = "operator" } };
        expectedRecipient = ownHuman.Message.Recipient; composer.ReplyTo(ownHuman);
        Descendants(composer).OfType<TextBox>().Single().Text = "Known rejection fixture";
        Descendants(composer).OfType<Button>().Single(b => b.AccessibleName == "Send BirdBox reply").PerformClick(); Application.DoEvents();
        Check(sends == 3, "replying beneath the user's own human message targets its other participant");
        Descendants(composer).OfType<Button>().Single(b => b.Text == "Cancel").PerformClick();
        string longText = "Long message verification\n" + new string('A', 1800) + "\nEnd of the actual message.";
        messages = [messages[0] with { Message = messages[0].Message with { Text = longText } }];
        window.ClientSize = new Size(850, 650); Pump(panel.RefreshFeed()); Application.DoEvents();
        var longBody = Descendants(panel).OfType<RichTextBox>().Single();
        var expand = Descendants(panel).OfType<LinkLabel>().Single(l => l.Text == "Show full original");
        typeof(LinkLabel).GetMethod("OnLinkClicked", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(expand, [new LinkLabelLinkClickedEventArgs(expand.Links[0])]);
        longBody.Select(longBody.TextLength, 0); longBody.ScrollToCaret(); Application.DoEvents();
        var end = longBody.GetPositionFromCharIndex(longBody.TextLength - 1);
        Check(longBody.Text == longText && end.Y >= 0 && end.Y + longBody.Font.Height <= longBody.ClientSize.Height,
            "expanded originals wrap and scroll to the full message ending at a narrow window width");
        longBody.Select(0, longBody.TextLength); Check(longBody.SelectedText == longText, "the entire plain message can be selected for copying");
        Save("workspace-birdbox-long.png"); window.ClientSize = new Size(1350, 750);
        feeds.Open(WorkspaceFeedTabs.CodexActivity); Application.DoEvents(); Pump(((WorkspaceFeedPanel)tabs.SelectedTab!.Controls[0]).RefreshFeed()); Save("workspace-codex-activity.png");
        feeds.Close(page); Check(page.IsDisposed && feeds.Pages.Length == 1 && tabs.TabCount == 2, "closing disposes the page and leaves other tabs");
        feeds.Open("BirdBox"); Check(tabs.SelectedTab != page && tabs.SelectedTab!.Text == "BirdBox", "closed feed reopens in a new page");
        tabs.SelectedTab = tabs.TabPages[0]; Check(tabs.SelectedTab.Text == "Workstation", "desktop tab remains switchable");
        Console.WriteLine("Workspace feed UI checks passed.");
        void Save(string file) { using var bmp = new Bitmap(window.Width, window.Height); window.DrawToBitmap(bmp, new(Point.Empty, bmp.Size)); bmp.Save(Path.Combine(output, file)); }
        Label Receipt() => Descendants(panel).OfType<Label>().Single(l => l.AccessibleName == "Message receipt");
    }
    private static IEnumerable<Control> Descendants(Control control) => control.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Descendants(c)));
    private static void Pump(Task task) { while (!task.IsCompleted) { Application.DoEvents(); Thread.Sleep(10); } task.GetAwaiter().GetResult(); Application.DoEvents(); }
    private static void Check(bool ok, string label) { if (!ok) throw new Exception(label); Console.WriteLine("PASS " + label); }
}
