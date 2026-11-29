#Requires -RunAsAdministrator
[CmdletBinding()]
param([switch]$Client, [switch]$Nest, [switch]$HostService, [string]$NestPublicAddress, [switch]$UseCaddy, [switch]$EnableAgentic, [switch]$EnableMediaHub)

$ErrorActionPreference = 'Stop'
if ((!$Client -and !$Nest) -or ($HostService -and !$Client)) { throw 'Select Client or Nest. The host service requires Client.' }
$programFiles = [Environment]::GetFolderPath('ProgramFiles')
$root = Join-Path $programFiles 'BiRD Suite'
$desktop = [Environment]::GetFolderPath('CommonDesktopDirectory')
if (!$desktop) { throw 'Windows did not provide the public desktop path.' }
New-Item -ItemType Directory -Path $root -Force | Out-Null
if ((Get-Item -LiteralPath $root).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'The BiRD Suite installation folder is linked.' }

function New-DesktopShortcut([string]$Name, [string]$Target, [string]$Arguments, [string]$Icon) {
    $shell = New-Object -ComObject WScript.Shell
    try {
        $shortcut = $shell.CreateShortcut((Join-Path $desktop "$Name.lnk"))
        try {
            $shortcut.TargetPath = $Target
            $shortcut.Arguments = $Arguments
            $shortcut.WorkingDirectory = Split-Path -Parent $Target
            $shortcut.IconLocation = "$Icon,0"
            $shortcut.Description = $Name
            $shortcut.Save()
        }
        finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shortcut) }
    }
    finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) }
}

if ($Client) {
    $clientPackage = Join-Path $PSScriptRoot 'Client'
    $clientPayload = Join-Path $clientPackage 'Tray\brd-client.exe'
    $hash = (Get-FileHash -LiteralPath $clientPayload).Hash
    $target = Join-Path $root 'Viewer'
    $installedClient = Join-Path $target 'brd-client.exe'
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    if ((Get-Item -LiteralPath $target).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'The viewer installation folder is linked.' }
    if ((Test-Path -LiteralPath $installedClient) -and
        ((Get-Item -LiteralPath $installedClient).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'The installed viewer is linked.' }
    if (!(Test-Path -LiteralPath $installedClient) -or (Get-FileHash -LiteralPath $installedClient).Hash -cne $hash) {
        $nonce = [Guid]::NewGuid().ToString('N')
        $stage = Join-Path $target ("brd-client.$nonce.pending")
        $backup = Join-Path $target ("brd-client.$nonce.previous")
        try {
            Copy-Item -LiteralPath $clientPayload -Destination $stage
            if ((Get-FileHash -LiteralPath $stage).Hash -cne $hash) { throw 'Client staging verification failed.' }
            if ([IO.File]::Exists($installedClient)) {
                try { [IO.File]::Replace($stage, $installedClient, $backup, $true) }
                catch {
                    if (![IO.File]::Exists($installedClient) -and [IO.File]::Exists($backup)) { [IO.File]::Move($backup, $installedClient) }
                    throw
                }
            }
            else { [IO.File]::Move($stage, $installedClient) }
        }
        finally {
            if ([IO.File]::Exists($stage)) { [IO.File]::Delete($stage) }
            if ([IO.File]::Exists($installedClient) -and [IO.File]::Exists($backup)) {
                try { [IO.File]::Delete($backup) } catch [IO.IOException] {} catch [UnauthorizedAccessException] {}
            }
        }
    }
    if ((Get-FileHash -LiteralPath $installedClient).Hash -cne $hash) { throw 'The installed client payload is invalid.' }
    New-DesktopShortcut 'BiRD' $installedClient '' $installedClient
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($installedClient).FileVersion
    Write-Output "BiRD Viewer $version installed. To load it, exit any running Viewer from its tray menu and open BiRD from the desktop."

    if ($HostService) {
        if (Get-Service -Name BetterRemoteDesktop -ErrorAction SilentlyContinue) {
            & (Join-Path $clientPackage 'Update-BRDService.ps1')
        }
        else {
            & (Join-Path $clientPackage 'Install-BRDService.ps1') -PackageDirectory $clientPackage
        }
    }
    $cleanup = Start-Process -FilePath $installedClient -ArgumentList '--prune-tray-history' -WindowStyle Hidden -PassThru -Wait
    $cleanup.Dispose()
}

if ($Nest) {
    $nestPackage = Join-Path $PSScriptRoot 'Nest'
    $downloads = Join-Path $nestPackage 'App\Downloads'
    New-Item -ItemType Directory -Path $downloads -Force | Out-Null
    $suiteViewer = Join-Path $PSScriptRoot 'Client\Tray\brd-client.exe'
    if (Test-Path -LiteralPath $suiteViewer -PathType Leaf) {
        Copy-Item -LiteralPath $suiteViewer -Destination $downloads -Force
    }
    elseif (!(Test-Path -LiteralPath (Join-Path $downloads 'brd-client.exe') -PathType Leaf)) {
        throw 'The Nest package is missing its viewer download.'
    }
    $nestExe = Join-Path $programFiles 'BRD Endpoint\App\brd-endpoint.exe'
    $service = Get-CimInstance Win32_Service -Filter "Name='BetterRemoteDesktopEndpoint'"
    if ($service) {
        $command = '"' + $nestExe + '" service '
        if (!$service.PathName.StartsWith($command, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'The Nest service name is already in use by another installation.'
        }
        & (Join-Path $nestPackage 'Install-BRDEndpoint.ps1') -UpdateOnly
        Write-Output 'BiRD Nest application updated; existing deployment settings retained.'
    }
    else {
        $nestArgs = @{}
        if ($NestPublicAddress) { $nestArgs.PublicDomain = $NestPublicAddress }
        if ($UseCaddy) { $nestArgs.UseCaddy = $true }
        if ($EnableAgentic) { $nestArgs.EnableAgentic = $true }
        if ($EnableMediaHub) { $nestArgs.EnableMediaHub = $true }
        & (Join-Path $nestPackage 'Install-BRDEndpoint.ps1') @nestArgs
    }

}
