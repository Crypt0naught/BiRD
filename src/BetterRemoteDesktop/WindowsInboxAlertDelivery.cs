using System.Diagnostics;
using System.Globalization;

namespace BetterRemoteDesktop;

internal sealed class WindowsInboxAlertDelivery(Guid thread, string chatName) : IInboxAlertDelivery
{
    internal static Task<IInboxAlertDelivery> Open(NestAgent agent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Environment.UserInteractive)
            throw new InvalidOperationException("Run Birdbox alerts in the signed-in Windows desktop session.");
        return Task.FromResult<IInboxAlertDelivery>(new WindowsInboxAlertDelivery(Guid.Parse(agent.Thread), agent.Name));
    }

    public async Task Notify(int newMessages, CancellationToken ct)
    {
        // Windows PowerShell provides the inbox WinRT projection for unpackaged desktop toasts.
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", PostNotification })
            start.ArgumentList.Add(argument);
        start.Environment["BRD_ALERT_THREAD"] = thread.ToString("D");
        start.Environment["BRD_ALERT_CHAT"] = chatName;
        start.Environment["BRD_ALERT_COUNT"] = newMessages.ToString(CultureInfo.InvariantCulture);

        using var process = Process.Start(start) ?? throw new IOException("The Windows Birdbox notification process could not start.");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct);
            await Task.WhenAll(output, error);
            if (process.ExitCode != 0 || output.Result.Trim() != "posted")
                throw new IOException("Windows did not accept the Birdbox notification. Check the installed BiRD shortcut and Windows notification settings.");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) { }
            }
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string PostNotification = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        $viewer = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\BiRD\brd-client.exe'
        $entry = Get-StartApps | Where-Object { $_.Name -eq 'BiRD' -and $_.AppID -eq $viewer } | Select-Object -First 1
        if (!$entry -or !(Test-Path -LiteralPath $viewer -PathType Leaf)) { throw 'The BiRD Viewer Start menu entry is missing.' }

        Add-Type -AssemblyName System.Runtime.WindowsRuntime
        $manager = [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType=WindowsRuntime]
        [Windows.UI.Notifications.ToastNotifier, Windows.UI.Notifications, ContentType=WindowsRuntime] | Out-Null
        [Windows.UI.Notifications.NotificationSetting, Windows.UI.Notifications, ContentType=WindowsRuntime] | Out-Null
        [Windows.UI.Notifications.ToastNotification, Windows.UI.Notifications, ContentType=WindowsRuntime] | Out-Null
        [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType=WindowsRuntime] | Out-Null
        $notifier = $manager::CreateToastNotifier($entry.AppID)
        $setting = [string]$notifier.Setting
        if ($setting -and $setting -ne 'Enabled') { throw 'Windows notifications for BiRD are disabled.' }

        $thread = [Guid]$env:BRD_ALERT_THREAD
        $count = [int]$env:BRD_ALERT_COUNT
        $content = New-Object Windows.Data.Xml.Dom.XmlDocument
        $content.LoadXml('<toast activationType="protocol"><visual><binding template="ToastGeneric"><text>New Birdbox mail</text><text></text><text></text></binding></visual></toast>')
        $content.DocumentElement.SetAttribute('launch', 'codex://threads/' + $thread.ToString('D'))
        $lines = $content.GetElementsByTagName('text')
        $lines.Item(1).InnerText = $env:BRD_ALERT_CHAT
        $lines.Item(2).InnerText = if ($count -eq 1) { '1 new message' } else { "$count new messages" }
        # Windows can leave Setting blank before it receives an app's first toast.
        if (!$setting) {
            $timestamp = [DateTimeOffset]::UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", [Globalization.CultureInfo]::InvariantCulture)
            $content.DocumentElement.SetAttribute('displayTimestamp', $timestamp)
        }
        $toast = [Windows.UI.Notifications.ToastNotification]::new($content)
        $toast.Tag = $thread.ToString('N')
        $toast.Group = 'birdbox'
        $notifier.Show($toast)
        if (!$setting) {
            [Windows.UI.Notifications.ToastNotificationHistory, Windows.UI.Notifications, ContentType=WindowsRuntime] | Out-Null
            $confirmed = $false
            for ($attempt = 0; $attempt -lt 10; $attempt++) {
                $confirmed = @($manager::History.GetHistory($entry.AppID) | Where-Object {
                    $_.Group -eq $toast.Group -and $_.Tag -eq $toast.Tag -and
                    $_.Content.DocumentElement.GetAttribute('displayTimestamp') -eq $timestamp
                }).Count -gt 0
                if ($confirmed) { break }
                Start-Sleep -Milliseconds 200
            }
            if (!$confirmed) { throw 'Windows did not record the initial BiRD notification.' }
        }
        Write-Output 'posted'
        """;
}
