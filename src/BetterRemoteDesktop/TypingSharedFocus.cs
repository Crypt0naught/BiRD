namespace BetterRemoteDesktop;

public sealed partial class Host
{
    // Assigned only by the in-process synthetic TLS test. No CLI/config switch
    // can enable this, and ordinary synthetic input remains disabled.
    private bool typingSharedFocusTest = false;
    // Called on the authenticated primary wire, under inputGate. This only
    // changes the existing shared FWZ target; it never opens media or capture.
    private object ApplyTypingFocus(Request request, ControlLease.Session session, Rectangle desktop)
    {
        if (request.Text is not ("on" or "off") || request.TypingFocusId is not { Length: 36 } scope ||
            !Guid.TryParseExact(scope, "D", out _))
            throw new ArgumentException("Typing focus requires on/off and a keyboard-opening UUID.");
        if (request.Text == "off")
        {
            bool applied = control.Owner == session && focus.ClearTyping(session, scope);
            return new { applied, operation = FocusVideo.TypingFocus, typingFocusId = scope };
        }
        if (control.Owner != session)
            throw new InvalidOperationException("Take control before focusing the shared typing region.");
        if (desktop.Width < FocusVideo.MinimumTypingCapture || desktop.Height < FocusVideo.MinimumTypingCapture)
            throw new ArgumentException("The desktop is too small for the shared video encoder.");
        Rectangle region = TypingManualStream.Region(request, desktop);
        pictureZoom.Clear();
        focus.SetTyping(session, scope, region);
        control.InputApplied(session);
        return new { applied = true, operation = FocusVideo.TypingFocus, typingFocusId = scope,
            region = new { x = region.X, y = region.Y, width = region.Width, height = region.Height } };
    }
}
