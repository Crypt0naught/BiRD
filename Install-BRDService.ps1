[CmdletBinding()]
param(
    [System.Net.IPAddress]$ListenAddress = '127.0.0.1',
    [ValidateRange(1, 65535)][int]$Port = 47990,
    [string]$PairingFile,
    [string]$PairingAddress,
    [switch]$ReplacePairing,
    [switch]$Remove,
    [string]$PackageDirectory = $PSScriptRoot,
    [switch]$HostOnly,
    [switch]$HostOnlyTrayOnly,
    [string]$EnrollmentFile,
    [string]$NestRelay,
    [ValidateSet('physical','vm')][string]$DefaultMachineKind = 'physical',
    [string[]]$LanSubnet,
    [switch]$EnableWireGuard,
    [switch]$DisableWireGuard,
    [ValidateRange(1, 65535)][int]$WireGuardPort = 443,
    [string]$WireGuardEndpointHost = ''
)

$ErrorActionPreference = 'Stop'
$administrator = New-Object Security.Principal.WindowsPrincipal ([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $administrator.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or -not [Environment]::Is64BitProcess) {
    throw 'Run this installer from an elevated 64-bit PowerShell window.'
}

$serviceName = 'BetterRemoteDesktop'
$programFiles = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
$root = Join-Path $programFiles 'BetterRemoteDesktop Service'
$trayDirectory = Join-Path $programFiles 'BetterRemoteDesktop Tray'
$hostTrayDirectory = Join-Path $programFiles 'BetterRemoteDesktop Host Tray'
$hostDirectory = Join-Path $root 'Host'
$hostOnlyMode = Join-Path $root 'State\host-only.json'
$hostCloud = Join-Path $root 'State\cloud.json'
$executable = Join-Path $hostDirectory 'brd.exe'
$servicePrefix = '"{0}" service-run --listen ' -f $executable
$service = Get-CimInstance Win32_Service -Filter "Name='$serviceName'"
if ($service -and -not $service.PathName.StartsWith($servicePrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The service name is already in use by a different installation.'
}
if ($EnrollmentFile -and !$HostOnly) { throw 'A deployment ticket is for a Host Only install.' }
if ($NestRelay -and (!$HostOnly -or $EnrollmentFile)) { throw 'Public Nest setup and private deployment tickets are separate options.' }
if ($LanSubnet -and (!$HostOnly -or !$ListenAddress.Equals([Net.IPAddress]::Any))) { throw 'LAN access requires the scoped Host Only Private/Domain firewall rules.' }
if ($HostOnly -and ($Remove -or $PairingFile -or $PairingAddress -or $ReplacePairing -or
    (!$ListenAddress.Equals([Net.IPAddress]::Loopback) -and !$LanSubnet))) {
    throw 'Host Only installs use Nest assignment and loopback or the scoped Private/Domain listener.'
}
if ($EnrollmentFile) {
    if (!(Test-Path -LiteralPath $EnrollmentFile -PathType Leaf) -and $HostOnly -and $service -and
        (Test-Path -LiteralPath $hostOnlyMode -PathType Leaf) -and (Test-Path -LiteralPath $hostCloud -PathType Leaf)) {
        $EnrollmentFile = $null
    } else { $EnrollmentFile = (Resolve-Path -LiteralPath $EnrollmentFile).Path }
}
if ($LanSubnet -contains 'Any' -or $LanSubnet -contains '*' -or $LanSubnet -contains '0.0.0.0/0' -or $LanSubnet -contains '::/0') {
    throw 'Choose LocalSubnet or specific internal addresses or subnets.'
}
if ($EnableWireGuard -and $WireGuardPort -eq 51820) {
    throw 'WireGuard standard UDP port 51820 is prohibited. Use UDP 443 or another non-standard port.'
}
if ($EnableWireGuard -and $Remove) {
    throw 'Remove and WireGuard setup are separate operations.'
}
function Stage-Deployment {
    $deploymentArgs = @('service-stage-deployment', '--machine-kind', $DefaultMachineKind)
    if ($EnrollmentFile) { $deploymentArgs += @('--enrollment', $EnrollmentFile) }
    if ($NestRelay) { $deploymentArgs += @('--nest-url', $NestRelay) }
    & $executable @deploymentArgs
    if ($LASTEXITCODE -ne 0) { throw 'Could not prepare the Nest deployment ticket.' }
}

if ($Remove) {
    if ($PairingFile -or $PairingAddress -or $ReplacePairing) { throw 'Remove and pairing options are separate operations.' }
    if ($service) {
        Stop-Service -Name $serviceName
        (Get-Service -Name $serviceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(15))
        & (Join-Path ([Environment]::SystemDirectory) 'sc.exe') delete $serviceName
        if ($LASTEXITCODE -ne 0) { throw 'Could not remove the Windows service.' }
        if (Test-Path -LiteralPath $hostOnlyMode -PathType Leaf) {
            Remove-NetFirewallRule -Name 'BiRD-HostOnly-Domain' -ErrorAction SilentlyContinue
            Remove-NetFirewallRule -Name 'BiRD-HostOnly-LAN','BiRD-HostOnly-LAN-Echo' -ErrorAction SilentlyContinue
        }
        Remove-NetFirewallRule -Name 'BiRD-WireGuard-UDP','BiRD-WireGuard-Resources' -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $executable -PathType Leaf) {
        try { & $executable service-smb-cleanup | Out-Null } catch { }
    }
    Write-Output "Service removed. The installation and pairing identity are stored in $root."
    return
}
if ($PairingAddress -or $ReplacePairing) {
    if (!$PairingFile) { throw 'Specify a new -PairingFile path.' }
}
if ($ReplacePairing -and !$service) { throw 'Install BRD before replacing its pairing.' }

if ($PairingFile) {
    $PairingFile = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($PairingFile)
    if (Test-Path -LiteralPath $PairingFile) { throw 'Choose a pairing filename that does not already exist.' }
    if (!(Test-Path -LiteralPath (Split-Path -LiteralPath $PairingFile) -PathType Container)) {
        throw 'The pairing file parent folder must already exist.'
    }
    if (!$PairingAddress) {
        $PairingAddress = if ($service) { $service.PathName.Substring($servicePrefix.Length).Trim() } else { $ListenAddress.ToString() }
    }
    if ([Uri]::CheckHostName($PairingAddress) -eq [UriHostNameType]::Unknown -or $PairingAddress -in @('0.0.0.0','::','[::]')) {
        throw 'Specify -PairingAddress as the reachable IP address or DNS name of this computer.'
    }
}

function Export-Pairing {
    $arguments = @('service-export', '--address', $PairingAddress, '--out', $PairingFile)
    if ($ReplacePairing) { $arguments += '--replace-token' }
    & $executable @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Could not export the BRD pairing file.' }
}

if ($service -and $HostOnly) {
    if ($service.StartName -ne 'LocalSystem' -or $service.PathName -ine ($servicePrefix + $ListenAddress) -or
        !(Test-Path -LiteralPath $hostOnlyMode -PathType Leaf)) {
        throw 'A different BiRD service is already installed. Preserve its existing pairing and enrollment.'
    }
}
if ($service -and !$HostOnly -and !$HostOnlyTrayOnly) {
    if (!$PairingFile) { throw 'This service is already installed. Use -PairingFile to export access or -Remove before reinstalling it.' }
    if ($PSBoundParameters.ContainsKey('ListenAddress') -or $PSBoundParameters.ContainsKey('Port')) {
        throw 'Pairing export uses the existing listener. Use -PairingAddress to set the address clients connect to.'
    }
    if (!$ReplacePairing) { Export-Pairing; return }

    $handoff = [Threading.Mutex]::new($false, 'Global\BetterRemoteDesktop.PairingHandoff')
    $locked = $false
    try {
        try { $locked = $handoff.WaitOne(0) }
        catch [Threading.AbandonedMutexException] { $locked = $true }
        if (!$locked) { throw 'Another administrator is replacing the BRD pairing.' }
        $installed = Get-Service -Name $serviceName
        if ($installed.Status -notin @('Running', 'Stopped')) { throw 'Wait for the BRD service to finish changing state.' }
        $wasRunning = $installed.Status -eq 'Running'
        try {
            if ($wasRunning) {
                Stop-Service -Name $serviceName
                $installed.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(15))
            }
            Export-Pairing
        }
        finally {
            if ($wasRunning) {
                $installed.Refresh()
                if ($installed.Status -eq 'StopPending') { $installed.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(15)) }
                if ($installed.Status -eq 'Stopped') { Start-Service -Name $serviceName }
            }
        }
        Write-Output 'Previous pairing files are revoked. Share the new pairing file privately.'
    }
    finally {
        if ($locked) { $handoff.ReleaseMutex() }
        $handoff.Dispose()
    }
    return
}

$payload = Join-Path $PackageDirectory 'Host'
$trayPayload = Join-Path $PackageDirectory 'Tray\brd-client.exe'
if (-not (Test-Path -LiteralPath (Join-Path $payload 'brd.runtimeconfig.json') -PathType Leaf) -or
    -not (Test-Path -LiteralPath (Join-Path $payload 'brd.exe') -PathType Leaf) -or
    (($HostOnly -or $HostOnlyTrayOnly) -and !(Test-Path -LiteralPath (Join-Path $payload 'brd.dll') -PathType Leaf)) -or
    (!$HostOnly -and !$HostOnlyTrayOnly -and !(Test-Path -LiteralPath $trayPayload -PathType Leaf))) {
    throw 'Extract the full BRD Windows Service package before running this installer.'
}
if (!$service -and (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue)) {
    throw "TCP port $Port is in use. Stop the desktop host or choose an available port."
}

$allowedSids = @('S-1-5-18', 'S-1-5-32-544')
$adminSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$usersSid = 'S-1-5-32-545'
$trayReaderRights = [Security.AccessControl.FileSystemRights]'ReadAndExecute, Synchronize'
function Assert-NoLink($item) {
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected link at $($item.FullName)." }
}
function Assert-PrivateAcl([string]$path, [bool]$rootDirectory, [bool]$allowTrayReaders = $false) {
    $acl = Get-Acl -LiteralPath $path
    $owner = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    if (($rootDirectory -and -not $acl.AreAccessRulesProtected) -or $owner -notin $allowedSids) {
        throw "Unexpected owner ($owner) or inheritance (protected=$($acl.AreAccessRulesProtected)) at $path."
    }
    $rules = $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])
    foreach ($rule in $rules) {
        if ($allowTrayReaders -and $rule.IdentityReference.Value -eq $usersSid -and $rule.AccessControlType -eq 'Allow' -and
            (([int]$rule.FileSystemRights -band (-bnot [int]$trayReaderRights)) -eq 0)) { continue }
        if ($rule.IdentityReference.Value -notin $allowedSids -or $rule.AccessControlType -ne 'Allow') {
            throw "Unexpected access rule ($($rule.AccessControlType) $($rule.IdentityReference.Value) $($rule.FileSystemRights)) at $path."
        }
    }
}
function Assert-PrivateTree([string]$path, [bool]$allowTrayReaders = $false) {
    foreach ($item in Get-ChildItem -LiteralPath $path -Force) {
        Assert-NoLink $item
        Assert-PrivateAcl $item.FullName $false $allowTrayReaders
        if ($item.PSIsContainer) { Assert-PrivateTree $item.FullName $allowTrayReaders }
    }
}
function Initialize-InstallDirectory([string]$path, [bool]$allowTrayReaders = $false) {
    if (Test-Path -LiteralPath $path) {
        $item = Get-Item -LiteralPath $path -Force
        Assert-NoLink $item
        if (-not $item.PSIsContainer) { throw "Expected an installation directory at $path." }
        Assert-PrivateAcl $path $true $allowTrayReaders
        Assert-PrivateTree $path $allowTrayReaders
        return
    }
    $security = New-Object Security.AccessControl.DirectorySecurity
    $security.SetAccessRuleProtection($true, $false)
    $security.SetOwner($adminSid)
    foreach ($sid in $allowedSids) {
        $rule = [Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($sid),
            'FullControl', 'ContainerInherit, ObjectInherit', 'None', 'Allow')
        $security.AddAccessRule($rule)
    }
    if ($allowTrayReaders) {
        $security.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new($usersSid), $trayReaderRights,
            'ContainerInherit, ObjectInherit', 'None', 'Allow'))
    }
    if ($PSVersionTable.PSEdition -eq 'Desktop') { [IO.Directory]::CreateDirectory($path, $security) | Out-Null }
    else { [IO.FileSystemAclExtensions]::CreateDirectory($security, $path) | Out-Null }
    Assert-NoLink (Get-Item -LiteralPath $path -Force)
    Assert-PrivateAcl $path $true $allowTrayReaders
}

Assert-NoLink (Get-Item -LiteralPath $payload -Force)
foreach ($item in Get-ChildItem -LiteralPath $payload -Recurse -Force) { Assert-NoLink $item }
function Install-HostOnlyTray {
    $hostTraySource = Join-Path $PackageDirectory 'HostTray'
    Assert-NoLink (Get-Item -LiteralPath $hostTraySource -Force)
    Initialize-InstallDirectory $hostTrayDirectory $true
    foreach ($name in @('Show-BRDHostOnlyTray.ps1','BiRD.ico','WorkerHandoff.txt','Get-BRDCodexHandoff.ps1','TrayActivityDisplay.cs')) {
        $traySource = Join-Path $hostTraySource $name
        Assert-NoLink (Get-Item -LiteralPath $traySource -Force)
        $temporary = Join-Path $hostTrayDirectory ($name + '.' + [Guid]::NewGuid().ToString('N') + '.pending')
        Copy-Item -LiteralPath $traySource -Destination $temporary
        $acl = Get-Acl -LiteralPath $temporary
        $acl.SetOwner($adminSid)
        Set-Acl -LiteralPath $temporary -AclObject $acl
        Assert-PrivateAcl $temporary $false $true
        Move-Item -LiteralPath $temporary -Destination (Join-Path $hostTrayDirectory $name) -Force
    }

    # The service tree is private to administrators. Install only the shipped
    # runtime in the read-only tray tree so Codex can run it as the signed-in user.
    $runtimeRoot = Join-Path $hostTrayDirectory 'CodexRuntime'
    Initialize-InstallDirectory $runtimeRoot $true
    $version = (Get-FileHash -LiteralPath (Join-Path $payload 'brd.dll') -Algorithm SHA256).Hash.ToLowerInvariant()
    $runtime = Join-Path $runtimeRoot $version
    if (!(Test-Path -LiteralPath $runtime)) {
        $stage = Join-Path $runtimeRoot ('.pending-' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $stage | Out-Null
        try {
            Get-ChildItem -LiteralPath $payload -Force | Copy-Item -Destination $stage -Recurse
            foreach ($item in @(Get-Item -LiteralPath $stage -Force) + @(Get-ChildItem -LiteralPath $stage -Recurse -Force)) {
                Assert-NoLink $item
                $acl = Get-Acl -LiteralPath $item.FullName
                $acl.SetOwner($adminSid)
                Set-Acl -LiteralPath $item.FullName -AclObject $acl
            }
            Assert-PrivateTree $stage $true
            $stageItem = Get-Item -LiteralPath $stage -Force
            if ($stageItem.FullName -ine $stage -or $stageItem.Parent.FullName -ine $runtimeRoot -or
                (Split-Path -Parent $runtime) -ine $runtimeRoot) { throw 'Unexpected Codex runtime staging path.' }
            [IO.Directory]::Move($stage, $runtime)
        }
        finally {
            $leftover = Get-Item -LiteralPath $stage -Force -ErrorAction SilentlyContinue
            if ($leftover -and $leftover.FullName -ieq $stage -and
                $leftover.Parent.FullName -ieq $runtimeRoot -and
                !($leftover.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                Remove-Item -LiteralPath $leftover.FullName -Recurse -Force
            }
        }
    }
    $installedDll = Join-Path $runtime 'brd.dll'
    $installedExe = Join-Path $runtime 'brd.exe'
    if ((Get-FileHash -LiteralPath $installedDll -Algorithm SHA256).Hash -ine $version -or
        (Get-FileHash -LiteralPath $installedExe -Algorithm SHA256).Hash -ine
            (Get-FileHash -LiteralPath (Join-Path $payload 'brd.exe') -Algorithm SHA256).Hash) {
        throw 'The installed Codex runtime did not match the Host Only payload.'
    }
    $pointer = Join-Path $hostTrayDirectory ('CodexRuntime.' + [Guid]::NewGuid().ToString('N') + '.pending')
    [IO.File]::WriteAllText($pointer, $version)
    $acl = Get-Acl -LiteralPath $pointer
    $acl.SetOwner($adminSid)
    Set-Acl -LiteralPath $pointer -AclObject $acl
    Assert-PrivateAcl $pointer $false $true
    Move-Item -LiteralPath $pointer -Destination (Join-Path $hostTrayDirectory 'CodexRuntime.txt') -Force
}

if ($HostOnlyTrayOnly) {
    if (!$service -or $service.StartName -ne 'LocalSystem' -or
        !(Test-Path -LiteralPath $hostOnlyMode -PathType Leaf)) {
        throw 'An existing Host Only installation is required to update its tray.'
    }
    Install-HostOnlyTray
    return
}

Initialize-InstallDirectory $root
if ($HostOnly) {
    Install-HostOnlyTray
    if ($service) {
        $oldHash = (Get-FileHash -LiteralPath (Join-Path $hostDirectory 'brd.dll')).Hash
        $newHash = (Get-FileHash -LiteralPath (Join-Path $payload 'brd.dll')).Hash
        if ($oldHash -ne $newHash) { & (Join-Path $PackageDirectory 'Update-BRDService.ps1') }
        & $executable service-secure-attention
        if ($LASTEXITCODE -ne 0) { throw 'Could not configure remote Ctrl+Alt+Delete for the Windows host service.' }
        Stage-Deployment
        Set-Service -Name $serviceName -StartupType Automatic
        if ((Get-Service -Name $serviceName).Status -eq 'Stopped') { Start-Service -Name $serviceName }
        Write-Output 'BiRD Host Only is installed. Use the tray icon to finish Codex setup after signing in to Nest.'
        return
    }
}
else {
    if (Test-Path -LiteralPath $hostOnlyMode) { throw 'This installation has Host Only deployment state.' }
    Assert-NoLink (Get-Item -LiteralPath (Split-Path -LiteralPath $trayPayload) -Force)
    Assert-NoLink (Get-Item -LiteralPath $trayPayload -Force)
    Initialize-InstallDirectory $trayDirectory $true
    $stagedTray = Join-Path $trayDirectory ('brd-client.' + [Guid]::NewGuid().ToString('N') + '.exe')
    Copy-Item -LiteralPath $trayPayload -Destination $stagedTray
    $trayAcl = Get-Acl -LiteralPath $stagedTray
    $trayAcl.SetOwner($adminSid)
    Set-Acl -LiteralPath $stagedTray -AclObject $trayAcl
    Assert-PrivateAcl $stagedTray $false $true
    Move-Item -LiteralPath $stagedTray -Destination (Join-Path $trayDirectory 'brd-client.exe') -Force
}

$staged = Join-Path $root ('Host.stage-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $staged | Out-Null
Copy-Item -Path (Join-Path $payload '*') -Destination $staged -Recurse -Force
foreach ($item in @((Get-Item -LiteralPath $staged)) + @(Get-ChildItem -LiteralPath $staged -Recurse -Force)) {
    $acl = Get-Acl -LiteralPath $item.FullName
    if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $allowedSids) {
        $acl.SetOwner($adminSid)
        Set-Acl -LiteralPath $item.FullName -AclObject $acl
    }
}
Assert-PrivateTree $root
$backup = $null
if (Test-Path -LiteralPath $hostDirectory) {
    $backup = Join-Path $root ('Host.previous-' + [Guid]::NewGuid().ToString('N'))
    Move-Item -LiteralPath $hostDirectory -Destination $backup
}
    try {
        Move-Item -LiteralPath $staged -Destination $hostDirectory
        if ($backup -and (Test-Path -LiteralPath $backup)) { Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction SilentlyContinue }
    }
    catch {
        if ($backup) { Move-Item -LiteralPath $backup -Destination $hostDirectory }
        throw
    }
& $executable service-init --port $Port
if ($LASTEXITCODE -ne 0) { throw 'Could not initialize the service pairing identity.' }
if ($HostOnly) { Stage-Deployment }

New-Service -Name $serviceName -DisplayName 'Better Remote Desktop' -BinaryPathName ($servicePrefix + $ListenAddress) `
    -StartupType Automatic -Description 'BRD remote access to the active Windows console.' | Out-Null
$addedLanRules = @()
try {
    & $executable service-file-sharing --enabled true
    if ($LASTEXITCODE -ne 0) { throw 'Could not initialize service file sharing.' }
    if ($LanSubnet) {
        foreach ($name in @('BiRD-HostOnly-LAN','BiRD-HostOnly-LAN-QUIC','BiRD-HostOnly-LAN-Echo')) {
            if (Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue) { throw "An existing firewall rule named $name needs administrator review before a fresh installation." }
        }
        New-NetFirewallRule -Name 'BiRD-HostOnly-LAN' -DisplayName 'BiRD Host Only local access' -Direction Inbound `
            -Action Allow -Profile Private,Domain -Protocol TCP -LocalPort $Port -RemoteAddress $LanSubnet -Program $executable `
            -EdgeTraversalPolicy Block | Out-Null
        $addedLanRules += 'BiRD-HostOnly-LAN'
        New-NetFirewallRule -Name 'BiRD-HostOnly-LAN-QUIC' -DisplayName 'BiRD Host Only local QUIC access' -Direction Inbound `
            -Action Allow -Profile Private,Domain -Protocol UDP -LocalPort $Port -RemoteAddress $LanSubnet -Program $executable `
            -EdgeTraversalPolicy Block | Out-Null
        $addedLanRules += 'BiRD-HostOnly-LAN-QUIC'
        New-NetFirewallRule -Name 'BiRD-HostOnly-LAN-Echo' -DisplayName 'BiRD local discovery echo' -Direction Inbound `
            -Action Allow -Profile Private,Domain -Protocol ICMPv4 -IcmpType 8 -RemoteAddress $LanSubnet `
            -EdgeTraversalPolicy Block | Out-Null
        $addedLanRules += 'BiRD-HostOnly-LAN-Echo'
    }
    $wgDll = Join-Path $hostDirectory 'wireguard.dll'
    if ($DisableWireGuard) {
        & $executable wg-configure --service --disable | Out-Null
    }
    elseif ($EnableWireGuard -or (Test-Path -LiteralPath $wgDll -PathType Leaf)) {
        if (!(Test-Path -LiteralPath $wgDll -PathType Leaf)) {
            throw 'EnableWireGuard requires official signed wireguard.dll in the Host package.'
        }
        $wgSig = Get-AuthenticodeSignature -LiteralPath $wgDll
        if ($wgSig.Status -ne 'Valid') {
            if ($EnableWireGuard) {
                throw "Refusing to enable WireGuard with invalid wireguard.dll signature ($($wgSig.Status))."
            }
        }
        else {
            if ($EnableWireGuard -or $WireGuardEndpointHost -or $WireGuardPort -ne 443) {
                $wgArgs = @('wg-configure', '--service', '--port', "$WireGuardPort")
                if ($WireGuardEndpointHost) { $wgArgs += @('--address', $WireGuardEndpointHost) }
                & $executable @wgArgs
                if ($LASTEXITCODE -ne 0) { throw 'Could not configure Host WireGuard.' }
            }
            Remove-NetFirewallRule -Name 'BiRD-WireGuard-UDP','BiRD-WireGuard-Resources' -ErrorAction SilentlyContinue
            New-NetFirewallRule -Name 'BiRD-WireGuard-UDP' -DisplayName "BiRD WireGuard UDP $WireGuardPort" -Direction Inbound `
                -Action Allow -Protocol UDP -LocalPort $WireGuardPort -EdgeTraversalPolicy Block | Out-Null
            New-NetFirewallRule -Name 'BiRD-WireGuard-Resources' -DisplayName 'BiRD WireGuard Resources (10.214.0.0/16)' -Direction Inbound `
                -Action Allow -Protocol TCP -LocalAddress '10.214.0.0/16' -RemoteAddress '10.214.0.0/16' -EdgeTraversalPolicy Block | Out-Null
            $addedLanRules += @('BiRD-WireGuard-UDP', 'BiRD-WireGuard-Resources')
        }
    }
    Start-Service -Name $serviceName
}
catch {
    foreach ($name in $addedLanRules) { Remove-NetFirewallRule -Name $name -ErrorAction SilentlyContinue }
    & (Join-Path ([Environment]::SystemDirectory) 'sc.exe') delete $serviceName | Out-Null
    throw
}
if ($PairingFile) { Export-Pairing }
if ($HostOnly) {
    Write-Output 'BiRD Host Only is running as a Windows service. Use the tray icon to finish Codex setup after signing in to Nest.'
    if ($LanSubnet) { Write-Output 'Local access and discovery are limited to the local subnet on Private/Domain networks. Public networks use Cloud access.' }
    return
}

$deadline = [DateTime]::UtcNow.AddSeconds(20)
do {
    foreach ($listener in Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue) {
        $worker = Get-Process -Id $listener.OwningProcess -ErrorAction SilentlyContinue
        if ($worker.SessionId -gt 0 -and $worker.Path -eq $executable) {
            Write-Output "BRD service is listening on $($ListenAddress):$Port."
            if (!$PairingFile) { Write-Output 'Run this installer with -PairingFile to export access.' }
            return
        }
    }
    Start-Sleep -Milliseconds 400
} while ([DateTime]::UtcNow -lt $deadline)
Write-Warning "Service installed. The console listener has not appeared yet. Check $root\State\service.log."
