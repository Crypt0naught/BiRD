[CmdletBinding()]
param([string]$EnrollmentFile, [string]$NestRelay, [switch]$CloudOnly, [switch]$EnableLocal, [string[]]$LanSubnet = @('LocalSubnet'))

$ErrorActionPreference = 'Stop'
if ($CloudOnly -and $EnableLocal) { throw 'Choose Cloud Only or Enable local connections.' }
$lock = [Threading.Mutex]::new($false, 'Global\BetterRemoteDesktop.HostOnlyDeploy')
$held = $false
try {
    try { $held = $lock.WaitOne([TimeSpan]::FromMinutes(1)) }
    catch [Threading.AbandonedMutexException] { $held = $true }
    if (!$held) { throw 'Another BiRD Host Only installation is running.' }
    # A normal upgrade preserves the existing installation mode, listener and
    # enrollment. It must also work when the previous host included a Viewer.
    $existing = Get-CimInstance Win32_Service -Filter "Name='BetterRemoteDesktop'"
    if ($existing -and !$EnrollmentFile -and !$CloudOnly) {
        $mode = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'BetterRemoteDesktop Service\State\host-only.json'
        if (Test-Path -LiteralPath $mode -PathType Leaf) {
            & (Join-Path $PSScriptRoot 'Install-BRDService.ps1') -HostOnlyTrayOnly
        }
        & (Join-Path $PSScriptRoot 'Update-BRDService.ps1') -HostPayloadOnly
        if ($EnableLocal) { & (Join-Path $PSScriptRoot 'Enable-BRDLocalNetwork.ps1') }
        return
    }
    $computer = Get-CimInstance Win32_ComputerSystem
    $kind = if ($computer.Model -match 'Virtual Machine|VMware|VirtualBox|KVM|QEMU|HVM domU') { 'vm' } else { 'physical' }
    $arguments = @{ HostOnly = $true; EnrollmentFile = $EnrollmentFile; DefaultMachineKind = $kind }
    if ($NestRelay) { $arguments.NestRelay = $NestRelay }
    # Workgroup computers also need a reachable listener. The firewall confines
    # this listener to the local subnet on Private/Domain profiles, never Public.
    if (!$CloudOnly) {
        $arguments.ListenAddress = '0.0.0.0'
        $arguments.LanSubnet = $LanSubnet
    }
    & (Join-Path $PSScriptRoot 'Install-BRDService.ps1') @arguments
}
finally {
    if ($held) { $lock.ReleaseMutex() }
    $lock.Dispose()
}
