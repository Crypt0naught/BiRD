namespace BetterRemoteDesktop;

// Plain-text conversation display. Reading and selecting text never sends receipts.
internal sealed class BirdBoxConversation : FlowLayoutPanel
{
    private readonly Dictionary<Guid, MessageCard> cards = [];
    private bool cardFitPending;
    internal event Action<NestMessageFeedEntry>? ReplyRequested;

    internal BirdBoxConversation()
    {
        Dock = DockStyle.Fill; AutoScroll = true; WrapContents = false;
        FlowDirection = FlowDirection.TopDown; Padding = new Padding(16, 4, 16, 12);
        BackColor = AppAppearance.Background; AccessibleName = "BirdBox conversations";
        SizeChanged += (_, _) => ScheduleFitCards();
        HandleCreated += (_, _) => ScheduleFitCards();
    }

    internal void SetMessages(NestMessageFeedEntry[] entries, bool canReply)
    {
        int scroll = -AutoScrollPosition.Y;
        bool following = cards.Count == 0 || scroll <= LogicalToDeviceUnits(48);
        SuspendLayout();
        try
        {
            var ids = entries.Select(e => e.Message.Id).ToHashSet();
            foreach (var id in cards.Keys.Where(id => !ids.Contains(id)).ToArray())
            { Controls.Remove(cards[id]); cards[id].Dispose(); cards.Remove(id); }
            int index = 0;
            foreach (var entry in entries.OrderByDescending(e => e.Message.Created).ThenByDescending(e => e.Message.Updated).ThenBy(e => e.Message.Id))
            {
                if (!cards.TryGetValue(entry.Message.Id, out var card))
                {
                    card = new MessageCard(entry, canReply);
                    card.ReplyRequested += item => ReplyRequested?.Invoke(item);
                    cards.Add(entry.Message.Id, card); Controls.Add(card);
                }
                else card.UpdateMessage(entry);
                Controls.SetChildIndex(card, index++);
            }
            FitCards();
        }
        finally { ResumeLayout(true); }
        if (following && Controls.Count > 0) AutoScrollPosition = Point.Empty;
        else AutoScrollPosition = new Point(0, scroll);
    }

    internal void ClearMessages() => SetMessages([], false);

    private void FitCards()
    {
        int width = Math.Max(100, ClientSize.Width - Padding.Horizontal - SystemInformation.VerticalScrollBarWidth);
        foreach (var card in cards.Values) card.Fit(width);
    }

    private void ScheduleFitCards()
    {
        if (cardFitPending || IsDisposed || Disposing || !IsHandleCreated) return;
        cardFitPending = true;
        BeginInvoke((Action)(() =>
        {
            cardFitPending = false;
            if (!IsDisposed && !Disposing) FitCards();
        }));
    }

    private sealed class MessageCard : TableLayoutPanel
    {
        private readonly Label heading = new() { AutoSize = true, Margin = new Padding(0, 0, 0, 8) };
        private readonly RichTextBox body = new() { ReadOnly = true, BorderStyle = BorderStyle.None,
            ScrollBars = RichTextBoxScrollBars.Vertical, DetectUrls = false, WordWrap = true, TabStop = true,
            Margin = new Padding(0, 0, 0, 8) };
        private readonly Label receipt = new() { AutoSize = true, Margin = Padding.Empty };
        private readonly LinkLabel original = new() { AutoSize = true, Margin = new Padding(0, 0, 0, 10) };
        private readonly LinkLabel reply = new() { Text = "Reply", AutoSize = true, Margin = new Padding(0, 8, 0, 0) };
        private readonly Font textFont = new("Segoe UI", 10), titleFont = new("Segoe UI", 10, FontStyle.Bold), detailFont = new("Segoe UI", 9);
        private NestMessageFeedEntry entry;
        private BirdBoxMessagePresentation.View readable = new("", false);
        private bool expanded;
        private int contentHeight;
        private bool bodyFitPending;
        internal event Action<NestMessageFeedEntry>? ReplyRequested;

        internal MessageCard(NestMessageFeedEntry entry, bool canReply)
        {
            this.entry = entry; Tag = entry.Message.Id;
            AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink; ColumnCount = 1; RowCount = 5;
            Padding = new Padding(14); Margin = new Padding(0, 0, 0, 12); BackColor = AppAppearance.Surface;
            ColumnStyles.Add(new(SizeType.Percent, 100));
            for (int i = 0; i < 5; i++) RowStyles.Add(new(SizeType.AutoSize));
            heading.Font = titleFont; heading.ForeColor = AppAppearance.Text;
            body.Font = textFont; body.BackColor = AppAppearance.Surface; body.ForeColor = AppAppearance.Text;
            receipt.Font = detailFont; receipt.ForeColor = AppAppearance.Muted;
            reply.Font = detailFont; reply.LinkColor = reply.ActiveLinkColor = reply.VisitedLinkColor = AppAppearance.Accent;
            original.Font = detailFont; original.LinkColor = original.ActiveLinkColor = original.VisitedLinkColor = AppAppearance.Accent;
            original.AccessibleName = "Expand the complete original message";
            original.LinkClicked += (_, _) => { expanded = !expanded; ShowBody(); };
            reply.Visible = canReply; reply.LinkClicked += (_, _) => ReplyRequested?.Invoke(this.entry);
            // RichEdit raises this from native window processing. Changing its
            // bounds or scrollbar styles here can reenter layout or recreate
            // the native handle while RichEdit is still using it.
            body.ContentsResized += (_, e) => { contentHeight = e.NewRectangle.Height + LogicalToDeviceUnits(6); ScheduleFitBody(); };
            HandleCreated += (_, _) => ScheduleFitBody();
            Controls.Add(heading); Controls.Add(body); Controls.Add(original); Controls.Add(receipt); Controls.Add(reply);
            Paint += (_, e) => { using var pen = new Pen(AppAppearance.Border); e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1); };
            UpdateMessage(entry);
        }

        internal void UpdateMessage(NestMessageFeedEntry value)
        {
            entry = value;
            heading.Text = value.SenderName + " → " + value.RecipientName + "\n" + value.Message.Created.ToLocalTime().ToString("g");
            heading.AccessibleName = "Message from " + value.SenderName + " to " + value.RecipientName;
            readable = BirdBoxMessagePresentation.Readable(value.Message.Text);
            ShowBody();
            receipt.Text = (value.AckId is not null ? "Acknowledged" : value.Message.State is "accepted" or "completed" ? "Accepted (legacy receipt)" : "No read receipt") +
                " · " + value.Message.State + " · Updated " + value.Message.Updated.ToLocalTime().ToString("g");
            receipt.AccessibleName = "Message receipt";
        }

        private void ShowBody()
        {
            string text = expanded ? entry.Message.Text : readable.Text;
            if (body.Text != text) body.Text = text;
            body.AccessibleName = expanded ? "Complete original message" : readable.IsExcerpt ? "Message highlights; full original available" : "Message text";
            original.Text = expanded ? "Show less" : readable.IsExcerpt ? "Highlights · Show full original" : "Show full original";
            original.AccessibleName = expanded ? "Collapse original message" : "Expand the complete original message";
            ScheduleFitBody();
        }

        private void ScheduleFitBody()
        {
            if (bodyFitPending || IsDisposed || Disposing || !IsHandleCreated) return;
            bodyFitPending = true;
            BeginInvoke((Action)(() =>
            {
                bodyFitPending = false;
                if (!IsDisposed && !Disposing) FitBody();
            }));
        }

        private void FitBody()
        {
            int limit = LogicalToDeviceUnits(expanded ? 480 : 210);
            int needed = Math.Max(textFont.Height + LogicalToDeviceUnits(6), contentHeight);
            int height = Math.Min(limit, needed);
            if (body.Height != height) body.Height = height;
            // Keep scrollbar styles fixed for the handle's lifetime. Vertical
            // scrolling is automatically available only when content needs it.
            original.Visible = expanded || readable.IsExcerpt || needed > limit;
        }

        internal void Fit(int width)
        {
            if (Width != width) Width = width;
            int inside = Math.Max(50, width - Padding.Horizontal);
            heading.MaximumSize = receipt.MaximumSize = new Size(inside, 0);
            body.Width = inside;
        }

        protected override void Dispose(bool disposing)
        { base.Dispose(disposing); if (disposing) { textFont.Dispose(); titleFont.Dispose(); detailFont.Dispose(); } }
    }
}
