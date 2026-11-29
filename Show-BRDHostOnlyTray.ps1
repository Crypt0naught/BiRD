#Requires -Version 5.1
param([Parameter(Mandatory)][int]$Supervisor)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms,System.Drawing
[Windows.Forms.Application]::EnableVisualStyles()
$registry = 'HKLM:\SYSTEM\CurrentControlSet\Services\BetterRemoteDesktop'
$serviceHost = Join-Path $env:ProgramFiles 'BetterRemoteDesktop Service\Host\brd.exe'
$serviceTrayExe = Join-Path $env:ProgramFiles 'BetterRemoteDesktop Tray\brd-client.exe'
$userViewerExe = Join-Path $env:LOCALAPPDATA 'Programs\BiRD\brd-client.exe'
function Test-FileSafe([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return $false }
    try { return [bool](Test-Path -LiteralPath $Path -PathType Leaf -ErrorAction SilentlyContinue) }
    catch { return $false }
}
function Get-ResourcesLauncher {
    foreach ($candidate in @($serviceTrayExe, $userViewerExe, (Get-CodexSetupRuntime), $serviceHost)) {
        if ($candidate -and (Test-FileSafe $candidate)) { return $candidate }
    }
    return $null
}
$icon = New-Object Drawing.Icon (Join-Path $PSScriptRoot 'BiRD.ico')
$tray = New-Object Windows.Forms.NotifyIcon
$menu = New-Object Windows.Forms.ContextMenuStrip
$resources = $menu.Items.Add('Resources...')
$presentation = $menu.Items.Add('Enable Presentation...')
$presentationCopy = $menu.Items.Add('Copy Presentation URL')
$presentationCopy.Available = $false
$presentationDisable = $menu.Items.Add('Disable Presentation')
$presentationDisable.Available = $false
$server = $menu.Items.Add('Server')
$seed = $menu.Items.Add('View BiRD SEED')
$tray.Icon = $icon
$tray.Text = 'BiRD Host Only'
$tray.ContextMenuStrip = $menu
$userSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$trayScope = "Local\BetterRemoteDesktop.$userSid.Tray"
$trayWindowEventName = "$trayScope.Window"
$trayOwnerMutex = New-Object Threading.Mutex $false, "$trayScope.Owner"
$script:trayOwned = $false
function Update-TrayLease {
    $hasWindow = $false
    try {
        $existing = [Threading.EventWaitHandle]::OpenExisting($trayWindowEventName)
        $existing.Dispose()
        $hasWindow = $true
    } catch { $hasWindow = $false }
    $wantVisible = !$hasWindow
    if ($wantVisible -eq $script:trayOwned) { return }
    if ($wantVisible) {
        try {
            if (!$trayOwnerMutex.WaitOne(0)) { return }
        } catch [Threading.AbandonedMutexException] { }
        $script:trayOwned = $true
        $tray.Visible = $true
    } else {
        $tray.Visible = $false
        $script:trayOwned = $false
        try { $trayOwnerMutex.ReleaseMutex() } catch { }
    }
}
Update-TrayLease
$trayActivity = $null
try {
    Add-Type -Path (Join-Path $PSScriptRoot 'TrayActivityDisplay.cs') -ReferencedAssemblies System.Windows.Forms.dll,System.Drawing.dll
    $trayActivity = New-Object BetterRemoteDesktop.TrayActivityDisplay $tray
} catch {
    Write-Verbose "BiRD tray activity display is unavailable: $($_.Exception.Message)"
}
$script:window = $null
$script:codexSetupProcess = $null
$script:codexSetupKey = $null

function Get-CodexSetupRuntime {
    $pointer = Join-Path $PSScriptRoot 'CodexRuntime.txt'
    if (!(Test-Path -LiteralPath $pointer -PathType Leaf)) { return }
    $version = [IO.File]::ReadAllText($pointer)
    if ($version -cnotmatch '^[a-f0-9]{64}$') { return }
    $exe = Join-Path $PSScriptRoot "CodexRuntime\$version\brd.exe"
    if (Test-Path -LiteralPath $exe -PathType Leaf) { $exe }
}

function Start-CodexSetup([string]$exe, [bool]$automatic) {
    $launch = [Diagnostics.ProcessStartInfo]::new($exe)
    $launch.Arguments = if ($automatic) { '--host-only-codex-setup --automatic' } else { '--host-only-codex-setup' }
    $launch.UseShellExecute = $false
    $launch.CreateNoWindow = $true
    $script:codexSetupProcess = [Diagnostics.Process]::Start($launch)
    $script:codexSetupAutomatic = $automatic
}

function Update-CodexSetup($info) {
    $exe = Get-CodexSetupRuntime
    if ($script:codexSetupProcess -and $script:codexSetupProcess.HasExited) {
        $code = $script:codexSetupProcess.ExitCode
        $script:codexSetupProcess.Dispose()
        $script:codexSetupProcess = $null
        if ($script:codexSetupAutomatic) {
            $message = switch ($code) {
                3 { 'Choose Set up BiRD for Codex from this tray menu to sign in to Nest.' }
                4 { 'Choose Set up BiRD for Codex from this tray menu to see what needs attention.' }
                10 { 'BiRD is ready. Restart Codex, then review the BiRD Call hook in Settings > Hooks.' }
            }
            if ($message) { $tray.ShowBalloonTip(4000,'BiRD for Codex',$message,[Windows.Forms.ToolTipIcon]::Info) }
        }
    }
    $ready = $exe -and $info.HostEnrollment -eq 'Enrolled' -and $info.NestMachine -match '^[a-fA-F0-9]{32}$'
    if (!$ready -or $script:codexSetupProcess) { return }
    $key = "$exe|$($info.NestMachine)"
    if ($key -ceq $script:codexSetupKey) { return }
    $script:codexSetupKey = $key
    try { Start-CodexSetup $exe $true }
    catch { Write-Verbose 'The automatic Codex setup could not be started.' }
}

function Get-HostInfo {
    Get-ItemProperty -LiteralPath $registry -ErrorAction SilentlyContinue
}
function Copy-Handoff {
    try {
        $info = Get-HostInfo
        if (!$info.NestRelay) { throw 'The service is preparing its Nest enrollment. Try again shortly.' }
        $handoff = & (Join-Path $PSScriptRoot 'Get-BRDCodexHandoff.ps1') -Worker -NestUrl $info.NestRelay
        [Windows.Forms.Clipboard]::SetText(($handoff -join [Environment]::NewLine))
        $tray.ShowBalloonTip(3000,'BiRD Host Only','The Codex Nest handoff was copied.',[Windows.Forms.ToolTipIcon]::Info)
    } catch {
        [void][Windows.Forms.MessageBox]::Show($_.Exception.Message,'Copy Codex Nest handoff')
    }
}
function Show-Server {
    if ($script:window) { $script:window.Activate(); return }
    $script:window = New-Object Windows.Forms.Form
    $window = $script:window
    $window.Text = 'BiRD Host Only'
    $window.ClientSize = New-Object Drawing.Size 560,320
    $window.MinimumSize = New-Object Drawing.Size 510,300
    $window.StartPosition = 'CenterScreen'
    $window.Font = New-Object Drawing.Font 'Segoe UI',10
    $window.Icon = $icon
    $pages = New-Object Windows.Forms.TabControl
    $pages.Dock = 'Fill'
    $page = New-Object Windows.Forms.TabPage 'Server'
    $page.Padding = New-Object Windows.Forms.Padding 15
    $header = New-Object Windows.Forms.Label
    $header.Dock = 'Top'
    $header.Height = 30
    $header.Text = 'Windows host service (read only)'
    $details = New-Object Windows.Forms.TextBox
    $details.Multiline = $true
    $details.ReadOnly = $true
    $details.Dock = 'Fill'
    $details.ScrollBars = 'Vertical'
    $button = New-Object Windows.Forms.Button
    $button.Text = 'Copy Codex Nest handoff'
    $button.Dock = 'Bottom'
    $button.Height = 36
    $button.Add_Click({ Copy-Handoff })
    $page.Controls.Add($details)
    $page.Controls.Add($button)
    $page.Controls.Add($header)
    [void]$pages.TabPages.Add($page)
    $window.Controls.Add($pages)
    $window.Add_FormClosed({ $script:window = $null })
    $window.Tag = $details
    Update-Status
    $window.Show()
}
function Update-Status {
    try {
        Update-TrayLease
        $info = Get-HostInfo
        if ($trayActivity) { $trayActivity.Update([BetterRemoteDesktop.TrayActivityDisplay]::ReadServiceActivity(), $script:trayOwned) }
        $resources.Enabled = [bool](Get-ResourcesLauncher)
        $seed.Enabled = $info.HostEnrollment -eq 'Enrolled'
        try { Update-CodexSetup $info }
        catch { Write-Verbose 'The Codex setup status could not be read.' }
        if (!$script:window) { return }
        $details = $script:window.Tag
        $service = Get-Service -Name BetterRemoteDesktop -ErrorAction SilentlyContinue
        $status = if ($service) { $service.Status.ToString() } else { 'Unavailable' }
        $sharing = if ($info.ShareFiles -eq 1) { 'Enabled' } else { 'Disabled' }
        $lines = @("Computer  $env:COMPUTERNAME", "Service  $status", "Host version  $($info.HostVersion)",
            "Nest relay  $($info.NestRelay)", "Enrollment  $($info.HostEnrollment)", "File sharing  $sharing")
        if ($info.HostApprovalCode) { $lines += "Approval code  $($info.HostApprovalCode)" }
        $text = $lines -join [Environment]::NewLine
        if ($details.Text -ne $text) { $details.Text = $text }
    } catch {
        Write-Verbose "BiRD Host Only tray status refresh skipped: $($_.Exception.Message)"
    }
}
function Open-ResourcesPanel {
    try {
        $launcher = Get-ResourcesLauncher
        if (!$launcher) { throw 'No user-accessible BiRD Resources executable was found on this workstation.' }
        Start-Process -FilePath $launcher -ArgumentList "--resources-panel --supervisor $Supervisor"
    } catch {
        [void][Windows.Forms.MessageBox]::Show($_.Exception.Message,'BiRD Resources')
    }
}
function Open-ViewerOrServer {
    if (Test-FileSafe $userViewerExe) {
        try { Start-Process -FilePath $userViewerExe; return }
        catch { }
    }
    Show-Server
}
$script:lastPresentationStatus = $null
$script:presentationDialog = $null
function Invoke-PresentationPipe([hashtable]$Payload, [int]$TimeoutMs = 500) {
    $sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
    $pipeName = "BiRD.LocalPresentation.$sessionId"
    $pipe = New-Object System.IO.Pipes.NamedPipeClientStream '.', $pipeName, ([System.IO.Pipes.PipeDirection]::InOut)
    try {
        $pipe.Connect($TimeoutMs)
        $utf8 = New-Object System.Text.UTF8Encoding $false
        $writer = New-Object System.IO.StreamWriter $pipe, $utf8, 1024, $true
        $writer.AutoFlush = $true
        $reader = New-Object System.IO.StreamReader $pipe, ([Text.Encoding]::UTF8), $false, 1024, $true
        try {
            $writer.WriteLine(($Payload | ConvertTo-Json -Compress))
            $line = $reader.ReadLine()
            if ([string]::IsNullOrWhiteSpace($line)) { return $null }
            return ($line | ConvertFrom-Json)
        } finally {
            $writer.Dispose()
            $reader.Dispose()
        }
    } finally {
        $pipe.Dispose()
    }
}
function Refresh-PresentationMenu {
    try {
        $resp = Invoke-PresentationPipe @{ op = 'status' } 350
        if (!$resp -or !$resp.ok -or !$resp.data) {
            $script:lastPresentationStatus = $null
            $presentation.Available = $false; $presentationCopy.Available = $false; $presentationDisable.Available = $false
            return
        }
        $st = $resp.data
        $script:lastPresentationStatus = $st
        $presentation.Available = $true
        if ($st.enabled) {
            $v = [int]$st.viewers
            $presentation.Text = if ($v -eq 1) { 'Presentation (1 browser viewer)...' } elseif ($v -gt 1) { "Presentation ($v browser viewers)..." } else { 'Presentation active...' }
            $presentationCopy.Available = $true
            $presentationCopy.Text = if ($st.requirePin) { 'Copy Presentation URL & PIN' } else { 'Copy Presentation URL' }
            $presentationDisable.Available = $true
        } else {
            $presentation.Text = 'Enable Presentation...'
            $presentationCopy.Available = $false
            $presentationDisable.Available = $false
        }
    } catch {
        $script:lastPresentationStatus = $null
        $presentation.Available = $false; $presentationCopy.Available = $false; $presentationDisable.Available = $false
    }
}
$script:presUi = $null
function Apply-PresentationDialogState($st) {
    $ui = $script:presUi
    if (!$ui -or !$ui.Dlg -or $ui.Dlg.IsDisposed) { return }
    $ui.State = $st
    $script:lastPresentationStatus = $st
    if ($st.enabled) {
        $ui.TitleLbl.Text = 'Presentation is Live (View Only)'
        $ui.SubLbl.Text = 'Share this LAN link for view-only browser access. Audio starts muted with an Unmute option.'
        $ui.PinChk.Visible = $false; $ui.PinTxt.Visible = $false
        $ui.UrlTxt.Visible = $true; $ui.UrlTxt.Text = [string]$st.url
        $hasPin = [bool]($st.requirePin -and $st.pin)
        $ui.PinDisp.Visible = $hasPin; $ui.PinDisp.Text = if ($hasPin) { "Browser PIN:  $($st.pin)" } else { '' }
        $v = [int]$st.viewers
        $ui.ViewerLbl.Visible = $true
        $ui.ViewerLbl.Text = if ($v -eq 1) { '1 browser viewer connected' } else { "$v browser viewers connected" }
        if ([string]::IsNullOrEmpty($ui.NoteLbl.Text)) { $ui.NoteLbl.Text = 'Closing this window keeps Presentation running until you disable it.' }
        $ui.PrimaryBtn.Text = 'Disable Presentation'
        $ui.PrimaryBtn.BackColor = [Drawing.Color]::FromArgb(185, 28, 28)
        $ui.CopyBtn.Visible = $true
    } else {
        $ui.TitleLbl.Text = 'Enable LAN Presentation'
        $ui.SubLbl.Text = 'Creates a temporary local-network URL so anyone on your LAN can watch this screen in a browser (View Only).'
        $ui.PinChk.Visible = $true; $ui.PinTxt.Visible = $true
        $ui.UrlTxt.Visible = $false; $ui.PinDisp.Visible = $false; $ui.ViewerLbl.Visible = $false
        $ui.NoteLbl.Text = 'Stays active until you click Disable Presentation or restart the host.'
        $ui.PrimaryBtn.Text = 'Enable Presentation'
        $ui.PrimaryBtn.BackColor = [Drawing.Color]::FromArgb(2, 132, 199)
        $ui.CopyBtn.Visible = $false
    }
}
function Show-PresentationDialog {
    if ($script:presentationDialog -and !$script:presentationDialog.IsDisposed) {
        $script:presentationDialog.Activate()
        return
    }
    try {
        $resp = Invoke-PresentationPipe @{ op = 'status' } 600
        if (!$resp -or !$resp.ok -or !$resp.data) { throw 'The local BiRD host is not currently running.' }
    } catch {
        [void][Windows.Forms.MessageBox]::Show($_.Exception.Message, 'BiRD Presentation')
        return
    }
    $dlg = New-Object Windows.Forms.Form
    $script:presentationDialog = $dlg
    $dlg.Text = 'BiRD Presentation'
    $dlg.Icon = $icon
    $dlg.FormBorderStyle = 'FixedDialog'
    $dlg.MaximizeBox = $false
    $dlg.MinimizeBox = $false
    $dlg.StartPosition = 'CenterScreen'
    $dlg.BackColor = [Drawing.Color]::FromArgb(14, 26, 40)
    $dlg.ForeColor = [Drawing.Color]::FromArgb(236, 244, 252)
    $dlg.ClientSize = New-Object Drawing.Size 428, 252

    $titleLbl = New-Object Windows.Forms.Label
    $titleLbl.AutoSize = $true
    $titleLbl.Font = New-Object Drawing.Font 'Segoe UI', 12, ([Drawing.FontStyle]::Bold)
    $titleLbl.ForeColor = [Drawing.Color]::FromArgb(236, 244, 252)
    $titleLbl.Location = New-Object Drawing.Point 22, 18

    $subLbl = New-Object Windows.Forms.Label
    $subLbl.AutoSize = $false
    $subLbl.Size = New-Object Drawing.Size 384, 36
    $subLbl.Font = New-Object Drawing.Font 'Segoe UI', 9
    $subLbl.ForeColor = [Drawing.Color]::FromArgb(154, 180, 206)
    $subLbl.Location = New-Object Drawing.Point 22, 46

    $pinChk = New-Object Windows.Forms.CheckBox
    $pinChk.Text = 'Require 4-digit PIN in browser'
    $pinChk.AutoSize = $true
    $pinChk.ForeColor = [Drawing.Color]::FromArgb(226, 238, 250)
    $pinChk.Location = New-Object Drawing.Point 22, 92

    $pinTxt = New-Object Windows.Forms.TextBox
    $pinTxt.MaxLength = 4
    $pinTxt.Width = 86
    $pinTxt.TextAlign = 'Center'
    $pinTxt.Font = New-Object Drawing.Font 'Consolas', 13, ([Drawing.FontStyle]::Bold)
    $pinTxt.BackColor = [Drawing.Color]::FromArgb(10, 20, 32)
    $pinTxt.ForeColor = [Drawing.Color]::FromArgb(236, 244, 252)
    $pinTxt.BorderStyle = 'FixedSingle'
    $pinTxt.Location = New-Object Drawing.Point 250, 88
    $rng = New-Object System.Security.Cryptography.RNGCryptoServiceProvider
    $rb = New-Object byte[] 4
    $rng.GetBytes($rb)
    $rng.Dispose()
    $pinTxt.Text = (([BitConverter]::ToUInt32($rb, 0) % 10000).ToString('D4'))
    $pinTxt.Enabled = $false

    $urlTxt = New-Object Windows.Forms.TextBox
    $urlTxt.ReadOnly = $true
    $urlTxt.Width = 380
    $urlTxt.Font = New-Object Drawing.Font 'Consolas', 10
    $urlTxt.BackColor = [Drawing.Color]::FromArgb(10, 20, 32)
    $urlTxt.ForeColor = [Drawing.Color]::FromArgb(125, 211, 252)
    $urlTxt.BorderStyle = 'FixedSingle'
    $urlTxt.Location = New-Object Drawing.Point 22, 92

    $pinDisp = New-Object Windows.Forms.Label
    $pinDisp.AutoSize = $true
    $pinDisp.Font = New-Object Drawing.Font 'Consolas', 11, ([Drawing.FontStyle]::Bold)
    $pinDisp.ForeColor = [Drawing.Color]::FromArgb(250, 204, 21)
    $pinDisp.Location = New-Object Drawing.Point 22, 126

    $viewerLbl = New-Object Windows.Forms.Label
    $viewerLbl.AutoSize = $true
    $viewerLbl.Font = New-Object Drawing.Font 'Segoe UI', 9, ([Drawing.FontStyle]::Bold)
    $viewerLbl.ForeColor = [Drawing.Color]::FromArgb(74, 222, 128)
    $viewerLbl.Location = New-Object Drawing.Point 22, 152

    $noteLbl = New-Object Windows.Forms.Label
    $noteLbl.AutoSize = $true
    $noteLbl.Font = New-Object Drawing.Font 'Segoe UI', 8.5
    $noteLbl.ForeColor = [Drawing.Color]::FromArgb(148, 163, 184)
    $noteLbl.Location = New-Object Drawing.Point 22, 174

    $primaryBtn = New-Object Windows.Forms.Button
    $primaryBtn.Size = New-Object Drawing.Size 154, 34
    $primaryBtn.FlatStyle = 'Flat'
    $primaryBtn.FlatAppearance.BorderSize = 0
    $primaryBtn.ForeColor = [Drawing.Color]::White
    $primaryBtn.Font = New-Object Drawing.Font 'Segoe UI', 9.5, ([Drawing.FontStyle]::Bold)
    $primaryBtn.Location = New-Object Drawing.Point 22, 202

    $copyBtn = New-Object Windows.Forms.Button
    $copyBtn.Text = 'Copy Link'
    $copyBtn.Size = New-Object Drawing.Size 110, 34
    $copyBtn.FlatStyle = 'Flat'
    $copyBtn.FlatAppearance.BorderColor = [Drawing.Color]::FromArgb(56, 86, 118)
    $copyBtn.BackColor = [Drawing.Color]::FromArgb(28, 46, 66)
    $copyBtn.ForeColor = [Drawing.Color]::FromArgb(236, 244, 252)
    $copyBtn.Font = New-Object Drawing.Font 'Segoe UI', 9.5, ([Drawing.FontStyle]::Bold)
    $copyBtn.Location = New-Object Drawing.Point 186, 202

    $closeBtn = New-Object Windows.Forms.Button
    $closeBtn.Text = 'Close'
    $closeBtn.Size = New-Object Drawing.Size 88, 34
    $closeBtn.FlatStyle = 'Flat'
    $closeBtn.FlatAppearance.BorderColor = [Drawing.Color]::FromArgb(44, 64, 86)
    $closeBtn.BackColor = [Drawing.Color]::FromArgb(22, 34, 48)
    $closeBtn.ForeColor = [Drawing.Color]::FromArgb(200, 216, 232)
    $closeBtn.Font = New-Object Drawing.Font 'Segoe UI', 9.5
    $closeBtn.Location = New-Object Drawing.Point 318, 202

    $dlgTimer = New-Object Windows.Forms.Timer
    $dlgTimer.Interval = 1500

    $script:presUi = @{
        Dlg = $dlg; TitleLbl = $titleLbl; SubLbl = $subLbl; PinChk = $pinChk; PinTxt = $pinTxt
        UrlTxt = $urlTxt; PinDisp = $pinDisp; ViewerLbl = $viewerLbl; NoteLbl = $noteLbl
        PrimaryBtn = $primaryBtn; CopyBtn = $copyBtn; CloseBtn = $closeBtn; Timer = $dlgTimer
        State = $resp.data
    }

    $pinChk.Add_CheckedChanged({
        $ui = $script:presUi
        if ($ui -and $ui.PinTxt) { $ui.PinTxt.Enabled = $ui.PinChk.Checked }
    })
    $primaryBtn.Add_Click({
        $ui = $script:presUi
        if (!$ui) { return }
        try {
            $cur = $ui.State
            if ($cur -and $cur.enabled) {
                $r = Invoke-PresentationPipe @{ op = 'disable' } 2500
                if (!$r -or !$r.ok) { throw ($r.error) }
                $ui.NoteLbl.Text = ''
                Apply-PresentationDialogState $r.data
            } else {
                $reqPin = [bool]$ui.PinChk.Checked
                $pVal = if ($reqPin) { $ui.PinTxt.Text.Trim() } else { $null }
                if ($reqPin -and $pVal -notmatch '^\d{4}$') {
                    [void][Windows.Forms.MessageBox]::Show($ui.Dlg, 'Enter a 4-digit numeric PIN.', 'BiRD Presentation')
                    $ui.PinTxt.Focus(); return
                }
                $r = Invoke-PresentationPipe @{ op = 'enable'; requirePin = $reqPin; pin = $pVal } 2500
                if (!$r -or !$r.ok) { throw ($r.error) }
                Apply-PresentationDialogState $r.data
                $clip = if ($r.data.requirePin -and $r.data.pin) { "$($r.data.url) (PIN: $($r.data.pin))" } else { [string]$r.data.url }
                try { [Windows.Forms.Clipboard]::SetText($clip) } catch { }
                $ui.NoteLbl.Text = 'Link copied to clipboard. Anyone on your local network can view.'
            }
            Refresh-PresentationMenu
        } catch {
            [void][Windows.Forms.MessageBox]::Show($ui.Dlg, $_.Exception.Message, 'BiRD Presentation')
        }
    })
    $copyBtn.Add_Click({
        $ui = $script:presUi
        if (!$ui) { return }
        $cur = $ui.State
        if ($cur -and $cur.enabled -and $cur.url) {
            $clip = if ($cur.requirePin -and $cur.pin) { "$($cur.url) (PIN: $($cur.pin))" } else { [string]$cur.url }
            try { [Windows.Forms.Clipboard]::SetText($clip); $ui.NoteLbl.Text = 'Copied presentation link to clipboard.' } catch { }
        }
    })
    $closeBtn.Add_Click({
        $ui = $script:presUi
        if ($ui -and $ui.Dlg) { $ui.Dlg.Close() }
    })
    $dlgTimer.Add_Tick({
        try {
            $r = Invoke-PresentationPipe @{ op = 'status' } 350
            if ($r -and $r.ok -and $r.data) { Apply-PresentationDialogState $r.data }
        } catch { }
    })
    $dlg.Add_FormClosed({
        $ui = $script:presUi
        if ($ui -and $ui.Timer) { $ui.Timer.Stop(); $ui.Timer.Dispose() }
        $script:presUi = $null
        $script:presentationDialog = $null
    })

    $dlg.Controls.AddRange(@($titleLbl, $subLbl, $pinChk, $pinTxt, $urlTxt, $pinDisp, $viewerLbl, $noteLbl, $primaryBtn, $copyBtn, $closeBtn))
    Apply-PresentationDialogState $resp.data
    $dlgTimer.Start()
    $dlg.Show()
}
$menu.Add_Opening({ Refresh-PresentationMenu })
$presentation.Add_Click({ Show-PresentationDialog })
$presentationCopy.Add_Click({
    try {
        Refresh-PresentationMenu
        $st = $script:lastPresentationStatus
        if ($st -and $st.enabled -and $st.url) {
            $clip = if ($st.requirePin -and $st.pin) { "$($st.url) (PIN: $($st.pin))" } else { [string]$st.url }
            [Windows.Forms.Clipboard]::SetText($clip)
        }
    } catch { }
})
$presentationDisable.Add_Click({
    try {
        [void](Invoke-PresentationPipe @{ op = 'disable' } 2500)
        Refresh-PresentationMenu
    } catch {
        [void][Windows.Forms.MessageBox]::Show($_.Exception.Message, 'BiRD Presentation')
    }
})
$resources.Add_Click({ Open-ResourcesPanel })
$server.Add_Click({ Show-Server })
$seed.Add_Click({
    try {
        Start-Process -FilePath $serviceHost -ArgumentList '--service-codex-seed' -Verb RunAs
    } catch {
        [void][Windows.Forms.MessageBox]::Show($_.Exception.Message,'View BiRD SEED')
    }
})
function Start-ResourcesRuntimeBackground {
    try {
        $launcher = Get-ResourcesLauncher
        if (!$launcher) { return }
        Start-Process -FilePath $launcher -ArgumentList "--resources-panel --hidden --supervisor $Supervisor" -WindowStyle Hidden
    } catch { }
}
$clickTimer = New-Object Windows.Forms.Timer
$clickTimer.Interval = [Math]::Min(600, [Math]::Max(250, [Windows.Forms.SystemInformation]::DoubleClickTime))
$script:lastDoubleClickTicks = [int64]0
$clickTimer.Add_Tick({
    $clickTimer.Stop()
    Open-ResourcesPanel
})
$tray.Add_MouseClick({
    param($s, $e)
    if ($e.Button -eq [Windows.Forms.MouseButtons]::Left) {
        if (([Environment]::TickCount - $script:lastDoubleClickTicks) -ge 0 -and ([Environment]::TickCount - $script:lastDoubleClickTicks) -lt ($clickTimer.Interval + 150)) { return }
        $clickTimer.Stop()
        $clickTimer.Start()
    }
})
$tray.Add_MouseDoubleClick({
    param($s, $e)
    if ($e.Button -eq [Windows.Forms.MouseButtons]::Left) {
        $script:lastDoubleClickTicks = [Environment]::TickCount
        $clickTimer.Stop()
        Open-ViewerOrServer
    }
})
$timer = New-Object Windows.Forms.Timer
$timer.Interval = 1000
$timer.Add_Tick({
    if (!(Get-Process -Id $Supervisor -ErrorAction SilentlyContinue)) { [Windows.Forms.Application]::ExitThread(); return }
    Update-Status
})
try {
    Update-Status
    Start-ResourcesRuntimeBackground
    $timer.Start()
    [Windows.Forms.Application]::Run()
} finally {
    $clickTimer.Dispose()
    $timer.Dispose()
    if ($script:window) { $script:window.Dispose() }
    if ($script:presentationDialog) { $script:presentationDialog.Dispose() }
    if ($trayActivity) { $trayActivity.Dispose() }
    if ($script:codexSetupProcess) { $script:codexSetupProcess.Dispose() }
    $tray.Visible = $false
    if ($script:trayOwned) {
        $script:trayOwned = $false
        try { $trayOwnerMutex.ReleaseMutex() } catch { }
    }
    $trayOwnerMutex.Dispose()
    $tray.Dispose()
    $menu.Dispose()
    $icon.Dispose()
}
