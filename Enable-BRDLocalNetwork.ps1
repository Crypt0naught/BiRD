#Requires -Version 5.1
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'

function Enable-LocalHostNetwork {
    param([Parameter(Mandatory)]$Service, [Parameter(Mandatory)][string]$Executable,
        [Parameter(Mandatory)][int]$Port, [Parameter(Mandatory)][string[]]$IdentityFiles)
    $prefix = '"' + $Executable + '" service-run --listen '
    $oldPath = [string]$Service.PathName
    $targetPath = $prefix + '0.0.0.0'
    if ($Service.Name -ne 'BetterRemoteDesktop' -or $Service.StartName -ne 'LocalSystem' -or
        $Service.State -notin @('Running','Stopped') -or !$oldPath.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase) -or $Port -lt 1 -or $Port -gt 65535) {
        throw 'The installed service is not a settled, supported BiRD listener. Its configuration was not changed.'
    }
    $listen = $oldPath.Substring($prefix.Length)
    if ($listen -notin @('127.0.0.1','0.0.0.0')) {
        $address = $null
        if (![Net.IPAddress]::TryParse($listen,[ref]$address) -or
            $address.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork -or
            $address.ToString() -cne $listen -or [Net.IPAddress]::IsLoopback($address) -or
            $address.GetAddressBytes()[0] -eq 0 -or $address.GetAddressBytes()[0] -ge 224) {
            throw 'The installed BiRD listener is not a supported IPv4 address. Its configuration was not changed.'
        }
        $assigned = @(Get-NetIPAddress -AddressFamily IPv4 -IPAddress $listen -ErrorAction SilentlyContinue |
            Where-Object { $_.IPAddress -ceq $listen -and [string]$_.AddressState -eq 'Preferred' })
        if (!$assigned.Count) {
            throw 'The installed BiRD listener address is not currently assigned to this computer. Its configuration was not changed.'
        }
        # Preserve an administrator's explicit interface binding. Enabling the
        # scoped firewall rules does not require widening or restarting it.
        $targetPath = $oldPath
    }
    $identity = @($IdentityFiles | ForEach-Object { (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash })
    $tcp = 'BiRD-HostOnly-LAN'; $echo = 'BiRD-HostOnly-LAN-Echo'
    # Never replace an administrator's existing firewall rule with broader settings.
    foreach ($name in @($tcp,$echo)) {
        $rules = @(Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue)
        if (!$rules.Count) { continue }
        if ($rules.Count -ne 1) { throw 'Conflicting BiRD LAN firewall policy needs administrator review.' }
        $rule = $rules[0]
        $address = @($rule | Get-NetFirewallAddressFilter)
        $filter = @($rule | Get-NetFirewallPortFilter)
        if ([int]$rule.Profile -ne 3 -or [string]$rule.Enabled -ne 'True' -or [string]$rule.Direction -ne 'Inbound' -or
            [string]$rule.Action -ne 'Allow' -or [string]$rule.EdgeTraversalPolicy -ne 'Block' -or
            $address.Count -ne 1 -or (@($address[0].RemoteAddress) -join ',') -ne 'LocalSubnet' -or $filter.Count -ne 1) {
            throw 'The existing BiRD LAN firewall rule differs from the scoped Private/Domain policy. No rule was changed.'
        }
        if ($name -eq $tcp) {
            $application = @($rule | Get-NetFirewallApplicationFilter)
            if ([string]$filter[0].Protocol -notin @('TCP','6') -or [string]$filter[0].LocalPort -ne [string]$Port -or
                $application.Count -ne 1 -or [Environment]::ExpandEnvironmentVariables([string]$application[0].Program) -ine $Executable) {
                throw 'The existing BiRD TCP rule has another program or port. No rule was changed.'
            }
        } elseif ([string]$filter[0].Protocol -notin @('ICMPv4','1') -or [string]$filter[0].IcmpType -notmatch '^8(?::(Any|\*))?$') {
            throw 'The existing BiRD echo rule has another protocol or type. No rule was changed.'
        }
    }
    $created = @(); $changed = $false; $stopped = $false
    $wasRunning = $Service.State -eq 'Running'
    try {
        if (!(Get-NetFirewallRule -Name $tcp -ErrorAction SilentlyContinue)) {
            New-NetFirewallRule -Name $tcp -DisplayName 'BiRD Host Only local access' -Direction Inbound -Action Allow `
                -Profile Private,Domain -Protocol TCP -LocalPort $Port -RemoteAddress LocalSubnet -Program $Executable -EdgeTraversalPolicy Block | Out-Null
            $created += $tcp
        }
        $quic = 'BiRD-HostOnly-LAN-QUIC'
        if (!(Get-NetFirewallRule -Name $quic -ErrorAction SilentlyContinue)) {
            New-NetFirewallRule -Name $quic -DisplayName 'BiRD Host Only local QUIC access' -Direction Inbound -Action Allow `
                -Profile Private,Domain -Protocol UDP -LocalPort $Port -RemoteAddress LocalSubnet -Program $Executable -EdgeTraversalPolicy Block | Out-Null
            $created += $quic
        }
        if (!(Get-NetFirewallRule -Name $echo -ErrorAction SilentlyContinue)) {
            New-NetFirewallRule -Name $echo -DisplayName 'BiRD local discovery echo' -Direction Inbound -Action Allow `
                -Profile Private,Domain -Protocol ICMPv4 -IcmpType 8 -RemoteAddress LocalSubnet -EdgeTraversalPolicy Block | Out-Null
            $created += $echo
        }
        if ($oldPath -ne $targetPath) {
            if ($wasRunning) {
                $stopped = $true;
                Stop-Service -Name BetterRemoteDesktop
                (Get-Service -Name BetterRemoteDesktop).WaitForStatus('Stopped',[TimeSpan]::FromSeconds(20))
            }
            $result = Invoke-CimMethod -InputObject $Service -MethodName Change -Arguments @{PathName=$targetPath}
            if ($result.ReturnValue -ne 0) { throw 'Windows refused to configure the local BiRD listener.' }
            $changed = $true
            if ($wasRunning) {
                Start-Service -Name BetterRemoteDesktop
                (Get-Service -Name BetterRemoteDesktop).WaitForStatus('Running',[TimeSpan]::FromSeconds(20))
            }
        }
        $current = Get-CimInstance Win32_Service -Filter "Name='BetterRemoteDesktop'"
        if ($current.PathName -ne $targetPath -or $current.State -ne $Service.State) { throw 'The local service configuration did not verify.' }
        for ($i=0; $i -lt $IdentityFiles.Count; $i++) {
            if ((Get-FileHash -LiteralPath $IdentityFiles[$i] -Algorithm SHA256).Hash -cne $identity[$i]) { throw 'The existing host identity changed during network configuration.' }
        }
        Write-Output 'Local connections are enabled on Private/Domain networks for the local subnet. Public networks remain excluded. Reconnect the Viewer to refresh the route.'
        if (!$wasRunning) { Write-Output 'The service remains stopped. Start it when ready.' }
    } catch {
        $failure = $_
        $recovery = $null
        try {
            if ($changed) {
                if ((Get-Service -Name BetterRemoteDesktop).Status -eq 'Running') {
                    Stop-Service -Name BetterRemoteDesktop
                    (Get-Service -Name BetterRemoteDesktop).WaitForStatus('Stopped',[TimeSpan]::FromSeconds(20))
                }
                $restored = Invoke-CimMethod -InputObject $Service -MethodName Change -Arguments @{PathName=$oldPath}
                if ($restored.ReturnValue -ne 0) { throw 'Windows refused the previous listener configuration.' }
            }
            if ($wasRunning -and ($changed -or $stopped)) {
                Start-Service -Name BetterRemoteDesktop
                (Get-Service -Name BetterRemoteDesktop).WaitForStatus('Running',[TimeSpan]::FromSeconds(20))
            }
        } catch { $recovery = $_.Exception.Message }
        foreach ($name in $created) { Remove-NetFirewallRule -Name $name -ErrorAction SilentlyContinue }
        if ($recovery) { throw ('Local configuration failed: ' + $failure.Exception.Message + ' Recovery also failed: ' + $recovery) }
        throw $failure
    }
}

$principal = New-Object Security.Principal.WindowsPrincipal ([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or ![Environment]::Is64BitProcess) {
    throw 'Enable local access from the administrator-approved BiRD installer or an elevated 64-bit PowerShell window.'
}
$serviceRoot = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)) 'BetterRemoteDesktop Service'
$hostPath = Join-Path $serviceRoot 'Host\brd.exe'
$statePath = Join-Path $serviceRoot 'State'
$hostConfig = Join-Path $statePath 'host.json'
$certificate = Join-Path $statePath 'host.pfx'
foreach ($path in @($serviceRoot,(Join-Path $serviceRoot 'Host'),$statePath,$hostPath,$hostConfig,$certificate)) {
    if ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked installation paths are not supported.' }
}
$held = [IO.File]::Open((Join-Path $serviceRoot 'update.lock'),[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
try {
    $service = Get-CimInstance Win32_Service -Filter "Name='BetterRemoteDesktop'"
    $port = [int](Get-Content -LiteralPath $hostConfig -Raw | ConvertFrom-Json).port
    Enable-LocalHostNetwork -Service $service -Executable $hostPath -Port $port -IdentityFiles @($hostConfig,$certificate)
} finally { $held.Dispose() }
