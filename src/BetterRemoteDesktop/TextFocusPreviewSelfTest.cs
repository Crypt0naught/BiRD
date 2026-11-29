namespace BetterRemoteDesktop;

internal static class TextFocusPreviewSelfTest
{
    internal static async Task Run()
    {
        using var bitmap = new Bitmap(800, 240);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.White);
            using var font = new Font("Segoe UI", 18);
            graphics.DrawString("Focused editable text", font, Brushes.Black, 320, 72);
        }
        using var output = new MemoryStream();
        Desktop.WriteJpeg(bitmap, output, 90);
        var frame = new Frame(Convert.ToBase64String(output.ToArray()), 800, 240, 800, 240, -1000, 100, 1, 1);
        var focus = new TextFocusState(1, "fixture", 1, 1, true, true, new(-1000, 100, 800, 240),
            new(-600, 180, 2, 18), "win32", 500);
        var preview = new TextFocusPreview();
        var cropped = preview.Crop(frame, focus, focus with { Sequence = 2 }, TimeSpan.FromMilliseconds(20), 960);
        AgentSelfTest.Check(cropped.Frame is { Width: 960, SourceWidth: < 800 } && cropped.Fallback is null,
            "focused preview magnifies a verified caret from the existing capture");
        var image = cropped.Frame!;
        var geometry = DesktopImageGeometry.From(image);
        int x = (focus.Caret!.X - image.OriginX) * image.Width / image.SourceWidth;
        int y = (focus.Caret.Y - image.OriginY) * image.Height / image.SourceHeight;
        var mapped = geometry.Map(x, y);
        AgentSelfTest.Check(Math.Abs(mapped.X - focus.Caret.X) <= 1 && Math.Abs(mapped.Y - focus.Caret.Y) <= 1,
            "focused JPEG coordinates map back to a negative-origin host desktop");
        var typed = focus with { Caret = focus.Caret with { X = -599 }, Sequence = 3 };
        var stable = preview.Crop(frame, typed, typed, TimeSpan.Zero, 960).Frame!;
        AgentSelfTest.Check(stable.OriginX == image.OriginX && stable.OriginY == image.OriginY,
            "typing inside the visible row preserves the focused preview position");
        var moved = typed with { Caret = typed.Caret with { X = -230 }, Sequence = 4 };
        var tracked = preview.Crop(frame, moved, moved, TimeSpan.Zero, 960).Frame!;
        AgentSelfTest.Check(tracked.OriginX > stable.OriginX &&
            new Rectangle(tracked.OriginX, tracked.OriginY, tracked.SourceWidth, tracked.SourceHeight)
                .Contains(new Rectangle(moved.Caret.X, moved.Caret.Y, moved.Caret.Width, moved.Caret.Height)),
            "focused preview follows the caret when it reaches the visible edge");
        foreach (var rejected in new[] {
            focus with { FocusedEditable = false },
            focus with { CaretValid = false },
            focus with { DesktopGeneration = 2 },
            focus with { Caret = focus.Caret with { X = -1200 } },
            focus with { ValidForMs = 0 } })
            AgentSelfTest.Check(preview.Crop(frame, focus, rejected, TimeSpan.Zero, 960).Frame is null,
                "unverified, changed or unavailable caret geometry selects the normal-preview fallback");
        AgentSelfTest.Check(preview.Crop(frame, focus, focus, TimeSpan.FromSeconds(1), 960).Frame is null,
            "expired caret samples cannot crop a later image");
        int samples = 0;
        var delayed = await preview.Capture(960, async token =>
        {
            if (++samples == 1) return focus with { ValidForMs = 100 };
            await Task.Delay(150, token);
            return focus with { Sequence = 2 };
        }, _ => Task.FromResult<Frame?>(frame), CancellationToken.None);
        AgentSelfTest.Check(delayed.Frame is not null,
            "waiting for the confirming sample does not expire a capture taken while the first sample was fresh");
    }
}
