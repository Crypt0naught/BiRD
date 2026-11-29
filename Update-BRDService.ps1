#Requires -RunAsAdministrator
[CmdletBinding()]
param([long]$Sequence, [int]$Supervisor, [switch]$HostPayloadOnly,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]{2,31}$')][string]$AudioDiagnosticsAccount,
    [string]$AudioDiagnosticsHostId)

$ErrorActionPreference = 'Stop'
$service = 'BetterRemoteDesktop'
$programFiles = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
$root = Join-Path $programFiles 'BetterRemoteDesktop Service'
$trayRoot = Join-Path $programFiles 'BetterRemoteDesktop Tray'
$hostTrayRoot = Join-Path $programFiles 'BetterRemoteDesktop Host Tray'
$hostDirectory = Join-Path $root 'Host'
$hostExe = Join-Path $hostDirectory 'brd.exe'
$trayExe = Join-Path $trayRoot 'brd-client.exe'
$state = Join-Path $root 'State'
$hostOnly = Test-Path -LiteralPath (Join-Path $state 'host-only.json') -PathType Leaf
$sourceHost = Join-Path $PSScriptRoot 'Host'
$sourceTray = Join-Path $PSScriptRoot 'Tray\brd-client.exe'
$sourceHostTray = Join-Path $PSScriptRoot 'HostTray'
$updateTray = !$HostPayloadOnly -and (Test-Path -LiteralPath $sourceTray -PathType Leaf)
$updateHostTray = $hostOnly -and (Test-Path -LiteralPath $hostTrayRoot -PathType Container) -and (Test-Path -LiteralPath (Join-Path $sourceHostTray 'Show-BRDHostOnlyTray.ps1') -PathType Leaf)
$nonce = [Guid]::NewGuid().ToString('N')
$newHost = Join-Path $root "Host.stage-$nonce"
$oldHost = Join-Path $root "Host.update-backup-$nonce"
$newTray = Join-Path $trayRoot "brd-client.stage-$nonce.exe"
$oldTray = Join-Path $trayRoot "brd-client.update-backup-$nonce.exe"
$lock = $null
$stopping = $movedHost = $movedTray = $newHostInstalled = $newTrayInstalled = $startingNew = $badRelease = $false

function Check-Directory([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force
    if (!$item.PSIsContainer -or $item.FullName -ine $Path -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected BiRD directory $Path"
    }
}

function Wait-Service([string]$Status) {
    (Get-Service -Name $service).WaitForStatus([System.ServiceProcess.ServiceControllerStatus]$Status,[TimeSpan]::FromSeconds(30))
}

function Wait-ProcessExit([int]$Id, [int]$Timeout) {
    if (!$Id) { return }
    try {
        Wait-Process -Id $Id -Timeout $Timeout -ErrorAction Stop
    } catch {
        # A process that exited before Wait-Process resolved its ID is already stopped.
        if ($_.FullyQualifiedErrorId -notlike 'NoProcessFoundForGivenId,*') { throw }
    }
}

function Stop-And-Wait {
    if ((Get-Service -Name $service).Status -eq 'Stopped') { return }
    $processId = (Get-CimInstance Win32_Service -Filter "Name='$service'").ProcessId
    Stop-Service -Name $service
    Wait-Service Stopped
    Wait-ProcessExit -Id $processId -Timeout 12
}

function Wait-Tray {
    foreach ($process in Get-CimInstance Win32_Process -Filter "Name='brd-client.exe'" -ErrorAction SilentlyContinue) {
        if ($process.ExecutablePath -ieq $trayExe -and $process.CommandLine -match '\s--(service-(tray|audio)|resources-panel)(\s|$)') {
            try { Wait-ProcessExit -Id $process.ProcessId -Timeout 6 }
            catch {
                try { Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue } catch {}
            }
        }
    }
}

function Repair-PrivateDirectoryAcl([string]$Path) {
    if (!(Test-Path -LiteralPath $Path -PathType Container)) { return }
    Check-Directory $Path
    $allowed = @('S-1-5-18', 'S-1-5-32-544')
    $adminSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $acl = Get-Acl -LiteralPath $Path
    $owner = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    $rules = $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])
    $bad = ($owner -notin $allowed) -or (!$acl.AreAccessRulesProtected) -or (@($rules | Where-Object { $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -notin $allowed }).Count -gt 0)
    if ($bad) {
        $hardened = [Security.AccessControl.DirectorySecurity]::new()
        $hardened.SetAccessRuleProtection($true, $false)
        $hardened.SetOwner($adminSid)
        foreach ($sid in $allowed) {
            $hardened.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
                [Security.Principal.SecurityIdentifier]::new($sid), 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
        }
        Set-Acl -LiteralPath $Path -AclObject $hardened
    }
    foreach ($child in (Get-ChildItem -LiteralPath $Path -Recurse -Force)) {
        if (($child.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Unexpected reparse point inside private directory: $($child.FullName)"
        }
        $childAcl = Get-Acl -LiteralPath $child.FullName
        $explicit = @($childAcl.GetAccessRules($true, $false, [Security.Principal.SecurityIdentifier]))
        $childOwner = $childAcl.GetOwner([Security.Principal.SecurityIdentifier]).Value
        if ($childAcl.AreAccessRulesProtected -or ($childOwner -notin $allowed) -or ($explicit.Count -gt 0)) {
            $childAcl.SetAccessRuleProtection($false, $false)
            foreach ($r in $explicit) { [void]$childAcl.RemoveAccessRuleSpecific($r) }
            $childAcl.SetOwner($adminSid)
            Set-Acl -LiteralPath $child.FullName -AclObject $childAcl
        }
    }
}

function Wait-HostProcesses {
    $prefix = $hostDirectory.TrimEnd('\') + '\'
    $deadline = [DateTime]::UtcNow.AddSeconds(8)
    do {
        $lingering = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {
            $_.ExecutablePath -and $_.ExecutablePath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)
        })
        if ($lingering.Count -eq 0) { return }
        Start-Sleep -Milliseconds 300
    } while ([DateTime]::UtcNow -lt $deadline)
    foreach ($p in $lingering) {
        try { Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue } catch {}
    }
    Start-Sleep -Milliseconds 500
}

function Move-PathWithRetry([string]$Source, [string]$Destination, [bool]$IsDirectory) {
    for ($attempt = 1; $attempt -le 12; $attempt++) {
        try {
            if ($IsDirectory) { [IO.Directory]::Move($Source, $Destination) }
            else { [IO.File]::Move($Source, $Destination) }
            return
        } catch {
            if ($attempt -ge 12) { throw }
            Start-Sleep -Milliseconds 500
        }
    }
}

function Wait-Ready {
    Wait-Service Running
    if ($hostOnly -and !(Test-Path -LiteralPath (Join-Path $state 'cloud.json') -PathType Leaf)) { return }
    if ([BrdUpdateConsole]::WTSGetActiveConsoleSessionId() -in @(0,[uint32]::MaxValue)) { return }
    $until = [DateTime]::UtcNow.AddSeconds(45)
    do {
        if ([BrdUpdateConsole]::Ready($hostExe, $port)) { return }
        Start-Sleep -Milliseconds 400
    } while ([DateTime]::UtcNow -lt $until)
    throw 'The BiRD console listener did not return.'
}

function Test-Build([string]$Path) {
    $probe = Start-Process -FilePath $Path -ArgumentList @('--update-probe', $Sequence) -WindowStyle Hidden -PassThru
    try {
        if (!$probe.WaitForExit(15000)) { $probe.Kill(); throw 'The update executable timed out during its startup probe.' }
        if ($probe.ExitCode -ne 0) { throw 'The update executable has a different signed release sequence.' }
    } finally { $probe.Dispose() }
}

function New-TrayDirectory {
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true,$false)
    $acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
    foreach ($entry in @(@('S-1-5-18','FullControl'),@('S-1-5-32-544','FullControl'),@('S-1-5-32-545','ReadAndExecute'))) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new($entry[0]),$entry[1],'ContainerInherit,ObjectInherit','None','Allow'))
    }
    if ($PSVersionTable.PSEdition -eq 'Desktop') { [IO.Directory]::CreateDirectory($trayRoot,$acl) | Out-Null }
    else { [IO.FileSystemAclExtensions]::CreateDirectory($acl,$trayRoot) | Out-Null }
}

function Remove-OldBackup([IO.FileSystemInfo]$Item, [string]$Parent, [string]$Pattern) {
    if ($Item.Name -notmatch $Pattern -or $Item.FullName -ine (Join-Path $Parent $Item.Name) -or
        ($Item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { return }
    Remove-Item -LiteralPath $Item.FullName -Recurse -Force -ErrorAction SilentlyContinue
}

try {
    if ($AudioDiagnosticsHostId -and !$AudioDiagnosticsAccount) { throw 'Choose the Nest account to arm for audio diagnostics.' }
    if (![Environment]::Is64BitProcess -or (($Supervisor -gt 0) -ne ($Sequence -gt 0))) {
        throw 'Run the BiRD service update from elevated 64-bit PowerShell.'
    }
    foreach ($folder in @($root,$hostDirectory,$state,$sourceHost)) { Check-Directory $folder }
    Repair-PrivateDirectoryAcl $root
    Repair-PrivateDirectoryAcl (Join-Path $root 'Updates')
    if ($updateTray) {
        if (Test-Path -LiteralPath $trayRoot) { Check-Directory $trayRoot }
        Check-Directory (Split-Path -Parent $sourceTray)
    }
    $installed = Get-CimInstance Win32_Service -Filter "Name='$service'"
    if (!$installed -or $installed.State -notin @('Running','Stopped') -or ($Sequence -gt 0 -and $installed.State -ne 'Running') -or
        $installed.StartName -notin @('LocalSystem','NT AUTHORITY\LocalSystem') -or
        !$installed.PathName.StartsWith(('"' + $hostExe + '" service-run --listen '),[StringComparison]::OrdinalIgnoreCase) -or
        ($Supervisor -gt 0 -and $Supervisor -ne $installed.ProcessId)) { throw 'The installed BiRD service changed or is not running.' }
    $lock = [IO.File]::Open((Join-Path $root 'update.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    $wasRunning = $installed.State -eq 'Running'
    $port = [int](Get-Content -LiteralPath (Join-Path $state 'host.json') -Raw | ConvertFrom-Json).port
    if ($port -lt 1 -or $port -gt 65535) { throw 'The installed host port is invalid.' }
    if (!(Test-Path -LiteralPath (Join-Path $sourceHost 'brd.runtimeconfig.json') -PathType Leaf) -or
        !(Test-Path -LiteralPath (Join-Path $sourceHost 'brd.exe') -PathType Leaf) -or
        ($updateTray -and !(Test-Path -LiteralPath $sourceTray -PathType Leaf))) {
        throw 'Extract the full BiRD Windows Service package first.'
    }
    if ($updateTray -and ((Get-Item -LiteralPath $sourceTray).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected link in the update package.'
    }
    foreach ($item in Get-ChildItem -LiteralPath $sourceHost -Recurse -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected link in the update package.' }
    }
    New-Item -ItemType Directory -Path $newHost | Out-Null
    Get-ChildItem -LiteralPath $sourceHost -Force | Copy-Item -Destination $newHost -Recurse -Force
    if ($updateTray) {
        if (!(Test-Path -LiteralPath $trayRoot)) { New-TrayDirectory }
        Check-Directory $trayRoot
        if ((Test-Path -LiteralPath $trayExe) -and ((Get-Item -LiteralPath $trayExe).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'The installed tray executable is a link.'
        }
        Copy-Item -LiteralPath $sourceTray -Destination $newTray
    }
    if ($Sequence -gt 0) {
        $badRelease = $true
        Test-Build (Join-Path $newHost 'brd.exe')
        if ($updateTray) { Test-Build $newTray }
        $badRelease = $false
    }

    # Read the Windows TCP owner table directly. The NetTCPIP CIM provider can
    # return no rows even while the authenticated Host is working over Nest.
    $privateTemp = Join-Path $root "Updates\compile-tmp-$nonce"
    $prevTemp = $env:TEMP
    $prevTmp = $env:TMP
    New-Item -ItemType Directory -Path $privateTemp -Force | Out-Null
    Repair-PrivateDirectoryAcl $privateTemp
    $env:TEMP = $privateTemp
    $env:TMP = $privateTemp
    try {
        Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class BrdUpdateConsole {
    [DllImport("kernel32.dll")] public static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("iphlpapi.dll")] static extern uint GetExtendedTcpTable(IntPtr table, ref uint size, bool order, uint family, int kind, uint reserved);
    [DllImport("kernel32.dll")] static extern bool ProcessIdToSessionId(uint pid, out uint session);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref uint size);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    public static int[] ListeningProcesses(int port) {
        if (port < 1 || port > 65535) throw new ArgumentOutOfRangeException("port");
        var result = new List<int>();
        foreach (uint family in new uint[] {2, 23}) {
            uint size = 0;
            uint error = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, 3, 0);
            if (error != 0 && error != 122) continue;
            for (int retry = 0; retry < 3 && size >= 4 && size <= 8 * 1024 * 1024; retry++) {
                IntPtr table = Marshal.AllocHGlobal((int)size);
                uint allocated = size;
                try {
                    error = GetExtendedTcpTable(table, ref size, false, family, 3, 0);
                    if (error == 122) continue;
                    if (error != 0) break;
                    int stride = family == 2 ? 24 : 56;
                    int portOffset = family == 2 ? 8 : 20;
                    int pidOffset = family == 2 ? 20 : 52;
                    int count = Marshal.ReadInt32(table);
                    if (count < 0 || count > (allocated - 4) / stride) break;
                    for (int i = 0; i < count; i++) {
                        IntPtr row = IntPtr.Add(table, 4 + i * stride);
                        int localPort = (Marshal.ReadByte(row, portOffset) << 8) | Marshal.ReadByte(row, portOffset + 1);
                        int pid = Marshal.ReadInt32(row, pidOffset);
                        if (localPort == port && pid > 0 && !result.Contains(pid)) result.Add(pid);
                    }
                    break;
                } finally { Marshal.FreeHGlobal(table); }
            }
        }
        return result.ToArray();
    }
    public static bool Ready(string executable, int port) {
        uint console = WTSGetActiveConsoleSessionId();
        foreach (int pid in ListeningProcesses(port)) {
            uint session;
            if (!ProcessIdToSessionId((uint)pid, out session) || session != console) continue;
            IntPtr process = OpenProcess(0x1000, false, (uint)pid);
            if (process == IntPtr.Zero) continue;
            try {
                var name = new StringBuilder(32768);
                uint size = (uint)name.Capacity;
                if (QueryFullProcessImageName(process, 0, name, ref size) &&
                    string.Equals(name.ToString(), executable, StringComparison.OrdinalIgnoreCase)) return true;
            } finally { CloseHandle(process); }
        }
        return false;
    }
}
'@
    } finally {
        $env:TEMP = $prevTemp
        $env:TMP = $prevTmp
        if (Test-Path -LiteralPath $privateTemp) { Remove-Item -LiteralPath $privateTemp -Recurse -Force -ErrorAction SilentlyContinue }
    }
    $stopping = $true
    Stop-And-Wait
    Wait-HostProcesses
    if ($updateTray) { Wait-Tray }
    Move-PathWithRetry $hostDirectory $oldHost $true
    $movedHost = $true
    Move-PathWithRetry $newHost $hostDirectory $true
    $newHostInstalled = $true
    if ($updateTray) {
        if (Test-Path -LiteralPath $trayExe -PathType Leaf) {
            Move-PathWithRetry $trayExe $oldTray $false
            $movedTray = $true
        }
        Move-PathWithRetry $newTray $trayExe $false
        $newTrayInstalled = $true
    }
    if ($updateHostTray) {
        Check-Directory $hostTrayRoot
        foreach ($htFile in @('Show-BRDHostOnlyTray.ps1', 'TrayActivityDisplay.cs', 'BiRD.ico', 'Get-BRDCodexHandoff.ps1')) {
            $htSrc = Join-Path $sourceHostTray $htFile
            $htDst = Join-Path $hostTrayRoot $htFile
            if (Test-Path -LiteralPath $htSrc -PathType Leaf) {
                if ((Get-Item -LiteralPath $htSrc -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                    throw "Unexpected reparse point in update host tray source: $htSrc"
                }
                if ((Test-Path -LiteralPath $htDst) -and ((Get-Item -LiteralPath $htDst -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    throw "Unexpected reparse point in installed host tray file: $htDst"
                }
                Copy-Item -LiteralPath $htSrc -Destination $htDst -Force
            }
        }
    }
    & $hostExe service-secure-attention
    if ($LASTEXITCODE -ne 0) { throw 'Could not configure remote Ctrl+Alt+Delete for the updated Windows host service.' }
    $wgDll = Join-Path $hostDirectory 'wireguard.dll'
    if (Test-Path -LiteralPath $wgDll -PathType Leaf) {
        $wgDisabled = $false
        $wgPort = 443
        $wgCfgPath = Join-Path $state 'wireguard.json'
        if (Test-Path -LiteralPath $wgCfgPath -PathType Leaf) {
            try {
                $wgCfg = Get-Content -LiteralPath $wgCfgPath -Raw | ConvertFrom-Json
                if ($null -ne $wgCfg.enabled -and !$wgCfg.enabled) { $wgDisabled = $true }
                if ($wgCfg.listenPort -ge 1 -and $wgCfg.listenPort -le 65535 -and $wgCfg.listenPort -ne 51820) { $wgPort = [int]$wgCfg.listenPort }
            } catch {}
        }
        if (!$wgDisabled) {
            try {
                if (!(Get-NetFirewallRule -Name 'BiRD-WireGuard-UDP' -ErrorAction SilentlyContinue)) {
                    New-NetFirewallRule -Name 'BiRD-WireGuard-UDP' -DisplayName "BiRD WireGuard UDP $wgPort" -Direction Inbound `
                        -Action Allow -Protocol UDP -LocalPort $wgPort -EdgeTraversalPolicy Block | Out-Null
                }
                if (!(Get-NetFirewallRule -Name 'BiRD-WireGuard-Resources' -ErrorAction SilentlyContinue)) {
                    New-NetFirewallRule -Name 'BiRD-WireGuard-Resources' -DisplayName 'BiRD WireGuard Resources (10.214.0.0/16)' -Direction Inbound `
                        -Action Allow -Protocol TCP -LocalAddress '10.214.0.0/16' -RemoteAddress '10.214.0.0/16' -EdgeTraversalPolicy Block | Out-Null
                }
            } catch { Write-Warning "Could not ensure BiRD WireGuard firewall rules: $($_.Exception.Message)" }
        }
    }
    try {
        $lanTcp = Get-NetFirewallRule -Name 'BiRD-HostOnly-LAN' -ErrorAction SilentlyContinue
        if ($lanTcp -and !(Get-NetFirewallRule -Name 'BiRD-HostOnly-LAN-QUIC' -ErrorAction SilentlyContinue)) {
            $pf = $lanTcp | Get-NetFirewallPortFilter -ErrorAction SilentlyContinue
            $af = $lanTcp | Get-NetFirewallAddressFilter -ErrorAction SilentlyContinue
            if ($pf -and $pf.LocalPort -and $af -and $af.RemoteAddress) {
                New-NetFirewallRule -Name 'BiRD-HostOnly-LAN-QUIC' -DisplayName 'BiRD Host Only local QUIC access' -Direction Inbound `
                    -Action Allow -Profile Private,Domain -Protocol UDP -LocalPort $pf.LocalPort -RemoteAddress $af.RemoteAddress `
                    -Program (Join-Path $hostDirectory 'brd.exe') -EdgeTraversalPolicy Block | Out-Null
            }
        }
    } catch { Write-Warning "Could not ensure BiRD local QUIC firewall rule: $($_.Exception.Message)" }
    if ($wasRunning) {
        $startingNew = $true
        Start-Service -Name $service
        Wait-Ready
        $startingNew = $false
    }
    $stopping = $false
    foreach ($marker in @('failed.txt', 'last-update-error.txt')) {
        $markerPath = Join-Path $root "Updates\$marker"
        if (Test-Path -LiteralPath $markerPath -PathType Leaf) {
            Remove-Item -LiteralPath $markerPath -Force -ErrorAction SilentlyContinue
        }
    }

    foreach ($previous in Get-ChildItem -LiteralPath $root -Directory -Filter 'Host.update-backup-*' | Where-Object FullName -ne $oldHost) {
        Remove-OldBackup $previous $root '^Host\.update-backup-[a-f0-9]{32}$'
    }
    if ($updateTray) {
        foreach ($previous in Get-ChildItem -LiteralPath $trayRoot -File -Filter 'brd-client.update-backup-*.exe' | Where-Object FullName -ne $oldTray) {
            Remove-OldBackup $previous $trayRoot '^brd-client\.update-backup-[a-f0-9]{32}\.exe$'
        }
    }
    Write-Output 'BiRD host files updated. The existing pairing and enrollment were preserved.'
    if ($AudioDiagnosticsAccount) {
        $diagnostics = @('service-audio-diagnostics', '--op', 'arm', '--username', $AudioDiagnosticsAccount)
        if ($AudioDiagnosticsHostId) { $diagnostics += @('--machine', $AudioDiagnosticsHostId) }
        & $hostExe @diagnostics
        if ($LASTEXITCODE -ne 0) { Write-Warning 'The Host updated successfully. Audio diagnostics could not be armed.' }
    }
    if ($wasRunning) {
        Write-Output 'The Windows host service is running. Check Nest to confirm its connection.'
    } else {
        Write-Output 'The Windows host service was stopped and remains stopped. Start Better Remote Desktop (BetterRemoteDesktop) in Windows Services when ready to enable remote access.'
    }
} catch {
    $failure = $_
    $errMsg = if ($failure.Exception -and $failure.Exception.Message) { $failure.Exception.Message } else { "$failure" }
    try {
        $logLine = "[$([DateTimeOffset]::UtcNow.ToString('o'))] Update-BRDService.ps1 failed: $errMsg"
        Add-Content -LiteralPath (Join-Path $state 'service.log') -Value $logLine -ErrorAction SilentlyContinue
    } catch {}
    try {
        $updatesDir = Join-Path $root 'Updates'
        if (Test-Path -LiteralPath $updatesDir -PathType Container) {
            [IO.File]::WriteAllText((Join-Path $updatesDir 'last-update-error.txt'), $errMsg)
        }
    } catch {}
    if ($Sequence -gt 0 -and ($startingNew -or $badRelease)) {
        try { [IO.File]::WriteAllText((Join-Path $root 'Updates\failed.txt'),[string]$Sequence) }
        catch { Write-Warning 'Could not record the failed release sequence.' }
    }
    if ($stopping) {
        try {
            if (($movedHost -or $movedTray) -and (Get-Service -Name $service).Status -ne 'Stopped') { Stop-And-Wait }
            Wait-HostProcesses
            if ($newHostInstalled) { Check-Directory $hostDirectory; Move-PathWithRetry $hostDirectory $newHost $true }
            if ($movedHost) { Check-Directory $oldHost; Move-PathWithRetry $oldHost $hostDirectory $true }
            if ($newTrayInstalled) { Wait-Tray; Move-PathWithRetry $trayExe $newTray $false }
            if ($movedTray) { Move-PathWithRetry $oldTray $trayExe $false }
            if ($wasRunning -and (Get-Service -Name $service).Status -ne 'Running') { Start-Service -Name $service; Wait-Ready }
        } catch {
            try {
                Add-Content -LiteralPath (Join-Path $state 'service.log') -Value "[$([DateTimeOffset]::UtcNow.ToString('o'))] Rollback warning: $($_.Exception.Message)" -ErrorAction SilentlyContinue
            } catch {}
        }
    }
    throw $failure
} finally {
    if ($lock) {
        try {
            if (Test-Path -LiteralPath $newHost) { Remove-OldBackup (Get-Item -LiteralPath $newHost) $root '^Host\.stage-[a-f0-9]{32}$' }
            if (Test-Path -LiteralPath $newTray -PathType Leaf) { Remove-Item -LiteralPath $newTray -Force -ErrorAction SilentlyContinue }
        } finally { $lock.Dispose() }
    }
}
