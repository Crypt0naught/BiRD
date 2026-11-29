using System.Reflection;

namespace BetterRemoteDesktop;

internal static class BirdsEyeHeaderDpiSelfTest
{
    internal static void Run(string output)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2); Application.EnableVisualStyles();
        Directory.CreateDirectory(output);
        var theme = typeof(AppAppearance).GetField("dark", BindingFlags.NonPublic | BindingFlags.Static)!;
        bool previous = (bool)theme.GetValue(null)!; theme.SetValue(null, true);
        try
        {
            using var gallery = new Bitmap(640, 620);
            using var graphics = Graphics.FromImage(gallery); graphics.Clear(AppAppearance.Background);
            int row = 0;
            foreach (int dpi in new[] { 96, 120, 144, 192 })
            {
                int Px(int value) => (value * dpi + 48) / 96;
                using var window = new Form { ClientSize = new(Px(275), Px(60)), StartPosition = FormStartPosition.Manual,
                    Location = new(-20000, -20000), ShowInTaskbar = false, AutoScaleMode = AutoScaleMode.None, BackColor = AppAppearance.Background };
                using var header = new BirdsEyeHeader("Bird's Eye") { Dock = DockStyle.Top };
                var title = header.Controls.OfType<Label>().Single();
                using var font = new Font("Segoe UI", 12 * dpi / 96f, FontStyle.Bold); title.Font = font;
                var buttons = header.Controls.OfType<BirdsEyeFeedButton>().ToArray();
                foreach (var button in buttons) button.TabStop = false;
                window.Controls.Add(header); window.Show(); Application.DoEvents();
                header.RescaleForDpi(dpi); Application.DoEvents();
                Verify();
                header.RescaleForDpi(192); header.RescaleForDpi(96); header.RescaleForDpi(dpi); Application.DoEvents();
                Check(buttons.All(b => b.ClientSize == new Size(Px(36), Px(36))), dpi + " DPI round trip returns to baseline-derived dimensions");
                var initial = buttons.Select(b => b.Bounds).ToArray();
                header.RescaleForDpi(dpi); header.RescaleForDpi(dpi); Application.DoEvents();
                Check(initial.SequenceEqual(buttons.Select(b => b.Bounds)), dpi + " repeated DPI layout does not compound dimensions");
                // Parent autoscaling can run before/after the DPI notification. The shared layout reapplies logical metrics.
                header.Scale(new SizeF(1.25f, 1.25f)); header.RescaleForDpi(dpi); header.PerformLayout(); Application.DoEvents();
                Verify();
                using (var preview = new Bitmap(header.Width, header.Height))
                {
                    header.DrawToBitmap(preview, new(Point.Empty, preview.Size)); preview.Save(Path.Combine(output, "header-" + dpi * 100 / 96 + ".png"));
                    using var labelFont = new Font("Segoe UI", 10);
                    using var brush = new SolidBrush(AppAppearance.Text);
                    graphics.DrawString($"{dpi * 100 / 96}% · {Px(36)}px buttons · {Px(12)}px gap", labelFont, brush, 12, row);
                    graphics.DrawImageUnscaled(preview, 12, row + 24);
                    row += Math.Max(114, preview.Height + 40);
                }
                window.ClientSize = new Size(253, Px(60)); header.PerformLayout(); Application.DoEvents();
                Check(buttons.All(b => header.ClientRectangle.Contains(b.Bounds)) && buttons[0].Right < buttons[1].Left,
                    dpi + " constrained screenshot-width header retains both complete separated buttons");
                using (var compact = new Bitmap(header.Width, header.Height))
                { header.DrawToBitmap(compact, new(Point.Empty, compact.Size)); compact.Save(Path.Combine(output, "header-constrained-" + dpi * 100 / 96 + ".png")); }
                int birdBoxOpens = 0, activityOpens = 0;
                header.BirdBoxRequested += (_, _) => birdBoxOpens++; header.CodexActivityRequested += (_, _) => activityOpens++;
                buttons[0].PerformClick(); buttons[1].PerformClick();
                Check(birdBoxOpens == 1 && activityOpens == 1, dpi + " shortcuts retain distinct named actions");
                void Verify()
                {
                    Check(buttons.Length == 2 && buttons[0].ClientSize == new Size(Px(36), Px(36)) && buttons[1].ClientSize == buttons[0].ClientSize,
                        dpi + " header resets exact logical square sizes");
                    Check(buttons[1].Left - buttons[0].Right == Px(12) && buttons[0].Left - title.Right == Px(12),
                        dpi + " title and shortcuts have explicit logical gaps");
                    Check(buttons.All(b => header.ClientRectangle.Contains(b.Bounds)), dpi + " shortcut bounds stay in the header viewport");
                }
            }
            gallery.Save(Path.Combine(output, "header-dpi-comparison.png"));
            foreach (var client in new[] { new Size(24, 24), new Size(28, 28), new Size(33, 33), new Size(36, 36), new Size(45, 45), new Size(54, 54), new Size(72, 72), new Size(28, 33), new Size(36, 33), new Size(33, 36) })
            {
                int edge = Math.Min(client.Width, client.Height);
                using var button = new BirdsEyeFeedButton(false) { Size = client, ForeColor = Color.Magenta, TabStop = false };
                using var bitmap = new Bitmap(client.Width, client.Height); button.DrawToBitmap(bitmap, new(Point.Empty, bitmap.Size));
                var ink = new List<Point>();
                for (int y = 0; y < client.Height; y++) for (int x = 0; x < client.Width; x++)
                { var pixel = bitmap.GetPixel(x, y); if (pixel.R > 150 && pixel.B > 150 && pixel.G < 100) ink.Add(new(x, y)); }
                Check(ink.Count > 10 && ink.All(p => p.X >= 3 && p.Y >= 3 && p.X < client.Width - 3 && p.Y < client.Height - 3), edge + "px actual face keeps full chat ink away from clipping edges");
                Check(button.Region is null || ink.All(p => button.Region.IsVisible(p)), edge + "px rounded native face contains all chat glyph ink");
                var bounds = BirdsEyeFeedButton.GlyphBounds(button.ClientSize);
                // The bottom tail and far right frame survive even in a 36px actual client at a higher parent scale.
                Check(ink.Any(p => p.Y >= bounds.Bottom - 2) && ink.Any(p => p.X >= bounds.Right - 2), edge + "px chat tail and right frame remain visible");
            }
            Console.WriteLine("Bird's Eye DPI layout and glyph rendering checks passed. Scale previews use the shared runtime logical-metrics path and native button rendering; no monitor settings were changed.");
        }
        finally { theme.SetValue(null, previous); }
    }
    private static void Check(bool ok, string label) { if (!ok) throw new Exception(label); Console.WriteLine("PASS " + label); }
}
