using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

public sealed partial class ResourcesForm
{
    private void RebuildFeed()
    {
        feedScroll.SuspendLayout();
        try
        {
            feedScroll.AutoScrollPosition = Point.Empty;
            foreach (Control c in feedScroll.Controls.Cast<Control>().ToArray()) c.Dispose();
            feedScroll.Controls.Clear();

            int contentWidth = Math.Max(S(260), feedScroll.ClientSize.Width - feedScroll.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - S(2));
            string query = searchBox.Text.Trim();
            int y = S(4);

            if (segmentedTabs.SelectedIndex == 0)
            {
                y = BuildWorkstationTabCards(contentWidth, query, y);
            }
            else
            {
                y = BuildRemoteTabCards(contentWidth, query, y);
            }

            // Invisible spacer for comfortable scroll bottom margin
            feedScroll.Controls.Add(new Panel { Bounds = new Rectangle(0, y, 1, S(10)), BackColor = Color.Transparent });
        }
        finally
        {
            feedScroll.ResumeLayout(true);
        }
    }

    private int BuildWorkstationTabCards(int width, string query, int y)
    {
        int startYValue = y;
        var categories = new (string Key, string Title, string Subtitle, AnuLanGlyph Icon, string Kind, Action AddAction)[]
        {
            ("local:web", "Web Pages", "Local HTTP/HTTPS services", AnuLanGlyph.Globe, HostResourceProtocol.KindWeb, () => _ = ShowLocalWebDialogAsync(null)),
            ("local:file-share", "File Shares", IsCrsMode ? "Shared folders on this computer" : "Shared folders & Windows SMB", AnuLanGlyph.Folder, HostResourceProtocol.KindFileShare, () => _ = AddFileShareAsync()),
            ("local:printer", "Printers", "Installed Windows printers", AnuLanGlyph.Printer, HostResourceProtocol.KindPrinter, () => _ = AddPrinterAsync())
        };

        foreach (var cat in categories)
        {
            var items = localResources
                .Where(r => r.Kind == cat.Kind && MatchesLocalQuery(r, query))
                .OrderByDescending(r => r.SharedWith.Length > 0)
                .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (!string.IsNullOrEmpty(query) && items.Count == 0) continue;

            bool collapsed = collapsedGroups.TryGetValue(cat.Key, out var isCollapsed) && isCollapsed;
            var card = CreateGroupCard(
                width,
                cat.Icon,
                cat.Title,
                cat.Subtitle,
                items.Count,
                collapsed,
                onToggle: () => { collapsedGroups[cat.Key] = !collapsed; RebuildFeed(); },
                buildRows: (panel, startY, rowWidth) =>
                {
                    if (items.Count == 0)
                    {
                        var emptyRow = CreateEmptyActionRow(rowWidth, $"No {cat.Title.ToLowerInvariant()} added yet", "+ Add", cat.AddAction);
                        emptyRow.Location = new Point(1, startY);
                        panel.Controls.Add(emptyRow);
                        return startY + emptyRow.Height;
                    }

                    int rowY = startY;
                    foreach (var r in items)
                    {
                        var row = CreateLocalResourceRow(rowWidth, r);
                        row.Location = new Point(1, rowY);
                        panel.Controls.Add(row);
                        rowY += row.Height;
                    }
                    string addMoreText = cat.Kind switch
                    {
                        HostResourceProtocol.KindFileShare => "Share another folder…",
                        HostResourceProtocol.KindWeb => "Add another web page…",
                        HostResourceProtocol.KindPrinter => "Add another printer…",
                        _ => "Add another resource…"
                    };
                    var addMoreRow = CreateEmptyActionRow(rowWidth, addMoreText, "+ Add", cat.AddAction);
                    addMoreRow.Location = new Point(1, rowY);
                    panel.Controls.Add(addMoreRow);
                    return rowY + addMoreRow.Height;
                });

            card.Location = new Point(feedScroll.Padding.Left, y);
            feedScroll.Controls.Add(card);
            y += card.Height + S(10);
        }

        if (y == startYValue)
        {
            var none = CreateEmptyStateCard(width, "No matching workstation resources", "Clear the search filter or click + to add a resource.", null, null);
            none.Location = new Point(feedScroll.Padding.Left, y);
            feedScroll.Controls.Add(none);
            y += none.Height + S(10);
        }
        return y;
    }

    private int BuildRemoteTabCards(int width, string query, int y)
    {
        if (!IsCrsMode)
        {
            // Compact Nest account card/strip
            var authCard = CreateAccountStripCard(width);
            authCard.Location = new Point(feedScroll.Padding.Left, y);
            feedScroll.Controls.Add(authCard);
            y += authCard.Height + S(10);

            if (activeNestLogin is null)
                return y;
        }
        else if (crsSession is not null)
        {
            var crsStrip = CreateCrsAccountStripCard(width);
            crsStrip.Location = new Point(feedScroll.Padding.Left, y);
            feedScroll.Controls.Add(crsStrip);
            y += crsStrip.Height + S(10);
        }

        var filtered = sharedToMe.Where(r => MatchesRemoteQuery(r, query)).ToArray();
        if (filtered.Length == 0)
        {
            string title = sharedToMe.Length == 0 ? "No remote resources shared yet" : "No matching remote resources";
            string sub = sharedToMe.Length == 0
                ? (IsCrsMode
                    ? "Resources shared to your Google account from other CRS computers will appear here."
                    : "Resources shared to your Nest account from other BiRD hosts will appear here.")
                : "Try a different search filter.";
            var empty = CreateEmptyStateCard(width, title, sub, "Refresh", () => _ = (IsCrsMode ? RefreshCrsAllAsync() : RefreshSharedToMeAsync(rebuild: true)));
            empty.Location = new Point(feedScroll.Padding.Left, y);
            feedScroll.Controls.Add(empty);
            y += empty.Height + S(10);
            return y;
        }

        var groups = filtered
            .GroupBy(r => r.HostId, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Any(x => x.Online))
            .ThenBy(g => g.First().HostName, StringComparer.OrdinalIgnoreCase);

        foreach (var grp in groups)
        {
            var first = grp.First();
            string key = "remote:" + grp.Key;
            bool collapsed = collapsedGroups.TryGetValue(key, out var isCollapsed) && isCollapsed;
            string hostSub = !string.IsNullOrWhiteSpace(first.WireGuardIpv4)
                ? first.WireGuardIpv4!
                : first.Online ? "WireGuard inactive" : "Host offline";

            var hostIcon = grp.All(x => x.Kind == HostResourceProtocol.KindPrinter)
                ? AnuLanGlyph.Printer
                : AnuLanGlyph.Server;

            var ordered = grp.OrderBy(x => KindSortOrder(x.Kind)).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();

            var card = CreateGroupCard(
                width,
                hostIcon,
                first.HostName,
                hostSub,
                ordered.Count,
                collapsed,
                onToggle: () => { collapsedGroups[key] = !collapsed; RebuildFeed(); },
                buildRows: (panel, startY, rowWidth) =>
                {
                    int rowY = startY;
                    foreach (var r in ordered)
                    {
                        var row = CreateRemoteResourceRow(rowWidth, r);
                        row.Location = new Point(1, rowY);
                        panel.Controls.Add(row);
                        rowY += row.Height;
                    }
                    return rowY;
                });

            card.Location = new Point(feedScroll.Padding.Left, y);
            feedScroll.Controls.Add(card);
            y += card.Height + S(10);
        }

        return y;
    }

    private AnuLanRoundedCard CreateGroupCard(
        int width,
        AnuLanGlyph icon,
        string title,
        string subtitle,
        int serviceCount,
        bool collapsed,
        Action onToggle,
        Func<Panel, int, int, int> buildRows)
    {
        var card = new AnuLanRoundedCard { Palette = palette, Width = width };
        int innerW = width - 2;

        using var measureTitleFont = new Font("Segoe UI Semibold", 9.8f);
        using var measureSubFont = new Font("Segoe UI", 8.4f);
        int titleH = Math.Max(S(20), measureTitleFont.Height + S(2));
        int subH = Math.Max(S(18), measureSubFont.Height + S(2));
        int headerTopPad = S(10);
        int headerH = Math.Max(S(58), headerTopPad * 2 + titleH + subH);

        var header = new Panel { Bounds = new Rectangle(1, 1, innerW, headerH), BackColor = Color.Transparent, Cursor = Cursors.Hand };
        EnableDoubleBuffer(header);
        bool headerHover = false;
        header.MouseEnter += (_, _) => { headerHover = true; header.Invalidate(); };
        header.MouseLeave += (_, _) => { headerHover = false; header.Invalidate(); };
        header.Click += (_, _) => onToggle();
        header.Paint += (_, e) =>
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            if (headerHover)
            {
                using var hb = new SolidBrush(palette.CardHover);
                AnuLanDraw.FillRounded(g, hb, new RectangleF(1, 1, header.Width - 2, header.Height - 2), Sf(9f));
            }

            float iconSize = Sf(22f);
            AnuLanDraw.DrawGlyph(g, icon, new RectangleF(Sf(14f), (header.Height - iconSize) / 2f, iconSize, iconSize), palette.TextSecondary, Sf(1.55f));

            string countLabel = serviceCount == 1 ? "1 service" : $"{serviceCount} services";
            using var countFont = new Font("Segoe UI", 8.5f);
            int countW = Math.Max(S(74), TextRenderer.MeasureText(g, countLabel, countFont, Size.Empty, TextFormatFlags.NoPadding).Width + S(8));
            int chevSize = S(14);
            int rightReserve = countW + chevSize + S(22);
            int textLeft = S(48);
            int textW = Math.Max(S(80), header.Width - textLeft - rightReserve);

            using var titleFont = new Font("Segoe UI Semibold", 9.8f);
            TextRenderer.DrawText(g, title, titleFont, new Rectangle(textLeft, headerTopPad, textW, titleH), palette.TextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

            using var subFont = new Font("Segoe UI", 8.4f);
            TextRenderer.DrawText(g, subtitle, subFont, new Rectangle(textLeft, headerTopPad + titleH, textW, subH), palette.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

            int chevX = header.Width - chevSize - S(12);
            TextRenderer.DrawText(g, countLabel, countFont, new Rectangle(chevX - countW - S(6), 0, countW, header.Height), palette.TextSecondary,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            AnuLanDraw.DrawGlyph(g, collapsed ? AnuLanGlyph.ChevronDown : AnuLanGlyph.ChevronUp,
                new RectangleF(chevX, (header.Height - chevSize) / 2f, chevSize, chevSize), palette.TextSecondary, Sf(1.6f));
        };

        card.Controls.Add(header);
        int totalHeight = header.Bottom + 1;
        if (!collapsed)
        {
            totalHeight = buildRows(card, header.Bottom, innerW) + 2;
        }
        card.Height = totalHeight;
        return card;
    }

    private Panel CreateLocalResourceRow(int width, LocalWorkstationResource r)
    {
        bool isShared = r.SharedWith.Length > 0;
        using var measureTitle = new Font("Segoe UI Semibold", 9.6f);
        using var measureMeta = new Font("Segoe UI", 8.3f);
        using var measureSub = new Font("Segoe UI", 7.9f);
        int topPad = S(9);
        int line1H = Math.Max(S(19), measureTitle.Height + S(2));
        int line2H = Math.Max(S(16), measureMeta.Height + S(2));
        int line3H = Math.Max(S(15), measureSub.Height + S(2));
        int rowH = Math.Max(S(70), topPad * 2 + line1H + line2H + line3H + S(2));

        var row = new Panel { Size = new Size(width, rowH), BackColor = Color.Transparent, Cursor = Cursors.Hand };
        EnableDoubleBuffer(row);

        bool hovered = false;
        row.MouseEnter += (_, _) => { hovered = true; row.Invalidate(); };
        row.MouseLeave += (_, _) => { hovered = false; row.Invalidate(); };

        int btnH = Math.Max(S(29), measureMeta.Height + S(12));
        int actionW = S(78);
        int moreW = S(26);
        int rightPad = S(6);
        int btnY = Math.Max(S(6), (rowH - btnH) / 2);

        var actionBtn = new AnuLanPillButton(isShared ? "Shared" : "Share", primary: !isShared)
        {
            Palette = palette,
            Size = new Size(actionW, btnH),
            Location = new Point(width - rightPad - moreW - S(4) - actionW, btnY)
        };
        actionBtn.Click += async (_, _) => await OpenShareDialogAsync(r);

        var moreBtn = new AnuLanIconButton(AnuLanGlyph.MoreDots)
        {
            Palette = palette,
            Size = new Size(moreW, btnH),
            Location = new Point(width - rightPad - moreW, btnY)
        };
        moreBtn.Click += (_, _) => ShowLocalResourceMenu(r, moreBtn);

        row.Click += async (_, _) => await OpenShareDialogAsync(r);
        row.MouseUp += (_, e) => { if (e.Button == MouseButtons.Right) ShowLocalResourceMenu(r, row, e.Location); };

        row.Paint += (_, e) =>
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            if (hovered)
            {
                using var hb = new SolidBrush(palette.CardHover);
                g.FillRectangle(hb, 0, 1, row.Width, row.Height - 1);
            }
            using var div = new Pen(palette.Divider, 1f);
            g.DrawLine(div, S(14), 0, row.Width - S(14), 0);

            float iconSize = Sf(20f);
            AnuLanDraw.DrawGlyph(g, GlyphForKind(r.Kind), new RectangleF(Sf(16f), (row.Height - iconSize) / 2f, iconSize, iconSize), palette.TextSecondary, Sf(1.55f));

            int textLeft = S(48);
            int textW = Math.Max(S(80), actionBtn.Left - textLeft - S(8));
            using var titleFont = new Font("Segoe UI Semibold", 9.6f);
            using var metaFont = new Font("Segoe UI", 8.3f);
            using var subFont = new Font("Segoe UI", 7.9f);

            TextRenderer.DrawText(g, r.Name, titleFont, new Rectangle(textLeft, topPad, textW, line1H), palette.TextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

            string protoLine = FormatLocalProtoLine(r);
            TextRenderer.DrawText(g, protoLine, metaFont, new Rectangle(textLeft, topPad + line1H + S(1), textW, line2H), palette.TextSecondary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

            string shareLine = isShared
                ? "Shared with " + string.Join(", ", r.SharedWith)
                : "Not shared";
            Color shareColor = isShared ? palette.ConnectedGreen : palette.TextMuted;
            TextRenderer.DrawText(g, shareLine, subFont, new Rectangle(textLeft, topPad + line1H + line2H + S(2), textW, line3H), shareColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        };

        row.Controls.AddRange([actionBtn, moreBtn]);
        return row;
    }

    private Panel CreateRemoteResourceRow(int width, NestResourceDescriptor r)
    {
        using var measureTitle = new Font("Segoe UI Semibold", 9.6f);
        using var measureMeta = new Font("Segoe UI", 8.3f);
        using var measureSub = new Font("Segoe UI", 7.9f);
        int topPad = S(9);
        int line1H = Math.Max(S(19), measureTitle.Height + S(2));
        int line2H = Math.Max(S(16), measureMeta.Height + S(2));
        int line3H = Math.Max(S(15), measureSub.Height + S(2));
        int rowH = Math.Max(S(70), topPad * 2 + line1H + line2H + line3H + S(2));

        var row = new Panel { Size = new Size(width, rowH), BackColor = Color.Transparent, Cursor = Cursors.Hand };
        EnableDoubleBuffer(row);

        bool hovered = false;
        row.MouseEnter += (_, _) => { hovered = true; row.Invalidate(); };
        row.MouseLeave += (_, _) => { hovered = false; row.Invalidate(); };

        bool canOpen = !string.IsNullOrWhiteSpace(r.AccessUrl) && r.Online;
        bool isIppPrinter = r.Kind == HostResourceProtocol.KindPrinter && r.Protocol == HostResourceProtocol.ProtocolIpp;
        bool printerInstalled = !IsCrsMode && isIppPrinter && IsLocalPrinterInstalled(r, out _);
        string btnText = !IsCrsMode && isIppPrinter ? (printerInstalled ? "Queue" : "Install") : "Open";
        int btnW = S(88);
        int btnH = Math.Max(S(30), measureMeta.Height + S(12));
        var openBtn = new AnuLanPillButton(btnText, primary: !printerInstalled, trailingGlyph: AnuLanGlyph.ExternalLink)
        {
            Palette = palette,
            Enabled = canOpen,
            Size = new Size(btnW, btnH),
            Location = new Point(width - btnW - S(14), Math.Max(S(6), (rowH - btnH) / 2))
        };
        bool isWebDavShare = r.Kind == HostResourceProtocol.KindFileShare && r.Protocol == HostResourceProtocol.ProtocolWebDav;
        bool isSmbShare = r.Kind == HostResourceProtocol.KindFileShare && r.Protocol == HostResourceProtocol.ProtocolSmb;
        openBtn.Click += async (_, _) =>
        {
            if (!IsCrsMode && isIppPrinter) await InstallOrOpenPrinterAsync(r);
            else if (!IsCrsMode && isSmbShare) await OpenSmbShareAsync(r, driveLetter: null);
            else if (isWebDavShare) await OpenShareBrowserAsync(r);
            else await OpenRemoteResourceAsync(r, explorerWebDav: false);
        };

        row.DoubleClick += async (_, _) =>
        {
            if (!IsCrsMode && isIppPrinter) await InstallOrOpenPrinterAsync(r);
            else if (!IsCrsMode && isSmbShare) await OpenSmbShareAsync(r, driveLetter: null);
            else if (isWebDavShare) await OpenShareBrowserAsync(r);
            else await OpenRemoteResourceAsync(r, explorerWebDav: false);
        };
        row.MouseUp += (_, e) => { if (e.Button == MouseButtons.Right) ShowRemoteResourceMenu(r, row, e.Location); };

        row.Paint += (_, e) =>
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            if (hovered)
            {
                using var hb = new SolidBrush(palette.CardHover);
                g.FillRectangle(hb, 0, 1, row.Width, row.Height - 1);
            }
            using var div = new Pen(palette.Divider, 1f);
            g.DrawLine(div, S(14), 0, row.Width - S(14), 0);

            float iconSize = Sf(20f);
            AnuLanDraw.DrawGlyph(g, GlyphForKind(r.Kind), new RectangleF(Sf(16f), (row.Height - iconSize) / 2f, iconSize, iconSize), palette.TextSecondary, Sf(1.55f));

            int textLeft = S(48);
            int textW = Math.Max(S(80), openBtn.Left - textLeft - S(8));
            using var titleFont = new Font("Segoe UI Semibold", 9.6f);
            using var metaFont = new Font("Segoe UI", 8.3f);
            using var subFont = new Font("Segoe UI", 7.9f);

            TextRenderer.DrawText(g, r.Name, titleFont, new Rectangle(textLeft, topPad, textW, line1H), palette.TextPrimary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

            string protoLine = FormatRemoteProtoLine(r);
            TextRenderer.DrawText(g, protoLine, metaFont, new Rectangle(textLeft, topPad + line1H + S(1), textW, line2H), palette.TextSecondary,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

            var activeMount = isWebDavShare ? BiRDCloudDriveManager.GetMount(r.Id) : null;
            char mountedSmbLetter = default;
            bool hasSmbMount = isSmbShare && mountedSmbDrives.TryGetValue(r.Id, out mountedSmbLetter);
            string note = !r.Online
                ? "Host offline"
                : string.IsNullOrWhiteSpace(r.AccessUrl)
                    ? "Waiting for host VPN IP"
                    : hasSmbMount
                        ? $"Mounted at {mountedSmbLetter}:\\ · {r.AccessMode}"
                        : activeMount is not null
                            ? $"Mounted at {activeMount.DriveRoot} · {r.AccessMode}"
                            : r.Protocol == HostResourceProtocol.ProtocolSmb
                                ? (r.ManagedSmb
                                    ? (!string.IsNullOrWhiteSpace(r.PublishedBy)
                                        ? $"Native SMB · {r.AccessMode} · Shared by {r.PublishedBy}"
                                        : $"Native SMB · {r.AccessMode}")
                                    : "External SMB · Windows credentials")
                                : !string.IsNullOrWhiteSpace(r.PublishedBy)
                                    ? $"Shared by {r.PublishedBy}"
                                    : r.AccessMode;
            Color noteColor = !r.Online ? palette.WarningAmber : palette.TextMuted;
            TextRenderer.DrawText(g, note, subFont, new Rectangle(textLeft, topPad + line1H + line2H + S(2), textW, line3H), noteColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        };

        row.Controls.Add(openBtn);
        return row;
    }

    private Panel CreateEmptyActionRow(int width, string message, string buttonText, Action onClick)
    {
        int rowH = Math.Max(S(50), Font.Height + S(24));
        var row = new Panel { Size = new Size(width, rowH), BackColor = Color.Transparent };
        EnableDoubleBuffer(row);
        int btnW = S(78);
        int btnH = Math.Max(S(28), Font.Height + S(10));
        var btn = new AnuLanPillButton(buttonText, primary: false)
        {
            Palette = palette,
            Size = new Size(btnW, btnH),
            Location = new Point(width - btnW - S(14), (rowH - btnH) / 2)
        };
        btn.Click += (_, _) => onClick();
        row.Paint += (_, e) =>
        {
            using var div = new Pen(palette.Divider, 1f);
            e.Graphics.DrawLine(div, S(14), 0, row.Width - S(14), 0);
            using var f = new Font("Segoe UI", 8.6f);
            TextRenderer.DrawText(e.Graphics, message, f, new Rectangle(S(16), 0, Math.Max(S(80), btn.Left - S(24)), row.Height), palette.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        };
        row.Controls.Add(btn);
        return row;
    }

    private AnuLanRoundedCard CreateCrsAccountStripCard(int width)
    {
        int cardH = Math.Max(S(46), Font.Height + S(24));
        var card = new AnuLanRoundedCard { Palette = palette, Size = new Size(width, cardH) };
        string who = !string.IsNullOrWhiteSpace(crsSession?.DisplayName)
            ? $"{crsSession.DisplayName} ({crsSession.Email})"
            : (crsSession?.Email ?? "Google account");
        var lbl = new Label
        {
            Bounds = new Rectangle(S(14), 1, Math.Max(S(80), width - S(28)), cardH - 2),
            BackColor = Color.Transparent,
            ForeColor = palette.TextSecondary,
            Font = cardBodyFont,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            Text = $"Signed in via CRS · {who}"
        };
        card.Controls.Add(lbl);
        return card;
    }

    private AnuLanRoundedCard CreateAccountStripCard(int width)
    {
        int cardH = activeNestLogin is null ? Math.Max(S(66), Font.Height * 3 + S(16)) : Math.Max(S(46), Font.Height + S(24));
        var card = new AnuLanRoundedCard { Palette = palette, Size = new Size(width, cardH) };
        if (activeNestLogin is { } login)
        {
            int btnW = S(78);
            int btnH = Math.Max(S(26), Font.Height + S(8));
            var signOutBtn = new AnuLanPillButton("Sign out", primary: false)
            {
                Palette = palette,
                Size = new Size(btnW, btnH),
                Location = new Point(width - btnW - S(14), (cardH - btnH) / 2)
            };
            signOutBtn.Click += async (_, _) =>
            {
                activeNestLogin = null;
                try { if (File.Exists(WorkstationResourceRuntime.LocalSessionPath)) File.Delete(WorkstationResourceRuntime.LocalSessionPath); } catch { }
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                    await WorkstationResourceRuntime.Shared.UnbindUserSessionAsync(cts.Token);
                sharedToMe = [];
                UpdateTabLabels();
                RebuildFeed();
            };
            var lbl = new Label
            {
                Bounds = new Rectangle(S(14), 1, Math.Max(S(80), signOutBtn.Left - S(22)), cardH - 2),
                BackColor = Color.Transparent,
                ForeColor = palette.TextSecondary,
                Font = cardBodyFont,
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,
                Text = $"Signed in as {login.Username} · {FormatRelayHost(activeNestRelay)}"
            };
            card.Controls.AddRange([lbl, signOutBtn]);
        }
        else
        {
            int btnW = S(84);
            int btnH = Math.Max(S(30), Font.Height + S(10));
            var signInBtn = new AnuLanPillButton("Sign in", primary: true)
            {
                Palette = palette,
                Size = new Size(btnW, btnH),
                Location = new Point(width - btnW - S(14), (cardH - btnH) / 2)
            };
            signInBtn.Click += async (_, _) => await PromptNestSignInAsync();
            var lbl = new Label
            {
                Bounds = new Rectangle(S(14), S(6), Math.Max(S(80), signInBtn.Left - S(22)), cardH - S(12)),
                BackColor = Color.Transparent,
                ForeColor = palette.TextSecondary,
                Font = cardBodyFont,
                TextAlign = ContentAlignment.MiddleLeft,
                Text = "Sign in to Nest to view remote resources shared with your account."
            };
            card.Controls.AddRange([lbl, signInBtn]);
        }
        return card;
    }

    private AnuLanRoundedCard CreateEmptyStateCard(int width, string title, string subtitle, string? actionText, Action? onAction)
    {
        int titleH = Math.Max(S(22), cardTitleFont.Height + S(4));
        int subH = Math.Max(S(36), cardSubFont.Height * 2 + S(8));
        int btnH = Math.Max(S(28), cardSubFont.Height + S(10));
        int cardH = actionText is null ? S(14) + titleH + S(4) + subH + S(12) : S(14) + titleH + S(4) + subH + S(8) + btnH + S(14);
        var card = new AnuLanRoundedCard { Palette = palette, Size = new Size(width, cardH) };
        var t = new Label
        {
            Bounds = new Rectangle(S(16), S(14), width - S(32), titleH),
            BackColor = Color.Transparent,
            ForeColor = palette.TextPrimary,
            Font = cardTitleFont,
            Text = title
        };
        var s = new Label
        {
            Bounds = new Rectangle(S(16), S(14) + titleH + S(4), width - S(32), subH),
            BackColor = Color.Transparent,
            ForeColor = palette.TextMuted,
            Font = cardSubFont,
            Text = subtitle
        };
        card.Controls.AddRange([t, s]);
        if (actionText is not null && onAction is not null)
        {
            var btn = new AnuLanPillButton(actionText, primary: true)
            {
                Palette = palette,
                Size = new Size(S(96), btnH),
                Location = new Point(S(16), S(14) + titleH + S(4) + subH + S(6))
            };
            btn.Click += (_, _) => onAction();
            card.Controls.Add(btn);
        }
        return card;
    }

    private void ShowLocalResourceMenu(LocalWorkstationResource r, Control anchor, Point? location = null)
    {
        var menu = CreateThemedMenu();
        menu.Items.Add(IsCrsMode ? "Share with CRS users…" : "Share with Nest accounts…", null, async (_, _) => await OpenShareDialogAsync(r));
        if (r.Kind == HostResourceProtocol.KindWeb)
            menu.Items.Add(IsCrsMode ? "Edit Local URL…" : "Edit URL & Port…", null, async (_, _) => await ShowLocalWebDialogAsync(r));
        if (!IsCrsMode && r.Kind == HostResourceProtocol.KindFileShare && r.Protocol == HostResourceProtocol.ProtocolSmb)
        {
            bool isRw = r.AccessMode == HostResourceProtocol.AccessReadWrite;
            menu.Items.Add(isRw ? "Switch to Read-Only" : "Switch to Read / Write", null,
                async (_, _) => await ToggleManagedSmbAccessModeAsync(r));
        }

        if (!IsCrsMode)
        {
            string? link = FormatLocalWireGuardLink(r);
            if (!string.IsNullOrWhiteSpace(link))
                menu.Items.Add(r.Protocol == HostResourceProtocol.ProtocolSmb ? "Copy SMB Path" : "Copy WireGuard Link", null, (_, _) => CopyLinkWithFeedback(link));
        }

        menu.Items.Add(new ToolStripSeparator());
        if (r.Native)
        {
            if (r.SharedWith.Length > 0)
                menu.Items.Add("Stop Sharing", null, async (_, _) => await RemoveResourceAsync(r, hideNative: false));
            menu.Items.Add("Remove from BiRD", null, async (_, _) => await RemoveResourceAsync(r, hideNative: true));
        }
        else
        {
            menu.Items.Add("Remove", null, async (_, _) => await RemoveResourceAsync(r, hideNative: false));
        }
        menu.Show(anchor, location ?? new Point(0, anchor.Height + 2));
    }

    private void ShowRemoteResourceMenu(NestResourceDescriptor r, Control anchor, Point location)
    {
        var menu = CreateThemedMenu();
        bool isWebDavShare = r.Kind == HostResourceProtocol.KindFileShare && r.Protocol == HostResourceProtocol.ProtocolWebDav;
        bool isSmbShare = r.Kind == HostResourceProtocol.KindFileShare && r.Protocol == HostResourceProtocol.ProtocolSmb;
        bool isIppPrinter = r.Kind == HostResourceProtocol.KindPrinter && r.Protocol == HostResourceProtocol.ProtocolIpp;
        if (!IsCrsMode && isIppPrinter && !string.IsNullOrWhiteSpace(r.WireGuardIpv4))
        {
            bool installed = IsLocalPrinterInstalled(r, out string localName);
            if (installed)
            {
                menu.Items.Add("Open Print Queue", null, (_, _) => OpenWindowsPrinterQueue(localName));
                var testItem = menu.Items.Add("Print Test Page", null, (_, _) => PrintWindowsTestPage(localName));
                testItem.Enabled = r.Online;
                var webItem = menu.Items.Add("Open Web Print Page", null, async (_, _) => await OpenRemoteResourceAsync(r, explorerWebDav: false));
                webItem.Enabled = !string.IsNullOrWhiteSpace(r.AccessUrl) && r.Online;
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("Uninstall Printer", null, async (_, _) => await UninstallLocalPrinterAsync(localName));
            }
            else
            {
                var installItem = menu.Items.Add("Install Local Printer", null, async (_, _) => await InstallOrOpenPrinterAsync(r));
                installItem.Enabled = r.Online;
                var webItem = menu.Items.Add("Open Web Print Page", null, async (_, _) => await OpenRemoteResourceAsync(r, explorerWebDav: false));
                webItem.Enabled = !string.IsNullOrWhiteSpace(r.AccessUrl) && r.Online;
            }
        }
        else if (!IsCrsMode && isSmbShare)
        {
            if (mountedSmbDrives.TryGetValue(r.Id, out char mountedLetter))
            {
                menu.Items.Add($"Open {mountedLetter}:\\ in Explorer", null, (_, _) =>
                {
                    try { SmbShareClient.OpenInExplorer($"{mountedLetter}:\\"); } catch { }
                });
                menu.Items.Add($"Disconnect Drive {mountedLetter}:", null, (_, _) => DisconnectSmbDrive(r.Id, mountedLetter));
            }
            else
            {
                var openItem = menu.Items.Add("Open in Explorer", null, async (_, _) => await OpenSmbShareAsync(r, driveLetter: null));
                openItem.Enabled = !string.IsNullOrWhiteSpace(r.AccessUrl) && r.Online;

                var mountItem = menu.Items.Add("Mount as Drive…", null, async (_, _) => await MountSmbDrivePromptAsync(r));
                mountItem.Enabled = !string.IsNullOrWhiteSpace(r.AccessUrl) && r.Online;
            }
        }
        else if (isWebDavShare && (IsCrsMode || !string.IsNullOrWhiteSpace(r.WireGuardIpv4)))
        {
            var browseItem = menu.Items.Add($"Open in {BrandName} Share Browser", null, async (_, _) => await OpenShareBrowserAsync(r));
            browseItem.Enabled = !string.IsNullOrWhiteSpace(r.AccessUrl) && r.Online;

            var activeMount = BiRDCloudDriveManager.GetMount(r.Id);
            if (activeMount is not null)
            {
                menu.Items.Add($"Open {activeMount.DriveRoot} in Explorer", null, (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo(activeMount.DriveRoot) { UseShellExecute = true }); } catch { }
                });
                menu.Items.Add($"Unmount Drive {activeMount.DriveLetter}:", null, (_, _) =>
                {
                    BiRDCloudDriveManager.Unmount(r.Id);
                    if (IsCrsMode) ReleaseCrsTunnel(r.Id);
                    RebuildFeed();
                });
            }
            else
            {
                var mountItem = menu.Items.Add("Mount as Unlimited Drive…", null, async (_, _) => await MountDrivePromptAsync(r));
                mountItem.Enabled = !string.IsNullOrWhiteSpace(r.AccessUrl) && r.Online;
            }

            menu.Items.Add(new ToolStripSeparator());
            var webItem = menu.Items.Add("Open in Browser", null, async (_, _) => await OpenRemoteResourceAsync(r, explorerWebDav: false));
            webItem.Enabled = !string.IsNullOrWhiteSpace(r.AccessUrl) && r.Online;
        }
        else
        {
            string openLabel = isIppPrinter ? "Open Web Print Page" : (r.Kind == HostResourceProtocol.KindFileShare ? "Open in Explorer" : "Open");
            var openItem = menu.Items.Add(openLabel,
                null, async (_, _) => await OpenRemoteResourceAsync(r, explorerWebDav: false));
            openItem.Enabled = !string.IsNullOrWhiteSpace(r.AccessUrl) && r.Online;
        }

        if (!IsCrsMode)
        {
            string? copyTarget = r.AccessUrl ?? HostResourceProtocol.FormatExplorerWebDavPath(r.WireGuardIpv4, r.Port);
            if (!string.IsNullOrWhiteSpace(copyTarget))
                menu.Items.Add(isSmbShare ? "Copy SMB Path" : "Copy WireGuard Link", null, (_, _) => CopyLinkWithFeedback(copyTarget));
        }

        menu.Show(anchor, location);
    }

    private void CopyLinkWithFeedback(string link)
    {
        try
        {
            Clipboard.SetText(link);
            footerNotice = "Copied: " + link;
            footerBar.Invalidate();
        }
        catch { }
    }

    private string? FormatLocalWireGuardLink(LocalWorkstationResource r)
    {
        if (r.SharedWith.Length == 0) return null;
        string path = r.Protocol switch
        {
            HostResourceProtocol.ProtocolSmb => !string.IsNullOrWhiteSpace(r.ShareName) ? r.ShareName : r.Target,
            HostResourceProtocol.ProtocolIpp => "/ipp/print",
            HostResourceProtocol.ProtocolHttp => HostResourceProtocol.ValidLocalWebTarget(r.Target, out var uri) && uri is not null ? uri.AbsolutePath : "/",
            _ => "/"
        };
        return HostResourceProtocol.FormatAccessUrl(hostStatus?.WireGuardIpv4, r.Protocol, r.Port, path);
    }

    private static string FormatLocalProtoLine(LocalWorkstationResource r)
    {
        if (r.Kind == HostResourceProtocol.KindWeb && HostResourceProtocol.ValidLocalWebTarget(r.Target, out var uri) && uri is not null)
        {
            string scheme = uri.Scheme.ToUpperInvariant();
            string wgSuffix = r.Port > 0 && r.Port != uri.Port ? $" → :{r.Port}" : "";
            return $"{scheme} · {uri.Port}{wgSuffix} · {uri.Host}";
        }
        return r.Protocol switch
        {
            HostResourceProtocol.ProtocolSmb when r.Native && r.ManagedSmb && !string.IsNullOrWhiteSpace(r.ShareName) =>
                $"SMB Bridge · \\\\{r.ShareName} · {r.AccessMode}",
            HostResourceProtocol.ProtocolSmb when r.Native => $"Windows Share · \\\\{r.Target}",
            HostResourceProtocol.ProtocolSmb => !string.IsNullOrWhiteSpace(r.ShareName)
                ? $"SMB · \\\\{r.ShareName} · {r.AccessMode}"
                : $"SMB · {r.AccessMode} · {r.Target}",
            HostResourceProtocol.ProtocolWebDav => $"WebDAV · {r.Port} · {r.AccessMode}",
            HostResourceProtocol.ProtocolIpp => $"IPP · {r.Port}",
            _ => $"{r.Protocol.ToUpperInvariant()} · {r.Port}"
        };
    }

    private static string FormatRemoteProtoLine(NestResourceDescriptor r) => r.Protocol switch
    {
        HostResourceProtocol.ProtocolSmb => r.ManagedSmb ? $"SMB · \\\\{r.Path}" : $"External SMB · \\\\{r.Path}",
        HostResourceProtocol.ProtocolWebDav => r.Port > 0 ? $"WebDAV · {r.Port} · {r.AccessMode}" : $"File Share · {r.AccessMode}",
        HostResourceProtocol.ProtocolIpp => r.Port > 0 ? $"IPP · {r.Port}" : "Printer · CRS Tunnel",
        HostResourceProtocol.ProtocolHttp => r.Port > 0 ? $"HTTP · {r.Port}" : "Web Page · CRS Tunnel",
        _ => r.Port > 0 ? $"{r.Protocol.ToUpperInvariant()} · {r.Port}" : r.Protocol.ToUpperInvariant()
    };

    private static AnuLanGlyph GlyphForKind(string kind) => kind switch
    {
        HostResourceProtocol.KindWeb => AnuLanGlyph.Globe,
        HostResourceProtocol.KindFileShare => AnuLanGlyph.Folder,
        HostResourceProtocol.KindPrinter => AnuLanGlyph.Printer,
        _ => AnuLanGlyph.Server
    };

    private static int KindSortOrder(string kind) => kind switch
    {
        HostResourceProtocol.KindWeb => 0,
        HostResourceProtocol.KindFileShare => 1,
        HostResourceProtocol.KindPrinter => 2,
        _ => 3
    };

    private static bool MatchesLocalQuery(LocalWorkstationResource r, string q)
    {
        if (string.IsNullOrEmpty(q)) return true;
        return r.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
            || r.Target.Contains(q, StringComparison.OrdinalIgnoreCase)
            || r.Protocol.Contains(q, StringComparison.OrdinalIgnoreCase)
            || r.Port.ToString().Contains(q, StringComparison.OrdinalIgnoreCase)
            || r.SharedWith.Any(u => u.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private static bool MatchesRemoteQuery(NestResourceDescriptor r, string q)
    {
        if (string.IsNullOrEmpty(q)) return true;
        return r.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
            || r.HostName.Contains(q, StringComparison.OrdinalIgnoreCase)
            || r.Protocol.Contains(q, StringComparison.OrdinalIgnoreCase)
            || r.Port.ToString().Contains(q, StringComparison.OrdinalIgnoreCase)
            || (r.AccessUrl?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (r.WireGuardIpv4?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);
    }

}
