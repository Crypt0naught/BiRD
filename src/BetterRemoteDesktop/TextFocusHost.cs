namespace BetterRemoteDesktop;

public sealed partial class Host
{
    private TypingCaretEvents? textFocusEvents;
    private TextFocusState ReadTextFocus(ControlLease.Session session)
    {
        Rectangle bounds = default;
        TypingCaret? caret = null;
        try
        {
            if (!synthetic)
            {
                Desktop.CheckInteractive();
                NativeClipboard.RequireNormalDesktop();
                textFocusEvents?.Demand(desktopGeneration);
                bounds = DisplayLayout.AllBounds(DisplayLayout.Read());
                caret = TypingCaretReader.Read(desktopGeneration);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or
            System.Runtime.InteropServices.ExternalException)
        {
            TypingCaretReader.Invalidate();
        }
        return session.TextFocus.Observe(caret, bounds, desktopGeneration);
    }
}
