using System.Diagnostics;

namespace BetterRemoteDesktop.Client;

internal sealed class PackageDownloadWindow : Form
{
    private readonly DownloadBootstrap config;
    private readonly Label status = new() { AutoSize = true, MaximumSize = new(490, 0) };
    private readonly ProgressBar progress = new() { Width = 480, Style = ProgressBarStyle.Marquee };
    private readonly Button download = new() { Text = "Download", AutoSize = true };
    private readonly Button cancel = new() { Text = "Cancel", AutoSize = true };
    private readonly CancellationTokenSource stop = new();
    private bool running;
    private bool ViewerSetup => config.Package == "viewer";

    internal PackageDownloadWindow(DownloadBootstrap config)
    {
        this.config = config;
        Text = ViewerSetup ? "BiRD Viewer Setup" : "BiRD download"; Icon = AppBrand.WindowIcon; Font = new("Segoe UI", 10);
        BackColor = AppAppearance.Background; ForeColor = AppAppearance.Text;
        AutoScaleMode = AutoScaleMode.Dpi; AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        StartPosition = FormStartPosition.CenterScreen; MaximizeBox = false;
        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Fill, Padding = new(18) };
        layout.Controls.Add(new Label { Text = ViewerSetup ? $"Install BiRD Viewer from {new Uri(config.Origin).Host}" :
            $"Download {config.Package} from {new Uri(config.Origin).Host}", AutoSize = true });
        if (ViewerSetup) download.Text = "Install";
        status.Text = "Uses a verified local route when available, with automatic public fallback.";
        layout.Controls.Add(status); layout.Controls.Add(progress);
        var buttons = new FlowLayoutPanel { AutoSize = true }; buttons.Controls.AddRange([download, cancel]); layout.Controls.Add(buttons);
        Controls.Add(layout); AppAppearance.StyleButton(download, true); AppAppearance.StyleButton(cancel);
        progress.Visible = false;
        download.Click += async (_, _) => await Download();
        cancel.Click += (_, _) => { stop.Cancel(); if (!running) Close(); };
        FormClosing += (_, e) => { stop.Cancel(); if (running) e.Cancel = true; };
    }

    private async Task Download()
    {
        string target;
        string? setupFolder = null;
        if (ViewerSetup)
        {
            setupFolder = Path.Combine(Path.GetTempPath(), "BiRD-Viewer-" + Guid.NewGuid().ToString("N"));
            target = Path.Combine(setupFolder, config.FileName);
        }
        else
        {
            using var save = new SaveFileDialog { FileName = config.FileName, Filter = "BiRD package|*.*", OverwritePrompt = true };
            if (save.ShowDialog(this) != DialogResult.OK) return;
            target = save.FileName;
        }
        running = true; download.Enabled = false; progress.Visible = true;
        try
        {
            if (setupFolder is not null) Directory.CreateDirectory(setupFolder);
            long refreshed = 0;
            string route = await NestPackageDownload.Save(config, target, stop.Token, value =>
            {
                if (Stopwatch.GetElapsedTime(refreshed).TotalMilliseconds < 100 && value.Received < value.Total) return;
                refreshed = Stopwatch.GetTimestamp();
                progress.Style = ProgressBarStyle.Continuous; progress.Value = (int)(value.Received * 100 / value.Total);
                status.Text = $"{value.Route} · {value.Received / 1048576d:0.0} / {value.Total / 1048576d:0.0} MB";
            });
            progress.Value = 100;
            if (ViewerSetup)
            {
                status.Text = "Download verified. Installing BiRD Viewer…";
                cancel.Enabled = false;
                using var setup = BrdUpdate.Start(target, "--install", "--nest-origin", config.Origin);
                await setup.WaitForExitAsync();
                if (setup.ExitCode != 0) throw new IOException("Viewer Setup did not finish.");
                stop.Cancel();
            }
            else
            {
                status.Text = $"Saved and SHA-256 verified · {route}\n{target}";
                download.Text = "Download again"; cancel.Text = "Close";
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or OperationCanceledException or
            UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { status.Text = ex is OperationCanceledException ? "Download cancelled." : (ViewerSetup ? "Could not install: " : "Could not download: ") + ex.Message; }
        finally
        {
            if (setupFolder is not null)
                try { File.Delete(target); if (Directory.Exists(setupFolder)) Directory.Delete(setupFolder); }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
            running = false; cancel.Enabled = true; download.Enabled = !stop.IsCancellationRequested;
            if (stop.IsCancellationRequested) Close();
        }
    }

    protected override void Dispose(bool disposing) { if (disposing) { stop.Cancel(); stop.Dispose(); } base.Dispose(disposing); }
}
