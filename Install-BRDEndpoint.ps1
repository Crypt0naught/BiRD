#Requires -RunAsAdministrator
param(
    [string]$ListenAddress = '127.0.0.1',
    [ValidateRange(1,65535)][int]$Port = 47991,
    [ValidateRange(1,65535)][int]$AdminPort = 47992,
    [string]$AccountProxyAddress = '',
    [string]$PublicDomain = '',
    [string]$NestName = '',
    [switch]$UseCaddy,
    [switch]$DisableCaddy,
    [switch]$EnableAgentic,
    [switch]$EnableMediaHub,
    [switch]$ConfigureProxyOnly,
    [string]$CaddyPath = '',
    [switch]$UpdateOnly,
    [switch]$Remove
)
$ErrorActionPreference = 'Stop'
$name = 'BetterRemoteDesktopEndpoint'
$root = Join-Path $env:ProgramFiles 'BRD Endpoint'
$state = Join-Path $env:ProgramData 'BRD Endpoint'
$payload = Join-Path $root 'App'
$exe = Join-Path $payload 'brd-endpoint.exe'
$service = Get-Service -Name $name -ErrorAction SilentlyContinue
$proxyName = 'BetterRemoteDesktopNestCaddy'
$proxyRule = 'BiRD-Nest-Caddy-HTTPS'
$managedProxy = Get-Service -Name $proxyName -ErrorAction SilentlyContinue
function Close-NestMonitors {
    param([string]$Executable, [int]$ServiceProcessId, [int]$TimeoutSeconds = 15, [object[]]$Processes)
    $expected = [IO.Path]::GetFullPath($Executable)
    if (!$PSBoundParameters.ContainsKey('Processes')) {
        $Processes = @(Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($expected)) -ErrorAction SilentlyContinue)
    }
    foreach ($process in $Processes) {
        if ($process.Id -eq $ServiceProcessId -or $process.HasExited) { continue }
        try { $actual = $process.Path }
        catch {
            if ($process.HasExited) { continue }
            throw 'Cannot identify a running Nest process. Close Nest and retry before replacing its files.'
        }
        if (!$actual) { throw 'Cannot identify a running Nest process. Close Nest and retry before replacing its files.' }
        if ([IO.Path]::GetFullPath($actual) -ine $expected) { continue }
        if ($process.MainWindowHandle -eq [IntPtr]::Zero -or !$process.CloseMainWindow() -or
            !$process.WaitForExit($TimeoutSeconds * 1000)) {
            throw 'The installed Nest window is still open. Close it normally and retry. No files have been replaced.'
        }
        Write-Output 'Closed the installed Nest monitor before replacing its application files.'
    }
}
if ($UpdateOnly) {
    if (!$service -or $Remove -or $ConfigureProxyOnly -or $UseCaddy -or $DisableCaddy -or $EnableAgentic -or $EnableMediaHub -or $PublicDomain -or $NestName -or $CaddyPath) {
        throw 'UpdateOnly requires an existing Nest and preserves its deployment settings.'
    }
    foreach ($setting in @('ListenAddress','Port','AdminPort','AccountProxyAddress')) {
        if ($PSBoundParameters.ContainsKey($setting)) { throw 'UpdateOnly preserves the registered service arguments.' }
    }
    $installedForUpdate = Get-CimInstance Win32_Service -Filter "Name='$name'"
    if (!$installedForUpdate.PathName.StartsWith(('"' + $exe + '" service '),[StringComparison]::OrdinalIgnoreCase) -or
        !$installedForUpdate.PathName.Contains('--state "' + $state + '"')) { throw 'The installed Nest service uses a different layout.' }
    if ($installedForUpdate.PathName -notmatch '(?:^|\s)--listen\s+(\S+)(?:\s|$)') { throw 'Cannot identify the installed relay address.' }
    $ListenAddress = $Matches[1]
    if ($installedForUpdate.PathName -notmatch '(?:^|\s)--port\s+(\d+)(?:\s|$)') { throw 'Cannot identify the installed relay port.' }
    $Port = [int]$Matches[1]
    if ($installedForUpdate.PathName -notmatch '(?:^|\s)--admin-port\s+(\d+)(?:\s|$)') { throw 'Cannot identify the installed administration port.' }
    $AdminPort = [int]$Matches[1]
    if ($installedForUpdate.PathName -match '(?:^|\s)--account-proxy\s+(\S+)(?:\s|$)') { $AccountProxyAddress = $Matches[1] }
}
if ($ConfigureProxyOnly) {
    if (!$service -or $Remove -or (!$UseCaddy -and !$DisableCaddy) -or [IO.Path]::GetFullPath($PSScriptRoot) -ine $payload) {
        throw 'Use the installed Nest proxy manager to change Caddy.'
    }
    $currentService = Get-CimInstance Win32_Service -Filter "Name='$name'"
    if (!$currentService.PathName.StartsWith(('"' + $exe + '" service '),[StringComparison]::OrdinalIgnoreCase) -or
        !$currentService.PathName.Contains('--state "' + $state + '"')) { throw 'The installed Nest service uses a different layout.' }
    if ($currentService.PathName -match '(?:^|\s)--port\s+(\d+)(?:\s|$)') { $Port = [int]$Matches[1] }
    if ($currentService.PathName -match '(?:^|\s)--admin-port\s+(\d+)(?:\s|$)') { $AdminPort = [int]$Matches[1] }
    if ($DisableCaddy -and !$UseCaddy) {
        if ($managedProxy) {
            if ($managedProxy.Status -ne 'Stopped') {
                Stop-Service -Name $proxyName
                $managedProxy.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30))
            }
            & sc.exe delete $proxyName | Out-Null
            if ($LASTEXITCODE) { throw 'Nest HTTPS proxy removal failed.' }
            Remove-NetFirewallRule -Name $proxyRule -ErrorAction SilentlyContinue
        }
        Write-Output 'Managed Caddy is disabled.'
        return
    }
}
if ($Remove) {
    $servicePid = if ($service) { (Get-CimInstance Win32_Service -Filter "Name='$name'").ProcessId } else { 0 }
    Close-NestMonitors -Executable $exe -ServiceProcessId $servicePid
    if ($managedProxy) {
        if ($managedProxy.Status -ne 'Stopped') { Stop-Service -Name $proxyName; $managedProxy.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30)) }
        & sc.exe delete $proxyName | Out-Null
        if ($LASTEXITCODE) { throw 'Nest HTTPS proxy removal failed.' }
        Remove-NetFirewallRule -Name $proxyRule -ErrorAction SilentlyContinue
    }
    if ($service) {
        if ($service.Status -ne 'Stopped') { Stop-Service -Name $name; $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30)) }
        & sc.exe delete $name | Out-Null
        if ($LASTEXITCODE) { throw 'Service removal failed.' }
    }
    Write-Output 'Endpoint service removed. Installation and private state retained.'
    return
}
if ($Port -eq $AdminPort) { throw 'Relay and administration ports must differ.' }
if ($UseCaddy -and $DisableCaddy) { throw 'Choose one Caddy setting.' }
[void][System.Net.IPAddress]::Parse($ListenAddress)
if ($AccountProxyAddress) { $AccountProxyAddress = [System.Net.IPAddress]::Parse($AccountProxyAddress).ToString() }
elseif ($ListenAddress -eq '127.0.0.1') { $AccountProxyAddress = '127.0.0.1' }
$shortcut = Join-Path $PSScriptRoot 'New-BRDNestShortcut.ps1'
if (!$ConfigureProxyOnly) {
    foreach ($file in @('App\brd-endpoint.exe', 'Nest.ico', 'New-BRDNestShortcut.ps1', 'Open-BRDNestMonitor.ps1')) {
        if (!(Test-Path -LiteralPath (Join-Path $PSScriptRoot $file) -PathType Leaf)) { throw 'Extract the complete endpoint package before installation.' }
    }
}
if ($PublicDomain) {
    $PublicDomain = $PublicDomain.Trim().ToLowerInvariant()
    $publicIp = $null
    $isIp = [Net.IPAddress]::TryParse($PublicDomain, [ref]$publicIp)
    if (!$isIp -and $PublicDomain -notmatch '\A(?=.{1,253}\z)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z](?:[a-z0-9-]{0,61}[a-z0-9])?\z') {
        throw 'Supply an external IP address or a public DNS name such as nest.example.com.'
    }
    if ($isIp -and $UseCaddy) { throw 'The bundled Caddy setup requires a public DNS name.' }
}
if ($NestName.Length -gt 80 -or $NestName -match '[\x00-\x1f\x7f-\x9f]') { throw 'Use a Nest name of up to 80 characters.' }
$caddyRoot = Join-Path $root 'Caddy'
$caddyExe = Join-Path $caddyRoot 'caddy.exe'
$caddyConfig = Join-Path $caddyRoot 'Caddyfile'
if ($UseCaddy) {
    if (!$PublicDomain) { throw 'Caddy setup requires -PublicDomain.' }
    if ($ListenAddress -ne '127.0.0.1' -or ($AccountProxyAddress -and $AccountProxyAddress -ne '127.0.0.1') -or
        $Port -eq 443 -or $AdminPort -eq 443) { throw 'Caddy uses TCP 443 and requires a separate loopback Nest relay and administration port.' }
    if ($service) {
        $installed = Get-CimInstance Win32_Service -Filter "Name='$name'"
        if (!$installed.PathName.StartsWith(('"' + $exe + '" service '),[StringComparison]::OrdinalIgnoreCase) -or
            !$installed.PathName.Contains('--state "' + $state + '"')) { throw 'The installed Nest service uses a different layout.' }
    }
    $managedPid = 0
    if ($managedProxy) {
        $installedProxy = Get-CimInstance Win32_Service -Filter "Name='$proxyName'"
        if (!$installedProxy.PathName.StartsWith(('"' + $caddyExe + '" run '),[StringComparison]::OrdinalIgnoreCase)) {
            throw 'The installed Caddy service uses a different layout.'
        }
        $managedPid = $installedProxy.ProcessId
        $CaddyPath = $caddyExe
    }
    if (Get-NetTCPConnection -LocalPort 443 -State Listen -ErrorAction SilentlyContinue | Where-Object OwningProcess -ne $managedPid) {
        throw 'TCP 443 is already in use.'
    }
    if (!$CaddyPath) {
        $CaddyPath = if ($ConfigureProxyOnly) { Join-Path $PSScriptRoot 'Caddy\caddy.exe' }
            else { Join-Path $PSScriptRoot 'App\Caddy\caddy.exe' }
    }
    if (!(Test-Path -LiteralPath $CaddyPath -PathType Leaf)) {
        throw 'Use a Nest package that includes Caddy or provide an official Windows Caddy executable with -CaddyPath.'
    }
    $AccountProxyAddress = '127.0.0.1'
}
elseif ($managedProxy -and !$DisableCaddy) {
    $configuredProxy = Get-Content -LiteralPath (Join-Path $root 'Caddy\Caddyfile') -Raw
    if ($ListenAddress -ne '127.0.0.1' -or $configuredProxy -notmatch "(?m)^\s*reverse_proxy 127\.0\.0\.1:${Port}\s*$" -or
        ($AccountProxyAddress -and $AccountProxyAddress -ne '127.0.0.1') -or $AdminPort -eq 443) {
        throw 'Keep the loopback relay address and port used by the existing Nest Caddy service.'
    }
    $AccountProxyAddress = '127.0.0.1'
}
function Assert-NoReparsePoint([string]$Path) {
    $current = [IO.Path]::GetFullPath($Path)
    while ($current) {
        if (Test-Path -LiteralPath $current) {
            $attr = (Get-Item -LiteralPath $current -Force).Attributes
            if (($attr -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Refusing to use symbolic link or junction: $current"
            }
        }
        $parent = Split-Path -Parent $current
        if ($parent -eq $current) { break }
        $current = $parent
    }
}
function Protect-Directory([string]$Path, [switch]$RequireTrustedOwnerIfExisting) {
    Assert-NoReparsePoint $Path
    $existed = Test-Path -LiteralPath $Path -PathType Container
    if ($existed -and $RequireTrustedOwnerIfExisting) {
        $ownerSid = (Get-Acl -LiteralPath $Path).GetOwner([System.Security.Principal.SecurityIdentifier]).Value
        if ($ownerSid -notin @('S-1-5-18','S-1-5-32-544')) {
            throw "Refusing to reuse pre-existing directory not owned by Administrators or SYSTEM: $Path"
        }
    }
    $acl = [System.Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in @('S-1-5-18','S-1-5-32-544')) {
        $identity = [System.Security.Principal.SecurityIdentifier]::new($sid)
        $acl.AddAccessRule([System.Security.AccessControl.FileSystemAccessRule]::new($identity,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    $acl.SetOwner([System.Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
    if (!$existed) {
        if ($PSVersionTable.PSEdition -eq 'Core') { [void][System.IO.FileSystemAclExtensions]::CreateDirectory($acl, $Path) }
        else { [void][System.IO.Directory]::CreateDirectory($Path, $acl) }
    } else {
        Set-Acl -LiteralPath $Path -AclObject $acl
        $adminSid = [System.Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
        foreach ($child in (Get-ChildItem -LiteralPath $Path -Recurse -Force -ErrorAction SilentlyContinue)) {
            if (($child.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Refusing to process symbolic link or junction inside ${Path}: $($child.FullName)"
            }
            $childAcl = Get-Acl -LiteralPath $child.FullName
            $explicitRules = @($childAcl.GetAccessRules($true, $false, [System.Security.Principal.SecurityIdentifier]))
            $needsUpdate = $childAcl.AreAccessRulesProtected -or
                ($childAcl.GetOwner([System.Security.Principal.SecurityIdentifier]).Value -ne 'S-1-5-32-544') -or
                ($explicitRules.Count -gt 0)
            if ($needsUpdate) {
                $childAcl.SetAccessRuleProtection($false, $false)
                foreach ($rule in $explicitRules) {
                    [void]$childAcl.RemoveAccessRuleSpecific($rule)
                }
                $childAcl.SetOwner($adminSid)
                Set-Acl -LiteralPath $child.FullName -AclObject $childAcl
            }
        }
    }
}
if (!$ConfigureProxyOnly) {
    # Also covers upgrades launched by the setup package: those use this script.
    # Fail before stopping services or copying files if a monitor cannot close.
    $servicePid = if ($service) { (Get-CimInstance Win32_Service -Filter "Name='$name'").ProcessId } else { 0 }
    Close-NestMonitors -Executable $exe -ServiceProcessId $servicePid
}
Protect-Directory $root
Protect-Directory $state -RequireTrustedOwnerIfExisting:(!$service)
if ($UseCaddy) {
    Protect-Directory $caddyRoot
    if ((Resolve-Path -LiteralPath $CaddyPath).Path -ine $caddyExe) {
        Copy-Item -LiteralPath $CaddyPath -Destination $caddyExe -Force
    }
    $pendingConfig = Join-Path $caddyRoot ('Caddyfile.' + [Guid]::NewGuid().ToString('N') + '.pending')
    @"
{
    admin off
    auto_https disable_redirects
    servers {
        protocols h1 h2
    }
}

$PublicDomain {
    tls {
        issuer acme {
            disable_http_challenge
        }
    }
    header {
        Strict-Transport-Security "max-age=31536000"
        Referrer-Policy "no-referrer"
        ?X-Content-Type-Options "nosniff"
        ?X-Frame-Options "DENY"
        ?Content-Security-Policy "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'"
        ?Permissions-Policy "accelerometer=(), autoplay=(), camera=(), display-capture=(), geolocation=(), gyroscope=(), magnetometer=(), microphone=(), payment=(), usb=()"
        -Server
    }
    @nest path /relay /relay/* /media-hub/* /download /download/* /viewer /viewer/* /deploy /deploy/*
    handle @nest {
        reverse_proxy 127.0.0.1:$Port
    }
    handle {
        respond 404
    }
}
"@ | Set-Content -LiteralPath $pendingConfig -Encoding Ascii
    & $caddyExe validate --config $pendingConfig --adapter caddyfile
    if ($LASTEXITCODE) { Remove-Item -LiteralPath $pendingConfig; throw 'Caddy configuration did not validate.' }
}
if ($managedProxy -and $managedProxy.Status -ne 'Stopped') {
    Stop-Service -Name $proxyName
    $managedProxy.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
}
if ($service -and $service.Status -ne 'Stopped') {
    $oldServicePid = (Get-CimInstance Win32_Service -Filter "Name='$name'").ProcessId
    Stop-Service -Name $name
    $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    $oldWorker = if ($oldServicePid) { Get-Process -Id $oldServicePid -ErrorAction SilentlyContinue } else { $null }
    if ($oldWorker -and !$oldWorker.WaitForExit(15000)) { throw 'The old Nest service process has not exited. No application files have been replaced.' }
}
if ($DisableCaddy -and $managedProxy) {
    & sc.exe delete $proxyName | Out-Null
    if ($LASTEXITCODE) { throw 'Nest HTTPS proxy removal failed.' }
    Remove-NetFirewallRule -Name $proxyRule -ErrorAction SilentlyContinue
    $managedProxy = $null
}
if ($UseCaddy) {
    if ($managedProxy) {
        $previousConfig = $caddyConfig + '.' + [Guid]::NewGuid().ToString('N') + '.previous'
        [IO.File]::Replace($pendingConfig,$caddyConfig,$previousConfig)
    }
    else { Move-Item -LiteralPath $pendingConfig -Destination $caddyConfig -Force }
}
if (!$ConfigureProxyOnly) {
    Assert-NoReparsePoint $payload
    New-Item -ItemType Directory -Path $payload -Force | Out-Null
    Copy-Item -Path (Join-Path $PSScriptRoot 'App\*') -Destination $payload -Recurse -Force
    Protect-Directory $payload
}
if (!(Test-Path -LiteralPath (Join-Path $state 'endpoint.json'))) {
    $initialize = @('init','--state',$state)
    if (!$PublicDomain) { $initialize += '--local-only' }
    if ($EnableAgentic) { $initialize += '--enable-agentic' }
    if ($EnableMediaHub) { $initialize += '--enable-media-hub' }
    & $exe @initialize
    if ($LASTEXITCODE) { throw 'Endpoint initialization failed.' }
    Protect-Directory $state
}
if ($PublicDomain -and !$ConfigureProxyOnly) {
    $deploymentArgs = @('deployment-configure', '--state', $state, '--domain', $PublicDomain)
    if ($NestName) { $deploymentArgs += @('--name', $NestName) }
    & $exe @deploymentArgs
    if ($LASTEXITCODE) { throw 'Nest public address setup failed.' }
}
$binary = '"' + $exe + '" service --state "' + $state + '" --listen ' + $ListenAddress + ' --port ' + $Port + ' --admin-port ' + $AdminPort
if ($AccountProxyAddress) { $binary += ' --account-proxy ' + $AccountProxyAddress }
if (!$UpdateOnly) {
    if ($service) {
        $svcCim = Get-CimInstance Win32_Service -Filter "Name='$name'"
        if (!$svcCim) { throw "Service '$name' could not be queried for reconfiguration." }
        $changeResult = Invoke-CimMethod -InputObject $svcCim -MethodName Change -Arguments @{ PathName = $binary; StartMode = 'Automatic' }
        if ($changeResult.ReturnValue -ne 0) { throw "Service reconfiguration failed (CIM error $($changeResult.ReturnValue))." }
    }
    else {
        New-Service -Name $name -DisplayName 'BRD Cloud Endpoint' -BinaryPathName $binary -StartupType Automatic | Out-Null
    }
    & sc.exe failure $name reset= 86400 actions= restart/5000/restart/15000/restart/60000 | Out-Null
}
Start-Service -Name $name
if ($managedProxy) {
    try { Start-Service -Name $proxyName }
    catch {
        if ($previousConfig) {
            Move-Item -LiteralPath $previousConfig -Destination $caddyConfig -Force
            Start-Service -Name $proxyName
        }
        throw
    }
}
if ($UseCaddy -and !$managedProxy) {
    $proxyBinary = '"{0}" run --config "{1}" --adapter caddyfile' -f $caddyExe, $caddyConfig
    $registeredProxy = $false
    $createdRule = $false
    try {
        New-Service -Name $proxyName -DisplayName 'BiRD Nest HTTPS (Caddy)' -BinaryPathName $proxyBinary -DependsOn $name -StartupType Automatic | Out-Null
        $registeredProxy = $true
        New-NetFirewallRule -Name $proxyRule -DisplayName 'BiRD Nest HTTPS (Caddy)' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 443 -Program $caddyExe | Out-Null
        $createdRule = $true
        Start-Service -Name $proxyName
    }
    catch {
        if ($registeredProxy) {
            Stop-Service -Name $proxyName -ErrorAction SilentlyContinue
            & sc.exe delete $proxyName | Out-Null
        }
        if ($createdRule) { Remove-NetFirewallRule -Name $proxyRule -ErrorAction SilentlyContinue }
        if ($ConfigureProxyOnly) {
            Stop-Service -Name $name
            (Get-Service -Name $name).WaitForStatus('Stopped',[TimeSpan]::FromSeconds(25))
            $rollbackCim = Get-CimInstance Win32_Service -Filter "Name='$name'"
            if ($rollbackCim) {
                $rb = Invoke-CimMethod -InputObject $rollbackCim -MethodName Change -Arguments @{ PathName = $currentService.PathName }
                if ($rb.ReturnValue -eq 0) { Start-Service -Name $name }
            }
        }
        throw
    }
    Write-Output "Caddy is configured for https://$PublicDomain. Point public DNS here, forward TCP 443, then use Test in Nest deployment settings."
}
if (!$ConfigureProxyOnly) { & $shortcut }
Write-Output ('Endpoint installed. Relay listener: ' + $ListenAddress + ':' + $Port)
Write-Output ('Run the monitor elevated: & "' + $exe + '" monitor --state "' + $state + '" --admin-port ' + $AdminPort)
if ($ConfigureProxyOnly) { return }
if (!$UseCaddy) {
    Write-Output 'Firewall rules are not changed automatically. Allow the relay port only from the reverse proxy. Never expose the administration port.'
}
