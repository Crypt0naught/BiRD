using System.Diagnostics;

namespace BetterRemoteDesktop;

public sealed partial class Viewer
{
    readonly System.Windows.Forms.Timer toolbarAnimation = new() { Interval = 15 };
    double toolbarReveal, toolbarAnimationStart;
    long toolbarAnimationStarted;
    bool positioningToolbar;

    private void UpdateToolbarAppearance()
    {
        int Scale(int value) => LogicalToDeviceUnits(value);
        int imageSize = Scale(38);
        toolbar.SuspendLayout();
        try
        {
            toolbar.ImageScalingSize = new Size(imageSize, imageSize);
            toolbar.Padding = new Padding(Scale(IsFullScreen ? 6 : 4), Scale(2), Scale(IsFullScreen ? 6 : 4), Scale(2));
            foreach (var item in toolbar.Items.Cast<ToolStripItem>().Concat(sessionTools).Distinct())
            {
                if (item is not (ToolStripButton or ToolStripDropDownButton)) continue;
                if (item.Image is null && item != viewerCounter) continue;
                item.AutoSize = false;
                item.Padding = Padding.Empty;
                item.Margin = new Padding(0, 0, Scale(2), 0);
                if (item is ToolStripDropDownButton menu) menu.ShowDropDownArrow = false;
                int side = Scale(40);
                item.Size = new Size(side, side);
            }
            var previous = sendSecureAttention.Image;
            sendSecureAttention.Image = ViewerIcons.DrawSecureAttention(false, DeviceDpi);
            previous?.Dispose();
            toolbarTab.Size = new Size(Scale(68), Scale(20));
        }
        finally { toolbar.ResumeLayout(true); }
    }

    private void SetToolbarCollapsed(bool collapsed)
    {
        collapsed &= IsFullScreen;
        leftToolbar = 0;
        toolbar.Visible = !tabbed || IsFullScreen;
        toolbarTab.Visible = IsFullScreen;
        if (!IsFullScreen)
        {
            toolbarAnimation.Stop();
            toolbarReveal = 0;
            toolbarCollapsed = false;
        }
        else if (toolbarCollapsed != collapsed || toolbarReveal != (collapsed ? 0 : 1) && !toolbarAnimation.Enabled)
        {
            toolbarCollapsed = collapsed;
            toolbarAnimationStart = toolbarReveal;
            toolbarAnimationStarted = Stopwatch.GetTimestamp();
            if (SystemInformation.IsMenuAnimationEnabled) toolbarAnimation.Start();
            else toolbarReveal = collapsed ? 0 : 1;
        }
        PositionToolbar();
        if (IsFullScreen)
        {
            toolbar.BringToFront();
            toolbarTab.BringToFront();
        }
        if (collapsed) picture.Focus();
    }

    private void AnimateToolbar()
    {
        double progress = Math.Clamp(Stopwatch.GetElapsedTime(toolbarAnimationStarted).TotalMilliseconds / 180, 0, 1);
        double eased = 1 - Math.Pow(1 - progress, 3);
        toolbarReveal = toolbarAnimationStart + ((toolbarCollapsed ? 0 : 1) - toolbarAnimationStart) * eased;
        if (progress >= 1) toolbarAnimation.Stop();
        PositionToolbar();
    }

    private void PositionToolbar()
    {
        if (!IsFullScreen || positioningToolbar) return;
        positioningToolbar = true;
        try
        {
            var preferred = toolbar.GetPreferredSize(new Size(Math.Max(1, ClientSize.Width), 0));
            int width = Math.Min(ClientSize.Width, preferred.Width);
            int height = Math.Max(LogicalToDeviceUnits(44), preferred.Height);
            int top = (int)Math.Round(-height * (1 - toolbarReveal));
            var bounds = new Rectangle((ClientSize.Width - width) / 2, top, width, height);
            if (toolbar.Bounds != bounds) toolbar.Bounds = bounds;
            toolbarTab.Location = new Point(Math.Max(0, (ClientSize.Width - toolbarTab.Width) / 2), toolbar.Bottom);
        }
        finally { positioningToolbar = false; }
    }
}
