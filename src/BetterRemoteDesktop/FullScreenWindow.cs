namespace BetterRemoteDesktop;

public sealed class FullScreenWindow(Form window)
{
    private (FormWindowState State, Rectangle Bounds, FormBorderStyle Border)? windowed;
    public bool Active => windowed is not null;

    public void Set(bool enabled)
    {
        if (enabled == Active) return;
        window.SuspendLayout();
        try
        {
            if (enabled)
            {
                var display = Screen.FromControl(window);
                windowed = (window.WindowState,
                    window.WindowState == FormWindowState.Normal ? window.Bounds : window.RestoreBounds, window.FormBorderStyle);
                window.WindowState = FormWindowState.Normal;
                window.FormBorderStyle = FormBorderStyle.None;
                window.Bounds = display.Bounds;
            }
            else if (windowed is { } previous)
            {
                windowed = null;
                window.WindowState = FormWindowState.Normal;
                window.FormBorderStyle = previous.Border;
                window.Bounds = previous.Bounds;
                if (previous.State != FormWindowState.Normal) window.WindowState = previous.State;
            }
        }
        finally { window.ResumeLayout(true); }
    }
}
