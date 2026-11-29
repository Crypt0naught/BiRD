using System.Reflection;
using System.Text.Json;

namespace BetterRemoteDesktop;

internal static class BirdsEyeIndicatorSelfTest
{
    internal static void RunDesignChecks()
    {
        CheckWorkspaceActivity();
        var design = BirdsEyeDesign.Shared;
        using var panel = new BirdsEyePanel(_ => Task.FromResult<NestAdminMachine[]>([]), _ => Task.CompletedTask, _ => Task.CompletedTask);
        var grid = panel.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<DataGridView>().Single();
        Check(!panel.IsHandleCreated && grid.RowTemplate.Height == design.RowHeight &&
            grid.Columns[0].Width == design.Width("online") && grid.Columns[2].Width == design.Width("viewers") &&
            grid.Columns[3].Width == design.Width("activity") && grid.Columns[4].Width == design.Width("notice") && grid.Columns[5].Width == design.Width("local"),
            "hidden native panel consumes the same spacing and icon order as the cross-platform contract without opening a window");
        Check(panel.Font.Size == design.NameFontPoints &&
            panel.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<TextBox>().Single().PlaceholderText == design.Labels["search"],
            "native typography and search label use the shared design");
        using var source = typeof(BirdsEyeDesign).Assembly.GetManifestResourceStream("BiRD.BirdsEye.Design.json")!;
        using var document = JsonDocument.Parse(source);
        var theme = typeof(AppAppearance).GetField("dark", BindingFlags.NonPublic | BindingFlags.Static)!;
        bool previous = (bool)theme.GetValue(null)!;
        try
        {
            foreach (bool dark in new[] { false, true })
            {
                theme.SetValue(null, dark);
                var colors = document.RootElement.GetProperty("themes").GetProperty(dark ? "dark" : "light");
                var actual = new Dictionary<string, Color> { ["background"] = AppAppearance.Background, ["text"] = AppAppearance.Text,
                    ["muted"] = AppAppearance.Muted, ["selection"] = AppAppearance.Selection, ["online"] = AppAppearance.Online, ["border"] = AppAppearance.Border };
                Check(SystemInformation.HighContrast || actual.All(p => p.Value.ToArgb() == ColorTranslator.FromHtml(colors.GetProperty(p.Key).GetString()!).ToArgb()),
                    "native light and dark palettes match the Android design contract while respecting system high contrast");
            }
        }
        finally { theme.SetValue(null, previous); }
        Console.WriteLine("Shared Bird's Eye design checks passed without showing a window.");
    }
    private static void CheckWorkspaceActivity()
    {
        var actor = new ConnectedViewer("registered", "Registered worker", true, false, "codex");
        var at = DateTimeOffset.UtcNow;
        var tool = new NestRecentTrigger("codex-tool", at, actor, "mcp", "bird_inbox", Guid.NewGuid().ToString(), SessionName: "Release validation");
        Check(WorkspaceFeedPanel.LatestActivity([tool, tool with { MachineName = "Workstation" }]) is [{ MachineName: "Workstation" }],
            "workspace activity deduplicates observations while retaining machine names");
        Check(WorkspaceFeedPanel.LatestActivity([tool with { Id = "invalid" }, tool with { Source = "viewer" }]).Length == 0,
            "workspace activity excludes invalid and unscoped actions");
        Check(BirdsEyeRecentDetails.Format([tool]).Contains("Release validation") &&
            BirdsEyeRecentDetails.Format([tool with { SessionName = null }]).Contains("Session name unavailable"),
            "activity uses registered session names with an honest missing-name fallback");
    }

    internal static void Run(string output)
    {
        RunDesignChecks();
        var clock = new Clock();
        var model = new BirdsEyeIndicators(clock);
        var actor = new ConnectedViewer("cli", "CLI operator", false, false, "cli");
        var agent = actor with { ClientKind = "codex", AgentThread = Guid.NewGuid().ToString(), InteractionPlatform = "android" };
        var host = new NestAdminMachine("machine", "Workstation", true, true, false, null, clock.Now, true,
            [], new(agent, clock.Now, true, Transferring: true), HostVersion: "1.0.26+fixture", HostBuild: "1.0.26+full-fixture-build");
        Check(BirdsEyePanel.VersionCaption(host) == "v1.0.26" && BirdsEyePanel.VersionCaption(host with { Online = false }) == "Last 1.0.26",
            "version label distinguishes a connected host from the last reported offline version");
        Check(BirdsEyePanel.VersionCaption(host with { HostVersion = null }) == "Host version not reported",
            "missing host versions are explicit and never borrowed from the Viewer");
        model.Observe([host]);
        clock.Advance(TimeSpan.FromSeconds(1));
        model.Observe([host]);
        Check(model.Transferring(host) && model.TransferElapsed(host) == TimeSpan.FromSeconds(1), "inventory refresh retains the transfer animation phase");
        foreach (var ended in new[] { host with { Activity = host.Activity! with { Transferring = false } },
            host with { Activity = host.Activity! with { Connected = false } }, host with { Online = false } })
        {
            model.Observe([host]); model.Observe([ended]);
            Check(!model.Transferring(ended), "completed, disconnected or offline activity stops the transfer bar");
        }
        model.Observe([host]); clock.Advance(TimeSpan.FromSeconds(21));
        Check(!model.Transferring(host), "stalled inventory expires using the local monotonic clock");
        foreach (int skew in new[] { -4, 4 })
        {
            var shifted = host with { LastCheckIn = clock.Now.AddHours(skew) };
            model.Observe([shifted]);
            Check(model.Transferring(shifted), "different Viewer and Nest clock settings do not suppress valid reported activity");
        }
        model.Clear();
        var offline = host with { Online = false };
        model.Observe([offline]);
        Check(model.Notification(offline) is null, "initially offline hosts do not imply reconnection activity");
        model.Observe([host]); model.Observe([offline]);
        Check(model.Notification(offline)?.Kind == BirdNotificationKind.Reconnecting, "observed host disconnection produces a bounded lost-link notice");
        clock.Advance(TimeSpan.FromSeconds(31));
        Check(model.Notification(offline) is null, "lost-link notice expires into quiet offline state");
        model.Observe([host]);
        Check(model.Notification(host) is null, "host reconnection clears the lost-link notice");
        var review = host with { ReviewRequired = true };
        Check(model.Notification(review)?.Kind == BirdNotificationKind.Attention &&
            model.Notification(host with { Allowed = false })?.Kind == BirdNotificationKind.Attention, "certificate review and blocked access produce an attention bell");
        model.Failed(host.Id, "Could not open the selected connection.");
        Check(model.Notification(review)?.Kind == BirdNotificationKind.Failed, "failure takes priority over attention in the single notification slot");
        model.Succeeded(host.Id);
        Check(model.Notification(review)?.Kind == BirdNotificationKind.Attention, "successful retry clears only the local failure");
        model.Failed(host.Id, "Old failure"); model.Observe([]); model.Observe([host]);
        Check(model.Notification(host) is null, "removed machines discard retained local notifications");
        var older = JsonSerializer.SerializeToElement(host, Wire.Json).EnumerateObject()
            .Where(p => p.Name is not ("reviewRequired" or "hostVersion" or "hostBuild")).ToDictionary(p => p.Name, p => p.Value);
        Check(JsonSerializer.Deserialize<NestAdminMachine>(JsonSerializer.Serialize(older), Wire.Json) is { ReviewRequired: false, HostVersion: null, HostBuild: null },
            "older Nest inventories remain compatible and unreported versions remain unknown");

        var theme = typeof(AppAppearance).GetField("dark", BindingFlags.NonPublic | BindingFlags.Static)!;
        bool originalTheme = (bool)theme.GetValue(null)!;
        try { foreach (bool dark in new[] { false, true }) { theme.SetValue(null, dark); PanelChecks(dark); } }
        finally { theme.SetValue(null, originalTheme); }

        void PanelChecks(bool dark)
        {
            bool reduceMotion = false, fail = false, failRead = false;
            int connections = 0;
            int viewerDialogs = 0; string? viewerMachine = null;
            ViewerPresence? shownPresence = null; Func<ViewerPresence?>? refreshViewers = null;
            var inventory = new[]
            {
                host with { LastCheckIn = clock.Now, Controller = actor with { Name = "Human", ClientKind = null }, Viewers = [actor, agent] },
                host with { Id = "cli", Name = "HPclanker", Activity = new(actor, clock.Now, false), LastCheckIn = clock.Now },
                host with { Id = "attention", Name = "Laptop", Activity = null, ReviewRequired = true },
                host with { Id = "failure", Name = "CRS194-BUILDER", Activity = null },
                host with { Id = "reconnecting", Name = "LabHost desktop service", Activity = null },
                host with { Id = "quiet", Name = "Workstation-2", Activity = null },
            };
            inventory[0] = inventory[0] with { RecentActivityAt = clock.Now, RecentTriggers = Enumerable.Range(0, 12).Select(i => new NestRecentTrigger(i == 0 ? "codex-connected" : i == 1 ? "viewer-joined" : "host-online", clock.Now.AddMinutes(-i), i == 0 ? agent : actor)).ToArray() };
            var hostTool = new NestRecentTrigger("codex-tool", clock.Now, agent, "cli", "status", Guid.NewGuid().ToString());
            inventory[0] = inventory[0] with { RecentCodexTriggers = [hostTool] };
            using var form = new Form { ClientSize = new(340, 1200), Location = new(-20000, -20000),
                StartPosition = FormStartPosition.Manual, ShowInTaskbar = false };
            var panel = new BirdsEyePanel(_ => failRead ? Task.FromException<NestAdminMachine[]>(new IOException("Fixture offline")) : Task.FromResult(inventory),
                _ => { connections++; return fail ? Task.FromException(new IOException("Fixture connection refused")) : Task.CompletedTask; },
                _ => Task.CompletedTask, clock, () => !reduceMotion, configureRouting: _ => Task.CompletedTask, showViewers: (machine, presence, refresh) =>
                { viewerDialogs++; viewerMachine = machine; shownPresence = presence; refreshViewers = refresh; });
            form.Controls.Add(panel); form.Show(); Application.DoEvents(); Refresh();
            var layout = panel.Controls.OfType<TableLayoutPanel>().Single();
            var grid = layout.Controls.OfType<DataGridView>().Single();
            var design = BirdsEyeDesign.Shared;
            Check(grid.ScrollBars == ScrollBars.Vertical && Geometry().Name.Width > grid.ClientSize.Width / 2,
                "compact native rows reserve a full-width machine heading independently of indicator cells");
            Check(grid.Rows[0].Cells[1].Value?.ToString() == "Workstation\nv1.0.26" &&
                grid.Rows[0].Cells[1].ToolTipText.Contains("1.0.26+full-fixture-build") && grid.Rows[0].Cells[1].ToolTipText.Contains("Last check-in"),
                "actual shared panel exposes compact host version, full build and check-in without opening the desktop");
            var search = layout.Controls.OfType<TextBox>().Single();
            var feedButtons = layout.Controls.OfType<BirdsEyeHeader>().Single().Controls.OfType<Button>().ToArray();
            Check(!layout.Controls.OfType<SplitContainer>().Any() && feedButtons.Any(b => b.AccessibleName == "BirdBox") &&
                feedButtons.Any(b => b.AccessibleName == "Agentic Activity") && grid.Bottom <= search.Top,
                "global activity is replaced by feed icons and machine list retains sidebar space");
            var recorded = grid.Controls.OfType<BirdsEyeRecentDetails>().Single(details => details.Expander.AccessibleName == "Recent activity for " + inventory[0].Name);
            var statusInfo = grid.Controls.OfType<BirdsEyeStatusDetails>().Single(details => details.Expander.AccessibleName == "Status Info for " + inventory[0].Name);
            int expandedStatusHeight = grid.Rows[0].Height;
            statusInfo.Expander.PerformClick(); Refresh();
            Check(!statusInfo.Expanded && !statusInfo.Settings.Visible && grid.Rows[0].Height < expandedStatusHeight && !recorded.Expanded,
                "Status Info collapses its details and Settings independently of Recent activity");
            statusInfo.Expander.PerformClick(); Application.DoEvents();
            Check(statusInfo.Expanded && statusInfo.Settings.Visible && grid.Rows[0].Height == expandedStatusHeight,
                "expanding Status Info restores Settings and the original card height");
            int collapsedHeight = grid.Rows[0].Height; recorded.Expander.PerformClick(); Application.DoEvents();
            Check(recorded.Expanded && recorded.Expander.Visible && recorded.Expander.Bounds.Bottom < recorded.Height && grid.Rows[0].Height > collapsedHeight && recorded.HistoryText.Split(Environment.NewLine).Length == 20 &&
                recorded.HistoryText.Contains("Agentic connected") && recorded.HistoryText.Contains("Host came online") && connections == 0,
                "a separate expander under each machine shows its last ten recorded typed triggers in a bounded scrolling history without connecting");
            using (var historyImage = new Bitmap(panel.Width, panel.Height))
            { panel.DrawToBitmap(historyImage, panel.ClientRectangle); historyImage.Save(Path.Combine(output, "birdseye-history-" + (dark ? "dark" : "light") + ".png")); }
            grid.CurrentCell = grid.Rows[0].Cells[2]; recorded.Expander.Focus();
            var ordered = inventory; inventory = [inventory[1], inventory[0], .. inventory.Skip(2)]; Refresh();
            Check(ReferenceEquals(recorded, grid.Controls.OfType<BirdsEyeRecentDetails>().Single(details => details.Expander.AccessibleName == "Recent activity for " + ordered[0].Name)) &&
                recorded.Expanded && recorded.Expander.Focused && (grid.CurrentRow?.Tag as NestAdminMachine)?.Id == ordered[0].Id &&
                (grid.Rows[0].Tag as NestAdminMachine)?.Id == ordered[1].Id,
                "Nest order refresh retains the exact expanded details control, keyboard focus and selected machine");
            inventory = ordered; Refresh(); recorded.Expander.PerformClick();
            Check(!recorded.Expanded && connections == 0 && BirdsEyeRecentDetails.Format(null) == "No recorded activity",
                "collapsing history stays independent of desktop/control actions and missing history stays unknown");
            var animation = (System.Windows.Forms.Timer)typeof(BirdsEyePanel).GetField("animation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel)!;
            Click(0, 2);
            Check(viewerDialogs == 1 && viewerMachine == inventory[0].Name && shownPresence?.Count == 2 && connections == 0 &&
                grid.Rows[0].Cells[2] is DataGridViewButtonCell && grid.Rows[0].Cells[2].ToolTipText.Contains("Click to list"),
                "the accessible row eye button opens connected-viewer details without opening a desktop");
            grid.CurrentCell = grid.Rows[0].Cells[2];
            var space = new KeyEventArgs(Keys.Space);
            typeof(DataGridView).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(grid, [space]);
            Check(viewerDialogs == 2 && space.Handled && space.SuppressKeyPress && connections == 0,
                "Space activates viewer details without a desktop or input-control action");
            var original = inventory[0];
            inventory[0] = original with { Viewers = [actor], Controller = actor }; Refresh();
            var refreshedPresence = refreshViewers!();
            Check(refreshedPresence?.Count == 1 && refreshedPresence.Controller == actor && ReferenceEquals(refreshedPresence, refreshViewers()),
                "open viewer details follow refreshed inventory while retaining unchanged snapshots");
            search.Text = "HPclanker";
            Check(refreshViewers()?.Count == 1, "filtering the grid cannot redirect the details dialog to another machine");
            search.Text = "";
            inventory[0] = original with { Online = false }; Refresh();
            Activate(0, 2);
            Check(viewerDialogs == 3 && shownPresence is null && refreshViewers!() is null && connections == 0 &&
                Equals(grid.Rows[0].Cells[2].Value, "Unavailable"),
                "offline viewer details stay inspectable without presenting stale viewers as zero or connecting");
            inventory[0] = original; Refresh();
            Check(animation.Enabled && grid.Rows[0].Cells[1].ToolTipText.Contains("transferring files") &&
                grid.Rows[0].Cells[1].Style.ForeColor == AppAppearance.Online, "shared panel animates host transfers while retaining input ownership and tooltip");
            Check(grid.Rows[1].Cells[3].Value?.ToString() == "CLI activity" && grid.Rows[0].Cells[3].Value?.ToString() == "Active Agentic connection",
                "shared panel retains independent normal CLI and connected Codex badge states");
            search.Text = "HPclanker";
            Check(!animation.Enabled && grid.Rows.Count == 1, "filtering away transferring machines stops the animation timer");
            search.Text = "";
            Check(animation.Enabled, "clearing the filter resumes visible host transfer animation");
            panel.Hide(); Check(!animation.Enabled, "hidden panels stop animation");
            panel.Show(); Application.DoEvents(); Check(animation.Enabled, "visible panels refresh and resume active transfer animation");
            reduceMotion = true; Refresh(); Check(!animation.Enabled, "reduced motion uses a steady transfer bar without an animation timer");
            reduceMotion = false; Refresh();
            fail = true; Activate(3, 1);
            Check(grid.Rows[3].Cells[4].Value?.ToString()?.Contains("Fixture connection refused") == true, "failed connection opens become accessible notification details");
            int attempted = connections; Activate(3, 4);
            Check(connections == attempted, "notification activation shows details without making a connection");
            fail = false; Activate(3, 1);
            Check(grid.Rows[3].Cells[4].Value?.ToString() == "", "successful connection retry clears its failure icon");
            fail = true; Activate(3, 1);
            inventory[4] = inventory[4] with { Online = false }; Refresh();
            using (var image = new Bitmap(panel.Width, panel.Height))
            {
                panel.DrawToBitmap(image, panel.ClientRectangle);
                foreach (int row in new[] { 2, 3, 4 })
                {
                    var cell = Geometry().Notice;
                    cell.Offset(0, grid.GetRowDisplayRectangle(row, false).Top);
                    cell.Location = panel.PointToClient(grid.PointToScreen(cell.Location));
                    int ink = 0;
                    for (int y = cell.Top; y < Math.Min(image.Height, cell.Bottom); y++)
                    for (int x = cell.Left; x < Math.Min(image.Width, cell.Right); x++)
                    { var pixel = image.GetPixel(x, y); if (pixel.R > pixel.G + 10 && pixel.R > pixel.B + 10) ink++; }
                    Check(ink > 10 || SystemInformation.HighContrast, "attention, failure and lost-link icons paint visible ink in the actual panel");
                }
                image.Save(Path.Combine(output, "birdseye-indicators-" + (dark ? "dark" : "light") + ".png"));
            }
            foreach (int width in new[] { 180, 390, 1710 })
            {
                form.ClientSize = new(width, 800); Application.DoEvents(); Refresh();
                var geometry = Geometry();
                Check(geometry.Name.Width >= 90 && geometry.Name.Right <= grid.ClientSize.Width &&
                    new[] { geometry.Viewers, geometry.Activity, geometry.Notice, geometry.Local }.All(rect =>
                        rect.Left >= 0 && rect.Right <= grid.ClientSize.Width && rect.Bottom <= geometry.Height && !rect.IntersectsWith(geometry.Name)),
                    $"{width}px pane keeps the name and all indicators inside the row without overlap");
                Check(geometry.Compact == (width < 620) && !grid.Controls.OfType<HScrollBar>().Any(bar => bar.Visible),
                    $"{width}px pane adapts to its own width without horizontal scrolling");
                int before = viewerDialogs, beforeConnections = connections;
                Click(0, 2);
                Check(viewerDialogs == before + 1 && connections == beforeConnections,
                    $"{width}px actual eye hit target opens presence without connecting");
                bool settingsOpened = false;
                System.ComponentModel.CancelEventHandler inspectSettings = (_, e) => { settingsOpened = true; e.Cancel = true; };
                grid.ContextMenuStrip!.Opening += inspectSettings;
                statusInfo.Settings.PerformClick(); grid.ContextMenuStrip.Opening -= inspectSettings;
                Check(settingsOpened && connections == beforeConnections, $"{width}px settings target opens only its machine menu");
                Check(TextRenderer.MeasureText("LAN", panel.Font, Size.Empty, TextFormatFlags.NoPadding).Width <= geometry.Local.Width,
                    $"{width}px verified LAN label fits completely instead of becoming L…");
                using var narrow = new Bitmap(panel.Width, panel.Height);
                panel.DrawToBitmap(narrow, panel.ClientRectangle);
                for (int row = 0; row < 3; row++)
                {
                    var name = geometry.Name; name.Offset(panel.PointToClient(grid.PointToScreen(Point.Empty)));
                    name.Offset(0, grid.GetRowDisplayRectangle(row, false).Top);
                    int ink = 0; var background = narrow.GetPixel(Math.Max(0, name.Left), Math.Max(0, name.Top));
                    for (int y = Math.Max(0, name.Top); y < Math.Min(narrow.Height, name.Bottom); y++)
                    for (int x = Math.Max(0, name.Left); x < Math.Min(narrow.Width, name.Right); x++)
                        if (narrow.GetPixel(x, y).ToArgb() != background.ToArgb()) ink++;
                    Check(ink > 15, $"{width}px row {row + 1} paints its own name at its visible row position");
                }
                narrow.Save(Path.Combine(output, $"birdseye-{width}-" + (dark ? "dark" : "light") + ".png"));
            }
            failRead = true; Refresh();
            Check(!animation.Enabled && grid.Rows.Count == 0, "failed inventory refresh clears stale activity and stops animation");
            failRead = false; Refresh();
            inventory[0] = inventory[0] with { Activity = null }; Refresh();
            Check(!animation.Enabled, "transfer completion stops the panel timer");
            bool disposed = false; animation.Disposed += (_, _) => disposed = true;
            panel.Dispose(); Check(disposed, "panel disposal disposes the animation timer");

            BirdsEyeRowLayout Geometry() => (BirdsEyeRowLayout)typeof(BirdsEyePanel).GetProperty("RowLayout", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel)!;
            void Click(int row, int column)
            {
                var rect = Geometry().Cell(column); rect.Offset(0, grid.GetRowDisplayRectangle(row, false).Top);
                typeof(DataGridView).GetMethod("OnMouseClick", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(grid, [new MouseEventArgs(MouseButtons.Left, 1, rect.Left + rect.Width / 2, rect.Top + rect.Height / 2, 0)]);
            }
            void Refresh()
            {
                ((Task)typeof(BirdsEyePanel).GetMethod("RefreshMachines", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel, null)!).GetAwaiter().GetResult();
                // Synthetic authenticated probe observation: no target address is probed.
                var probes = (Dictionary<string, LocalHostStatus>)typeof(BirdsEyePanel).GetField("local", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel)!;
                probes[host.Id] = new("verified", "192.0.2.10", 12);
                typeof(BirdsEyePanel).GetMethod("Display", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel, null);
            }
            void Activate(int row, int column) => ((Task)typeof(BirdsEyePanel).GetMethod("Activate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(panel, [grid.Rows[row], column])!).GetAwaiter().GetResult();
        }
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Now.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal void Advance(TimeSpan value) => Now += value;
    }
    private static void Check(bool passed, string message)
    { if (!passed) throw new InvalidOperationException(message); Console.WriteLine("PASS " + message); }
}
