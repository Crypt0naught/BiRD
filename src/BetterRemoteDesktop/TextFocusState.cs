using System.Diagnostics;

namespace BetterRemoteDesktop;

// All rectangles are physical host desktop pixels, including negative origins.
// No field contents, HWNDs, screenshots, or clipboard values cross this wire.
internal sealed record TextFocusState(int Version, string Session, long Sequence, long DesktopGeneration,
    bool FocusedEditable, bool CaretValid, TypingCaretBounds Desktop, TypingCaretBounds? Caret, string Source,
    int ValidForMs = 750)
{
    public bool VerifiedEditableCaret => FocusedEditable && CaretValid;
}

internal sealed class TextFocusReporter
{
    private readonly string session = Guid.NewGuid().ToString("N");
    private long sequence;
    internal TextFocusState Observe(TypingCaret? caret, Rectangle desktop, long generation)
    {
        int remaining = caret is { ObservedAt: > 0 } ? Math.Clamp(500 - (int)Stopwatch.GetElapsedTime(caret.ObservedAt).TotalMilliseconds, 0, 500) : 500;
        bool valid = remaining > 0 && desktop.Width >= 16 && desktop.Height >= 16 && caret is { Bounds.Width: >= 1 and <= 256,
            Bounds.Height: >= 2 and <= 256 } && desktop.Contains(caret.Bounds) && caret.Field.IntersectsWith(caret.Bounds);
        bool focusedEditable = valid && caret is { Editable: true } && (caret.Source == "win32" || caret.EditabilityVerified);
        return new(1, session, ++sequence, generation, focusedEditable, valid,
            new(desktop.X, desktop.Y, desktop.Width, desktop.Height), valid ?
            new(caret!.Bounds.X, caret.Bounds.Y, caret.Bounds.Width, caret.Bounds.Height) : null,
            valid ? caret!.Source : "unavailable", valid ? remaining : 0);
    }
}
