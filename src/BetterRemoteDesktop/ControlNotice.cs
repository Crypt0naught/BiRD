using System.ComponentModel;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

internal sealed class ControlNotice : Form
{
    private readonly bool top;
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    internal ControlNotice(string message = "Remotely Controlled", bool top = false)
    {
        this.top = top;
        Text = message;
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Color.FromArgb(24, 28, 35);
        Opacity = 0.78;
        var label = new Label { Text = message, AutoSize = true, ForeColor = Color.White, Padding = new Padding(10, 5, 10, 5) };
        Controls.Add(label);
        ClientSize = label.GetPreferredSize(Size.Empty);
    }

    internal void ShowAtScreenCorner(Action<string>? log)
    {
        if (Screen.PrimaryScreen is not { } screen) return;
        var area = screen.WorkingArea;
        int margin = LogicalToDeviceUnits(8);
        var position = new Point(area.Right - Width - margin, top ? area.Top + margin : area.Bottom - Height - margin);
        if (Location != position) Location = position;
        if (Visible) return;
        Show();
        const uint noSize = 0x0001, noMove = 0x0002, noActivate = 0x0010;
        if (!SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, noSize | noMove | noActivate))
            log?.Invoke("Could not keep the control notice above other windows: " + new Win32Exception().Message);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            const int transparent = 0x20, toolWindow = 0x80, noActivate = 0x08000000;
            var parameters = base.CreateParams;
            parameters.ExStyle |= transparent | toolWindow | noActivate;
            return parameters;
        }
    }

    internal static Task Run(Func<bool> hasController, CancellationToken stop, Action<string>? log)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var context = new ApplicationContext();
                using var notice = new ControlNotice();
                using var timer = new System.Windows.Forms.Timer { Interval = 250 };
                bool wasControlled = false;
                DateTime hideAfterUtc = DateTime.MinValue;
                timer.Tick += (_, _) =>
                {
                    if (stop.IsCancellationRequested) { context.ExitThread(); return; }
                    bool active = hasController() && Screen.PrimaryScreen is not null;
                    if (!active)
                    {
                        wasControlled = false;
                        hideAfterUtc = DateTime.MinValue;
                        if (notice.Visible) notice.Hide();
                        return;
                    }
                    DateTime nowUtc = DateTime.UtcNow;
                    if (!wasControlled)
                    {
                        wasControlled = true;
                        hideAfterUtc = nowUtc + TimeSpan.FromSeconds(5);
                    }
                    if (nowUtc >= hideAfterUtc)
                    {
                        if (notice.Visible) notice.Hide();
                        return;
                    }
                    notice.ShowAtScreenCorner(log);
                };
                timer.Start();
                Application.Run(context);
            }
            catch (Exception ex) { log?.Invoke("Control notice: " + ex.Message); }
            finally { closed.TrySetResult(); }
        }) { IsBackground = true, Name = "BRD control notice" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return closed.Task;
    }
}
