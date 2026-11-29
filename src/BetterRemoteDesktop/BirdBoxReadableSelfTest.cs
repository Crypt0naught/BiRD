using System.Reflection;

namespace BetterRemoteDesktop;

internal static class BirdBoxReadableSelfTest
{
    private const string Dense = "[job: windows194-token-fixture-recipe-observation-result-source] Milo original checkout q8558 ACTIVE r3 now RELEASED REVIEW r4 at q8559. " +
        "Verdict SOURCE_ONLY_JI01_CAPTURE_INTERFACE_PROPOSED_UNRUN; Ada affected source/interface review needed. " +
        "All 24 input pins and assignment 10271B / 4cb1ce9a8d48eed64a4a547cfe4ca262095f4c8886f6e387206c194a0f05340f verified. " +
        "New isolated recipe16055B retains five member/project/recipe/closure/input pins, strict UTF8/BOM/terminators/anchor/full input hash/predicted count and full inverse equality/hash. " +
        "PrepareBytes retains signature/return and delegates once to ComputeChecked.Prepared; new PrepareObservation delegates to the same common path. " +
        "Only after original checks does it construct Candidate(projected) and ObservationResult(prepared, actual inverse local from Apply(projected,recipe,true)). " +
        "No copied-original substitution, second unrelated invocation or bool/private reflection capture. " +
        "Internal result constructor validates bounded/exact lengths before inverse clone; Candidate and Apply also explicitly bound before clone. " +
        "Getters return bounded clones; no mutable array escapes or global/cross-invocation buffer. " +
        "Data only, no native/disk/provider/owner proof. " +
        "Encoded fit UNMEASURED. " +
        "Packet51608B at C:/ProjectCRS/migration/windows194-token-fixture-recipe-observation-result-source/: source16055B /08261dfc15e21a0dcb7cc0a5e1a3f1a2701bb166ec8151e9da205a28fb178810; contract12341B /77b3dbac29393db6dcd2c8490fab51b0483b225500db29bc2ec803cdd77717a0. " +
        "All77 cases/18 categories/4unsupported+9 negatives and new manual cases UNRUN. " +
        "Testing/launch HOLD, original claims/custody/R3 unknown/freeze preserved. " +
        "One report; queue, BiRD delivery/ACK and independent acceptance remain separate.";

    internal static void Run(string output)
    {
        Directory.CreateDirectory(output);
        var view = BirdBoxMessagePresentation.Readable(Dense);
        Check(view.IsExcerpt && view.Text.Length <= 720 && view.Text.Length < Dense.Length / 2,
            "screenshot-like dense handoff becomes bounded extractive highlights");
        Check(view.Text.Contains("review needed") && view.Text.Contains("manual cases UNRUN") &&
            view.Text.Contains("Testing/launch HOLD") && !view.Text.Contains("Packet51608B") &&
            !view.Text.Contains("4cb1ce9a") && !view.Text.Contains("SOURCE_ONLY") && !view.Text.Contains("q8558") && !view.Text.Contains("categories"),
            "review request, unrun status and hold remain visible while machine codes, revisions, hashes and count inventories move to the original");
        foreach (string statement in view.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            Check(Dense.Contains(statement, StringComparison.Ordinal), "every highlight statement is verbatim source prose");
        string ordinary = "Please review this example before Friday. The URL is https://example.com/docs/v1.2?view=full#examples.\n\n" +
            "```csharp\nvar files = new[] { \"C:/work/report.txt\", \"https://example.com/a.b\" };\nConsole.WriteLine(files.Length);\n```\n\nNo deployment yet.";
        Check(BirdBoxMessagePresentation.Readable(ordinary) == new BirdBoxMessagePresentation.View(ordinary, false),
            "ordinary prose, code, paths, web links and a negative instruction remain exact");
        string longCode = ordinary + new string(' ', 1100) + "\n// sha256: " + new string('a', 64) + "\n// sha256: " + new string('b', 64);
        Check(BirdBoxMessagePresentation.Readable(longCode).Text == longCode,
            "an ordinary fenced code example is not mistaken for a technical handoff inventory");
        string orderNotes = string.Join(" ", Enumerable.Repeat("The customer asked us to retain the original packaging and arrange a replacement next week.", 14)) +
            " Orders 11111111-1111-1111-1111-111111111111 and 22222222-2222-2222-2222-222222222222 remain open.";
        Check(BirdBoxMessagePresentation.Readable(orderNotes).Text == orderNotes,
            "identifiers in ordinary long conversation do not alone trigger extraction");

        AppAppearance.EnableClientTheme();
        Application.EnableVisualStyles();
        using var window = new Form { ClientSize = new(1020, 850), Location = new(-20000, -20000),
            StartPosition = FormStartPosition.Manual, ShowInTaskbar = false, BackColor = AppAppearance.Background, Text = "BirdBox readable message fixture" };
        var at = new DateTimeOffset(2026, 11, 13, 8, 54, 0, TimeSpan.Zero);
        var denseEntry = new NestMessageFeedEntry(new(Guid.NewGuid(), Guid.NewGuid(), "milo", Guid.NewGuid(), Dense,
            "accepted", "", at, at.AddMinutes(9)), "Milo", "Coordinator", Guid.NewGuid());
        var ordinaryEntry = new NestMessageFeedEntry(new(Guid.NewGuid(), Guid.NewGuid(), "coord", denseEntry.Message.Sender,
            "Thanks. Please send the review findings when they are ready. Testing stays on hold until we agree on the next step.",
            "queued", "", at.AddMinutes(10), at.AddMinutes(10), SenderKind: "human"), "Coordinator", "Milo", null);
        using var conversation = new BirdBoxConversation();
        window.Controls.Add(conversation); window.Show(); Application.DoEvents();
        conversation.SetMessages([denseEntry, ordinaryEntry], true); Application.DoEvents();
        Check(conversation.Controls.Count == 2 && Equals(conversation.Controls[0].Tag, ordinaryEntry.Message.Id)
            && Equals(conversation.Controls[1].Tag, denseEntry.Message.Id) && conversation.AutoScrollPosition == Point.Empty,
            "newest BirdBox message appears at the top with scroll anchored at top");
        var first = conversation.Controls.Cast<Control>().First(c => Equals(c.Tag, denseEntry.Message.Id));
        var body = first.Controls.OfType<RichTextBox>().Single();
        var expand = first.Controls.OfType<LinkLabel>().Single(c => c.AccessibleName == "Expand the complete original message");
        var reply = first.Controls.OfType<LinkLabel>().Single(c => c.Text == "Reply");
        Check(body.Text == view.Text && first.Height < window.ClientSize.Height / 2 && expand.Visible && reply.Visible,
            "collapsed dense card stays compact with highlights, original and Reply accessible");
        bool repliedWithOriginal = false;
        conversation.ReplyRequested += selected => repliedWithOriginal = selected.Message.Text == Dense;
        Click(reply);
        Check(repliedWithOriginal && denseEntry.Message.Text == Dense, "Reply receives the unchanged stored original, never display highlights");
        Save("birdbox-readable-default.png");
        Click(expand);
        Check(body.Text == Dense && body.ReadOnly && expand.Text == "Show less",
            "expansion exposes the complete exact original as read-only text");
        conversation.SetMessages([denseEntry with { Message = denseEntry.Message with { Updated = at.AddMinutes(11) } }, ordinaryEntry], true);
        Application.DoEvents();
        Check(body.Text == Dense && expand.Text == "Show less", "receipt refresh preserves the reader's expanded state");
        Save("birdbox-readable-original.png");
        Click(expand); window.ClientSize = new(560, 850); Application.DoEvents();
        Check(body.Width < 530 && first.Width <= conversation.ClientSize.Width && reply.Visible,
            "narrow conversation retains readable wrapping and visible actions");
        Save("birdbox-readable-narrow.png");

        string longText = "Long message verification\n" + new string('A', 1800) + "\nEnd of the actual message.";
        var longEntry = denseEntry with { Message = denseEntry.Message with { Text = longText } };
        window.ClientSize = new(850, 650); conversation.SetMessages([longEntry], true); Application.DoEvents();
        Check(body.Text == longText && expand.Visible && expand.Text == "Show full original", "long unbroken message starts bounded with explicit original expansion");
        nint originalHandle = body.Handle;
        for (int cycle = 0; cycle < 24; cycle++)
        {
            Click(expand); Application.DoEvents();
            body.Select(body.TextLength, 0); body.ScrollToCaret(); Application.DoEvents();
            Point ending = body.GetPositionFromCharIndex(body.TextLength - 1);
            Check(body.Text == longText && ending.Y >= 0 && ending.Y + body.Font.Height <= body.ClientSize.Height && body.Handle == originalHandle,
                "long original can expand and scroll to its ending without native resize reentrancy");
            Click(expand); Application.DoEvents();
            window.ClientSize = cycle % 2 == 0 ? new(560, 650) : new(850, 650); Application.DoEvents();
            conversation.SetMessages([longEntry with { Message = longEntry.Message with { Updated = at.AddMinutes(12 + cycle) } }], true);
            Application.DoEvents();
        }
        Click(expand); Application.DoEvents();
        body.Select(0, body.TextLength);
        Check(body.SelectedText == longText, "expanded long original remains complete and selectable after repeated resize and receipt refresh");
        Save("birdbox-readable-long-original.png");

        void Save(string filename)
        {
            conversation.AutoScrollPosition = Point.Empty; Application.DoEvents();
            using var image = new Bitmap(window.Width, window.Height);
            window.DrawToBitmap(image, new(Point.Empty, image.Size)); image.Save(Path.Combine(output, filename));
        }
    }

    private static void Click(LinkLabel link) => typeof(LinkLabel).GetMethod("OnLinkClicked", BindingFlags.NonPublic | BindingFlags.Instance)!
        .Invoke(link, [new LinkLabelLinkClickedEventArgs(link.Links[0])]);
    private static void Check(bool passed, string message)
    { if (!passed) throw new InvalidOperationException(message); Console.WriteLine("PASS: " + message); }
}
