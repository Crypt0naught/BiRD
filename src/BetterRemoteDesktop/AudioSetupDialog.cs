using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BetterRemoteDesktop;

internal static class AudioSetupDialog
{
    internal static void Show(IWin32Window owner)
    {
        using var dialog = new Form { Text = "Host audio setup", StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, BackColor = AppAppearance.Background, ForeColor = AppAppearance.Text };
        var layout = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(12) };
        var output = new Label { AutoSize = true, MaximumSize = new Size(500, 0) };
        var help = new Label { AutoSize = true, MaximumSize = new Size(500, 0), Margin = new Padding(3, 8, 3, 8),
            Text = "BiRD selects VB-CABLE or Steam Streaming Speakers when a viewer takes control. To add a playback output without hardware, install VB-CABLE by VB-Audio on the host and restart Windows. VB-CABLE is donationware." };
        var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        var sound = new Button { Text = "Windows Sound settings", AutoSize = true };
        var download = new Button { Text = "Get VB-CABLE…", AutoSize = true };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.OK };
        foreach (var button in new[] { sound, download, close }) AppAppearance.StyleButton(button);
        sound.Click += (_, _) => Open("ms-settings:sound");
        download.Click += (_, _) => Open("https://vb-audio.com/Cable/");
        dialog.Activated += (_, _) =>
        {
            try
            {
                var playback = WindowsAudio.DefaultPlayback();
                output.Text = playback.Available ? "Windows playback output · " + (playback.Name ?? "Default device") : "Windows has no active playback output.";
            }
            catch (ExternalException) { output.Text = "Windows could not report a playback output. Check Sound settings."; }
        };
        dialog.CancelButton = close;
        actions.Controls.AddRange([sound, download, close]);
        layout.Controls.AddRange([output, help, actions]);
        dialog.Controls.Add(layout);
        dialog.ShowDialog(owner);

        void Open(string location)
        {
            try { using var process = Process.Start(new ProcessStartInfo(location) { UseShellExecute = true }); }
            catch (Win32Exception ex) { MessageBox.Show(dialog, ex.Message, "Host audio setup", MessageBoxButtons.OK, MessageBoxIcon.Information); }
        }
    }
}
