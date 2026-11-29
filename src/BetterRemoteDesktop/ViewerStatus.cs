using System.Text.Json;
using ToolbarIcon = BetterRemoteDesktop.ViewerIcons.Icon;

namespace BetterRemoteDesktop;

public sealed partial class Viewer
{
    private readonly ToolStripButton routeIndicator = new() { DisplayStyle = ToolStripItemDisplayStyle.Image,
        Overflow = ToolStripItemOverflow.Never, AccessibleName = "Network route · click to try another connection" };
    private readonly ToolStripButton speedIndicator = new()
    {
        DisplayStyle = ToolStripItemDisplayStyle.Image, Overflow = ToolStripItemOverflow.Never,
        AccessibleName = "Connection information"
    };
    private readonly ToolStripLabel chipIndicator = Indicator("Video hardware acceleration");
    private ToolbarIcon? routeIcon;
    private string routeLabel = "Connecting…";
    private int speedLevel = -1;
    private bool? chipActive;
    public Image? RouteImage => routeIndicator.Image;
    public Image? HardwareImage => chipIndicator.Image;
    public string MachineName => name;
    public string SavedDirectAddress => $"{(connection.Host.Contains(':') ? "[" + connection.Host + "]" : connection.Host)}:{connection.Port}";
    public string RouteDescription => routeNotice is { Length: > 0 } ? routeLabel + " · " + routeNotice : routeLabel;
    public string HardwareDescription => chipIndicator.ToolTipText ?? "";
    public bool CanUpdateHost => controlGranted && inputs is not null;
    public bool HostConnectionReady => inputs is not null;
    public bool CanRequestHostUpdateControl => inputs is not null && supportsControl && !controlGranted && !controlCommandPending;

    public void RequestHostUpdateControl()
    {
        if (!CanRequestHostUpdateControl) return;
        // Use the normal handoff and fresh account proof. Never displace an owner.
        QueueControl(new Request(ControlLease.RequestTransfer));
    }

    public async Task RequestHostUpdate(CancellationToken ct)
    {
        if (!CanUpdateHost || inputs is not { } queue) throw new InvalidOperationException("Take control before updating this host.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = deadline.Token.Register(() => completion.TrySetCanceled(deadline.Token));
        if (!queue.Writer.TryWrite(new InputWork(new Request(BrdHostAbout.UpdateOperation), 0, Completion: completion)))
            throw new InvalidOperationException("The input connection is busy. Try again.");
        await completion.Task.WaitAsync(deadline.Token);
    }

    public static async Task RestartHost(Connection endpoint,
        Func<NestControlChallenge, CancellationToken, Task<NestControlProof?>>? proveControl, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await using var remote = await Remote.Open(endpoint, deadline.Token);
        if (!remote.SupportsHostRestart)
            throw new InvalidOperationException("Update this host to 1.0.85.17 or later to support remote host restart.");
        NestControlProof? proof = remote.ControlChallenge is { } challenge && proveControl is not null
            ? await proveControl(challenge, deadline.Token) : null;
        await remote.Call(new Request(BrdHostAbout.RestartOperation, ControlProof: proof), deadline.Token);
    }

    public async Task<BrdHostAbout?> ReadHostAbout(CancellationToken ct)
    {
        if (inputs is null) return null;
        var endpoint = HostAboutConnection;
        await using var remote = await Remote.Open(endpoint, ct);
        try
        {
            var info = (await remote.Call(new Request(BrdHostAbout.Operation), ct)).Deserialize<BrdHostAbout>(Wire.Json);
            return info is { Version.Length: > 0 and <= 160, Updates: not null } && !info.Version.Any(char.IsControl) ? info : null;
        }
        catch (InvalidOperationException ex) when (ex.Message == "Unknown operation.") { return null; }
    }

    private Connection HostAboutConnection => RelayUrl is { } relay
        ? SessionConnection with { Route = "cloud", Cloud = SessionConnection.Cloud.Where(item => item.Url == relay).ToArray() }
        : SessionConnection.Cloud.Length > 0
            ? SessionConnection
            : SessionConnection with { Route = "direct" };

    private void InitializeVideoIndicators()
    {
        InitializeRouteMenu();
        AppAppearance.ThemeChanged += RefreshIndicatorColors;
        Disposed += (_, _) => AppAppearance.ThemeChanged -= RefreshIndicatorColors;
        speedIndicator.Click += (_, _) =>
        {
            using var dialog = new ConnectionInformationDialog(name, ReadConnectionInformation, () => HostConnectionReady, CheckConnectionClocks);
            dialog.ShowDialog(this);
        };
    }

    private void RefreshIndicatorColors(object? sender, EventArgs e)
    {
        if (routeIcon is { } route) ReplaceIcon(routeIndicator, ViewerIcons.Draw(route));
        ReplaceIcon(speedIndicator, ViewerIcons.Draw(ToolbarIcon.Speed, speedLevel));
        ReplaceIcon(chipIndicator, ViewerIcons.Draw(ToolbarIcon.Chip, active: chipActive == true));
        SessionIndicatorsChanged?.Invoke(this, EventArgs.Empty);
    }

    private static ToolStripLabel Indicator(string name) => new()
    {
        DisplayStyle = ToolStripItemDisplayStyle.Image, Overflow = ToolStripItemOverflow.Never, AccessibleName = name
    };

    private void SetNetworkStatus(ToolbarIcon icon, string label)
    {
        bool changed = routeIcon != icon || routeLabel != label;
        if (routeIcon != icon) { ReplaceIcon(routeIndicator, ViewerIcons.Draw(icon)); routeIcon = icon; }
        routeLabel = label;
        routeIndicator.ToolTipText = routeIndicator.AccessibleName = RouteDescription + " · Click to try Direct or Cloud for this session.";
        if (changed) SessionIndicatorsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateVideoIndicators(VideoFormat format, VideoBackend decoder, double? fps, double kbps, int bitrate)
    {
        videoStatistics = new(format, decoder, fps, kbps, bitrate, System.Diagnostics.Stopwatch.GetTimestamp());
        int level = bitrate > 0 ? (int)Math.Round(4 * Math.Clamp(kbps * 1000 / bitrate, 0, 1)) : 0;
        string delivery = fps is { } rate ? $"Displayed video  {rate:F0} FPS\nReceived video  {kbps:F0} kb/s" : "Measuring video delivery…";
        string codecs = $"Encoder  {format.Encoder?.ToString() ?? "Unreported by host"}\nDecoder  {decoder}";
        SetSpeed(level, $"{format.CodecLabel}  {format.Width}×{format.Height}\n{delivery}\nEncoder target  {bitrate / 1000} kb/s\n{codecs}");
        SetChip(format.Encoder?.Hardware == true || decoder.Hardware, codecs);
    }

    private void ResetVideoIndicators()
    {
        videoStatistics = null;
        SetSpeed(0, "Waiting for video statistics.");
        SetChip(false, "Waiting for video codec details.");
    }

    private void SetSpeed(int level, string tip)
    {
        if (speedLevel != level) { ReplaceIcon(speedIndicator, ViewerIcons.Draw(ToolbarIcon.Speed, level)); speedLevel = level; }
        speedIndicator.ToolTipText = tip + "\nClick for live connection information.";
    }

    private void SetChip(bool active, string tip)
    {
        bool changed = chipActive != active || chipIndicator.ToolTipText != tip;
        if (chipActive != active) { ReplaceIcon(chipIndicator, ViewerIcons.Draw(ToolbarIcon.Chip, active: active)); chipActive = active; }
        chipIndicator.ToolTipText = chipIndicator.AccessibleName = tip;
        if (changed) SessionIndicatorsChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void ReplaceIcon(ToolStripItem indicator, Bitmap image)
    {
        var old = indicator.Image;
        indicator.Image = image;
        old?.Dispose();
    }
}
