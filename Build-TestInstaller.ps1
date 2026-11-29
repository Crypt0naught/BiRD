param([string]$DotnetPath,[string]$AndroidToolsPath)
$ErrorActionPreference = 'Stop'
if (!$DotnetPath) {
    $localSdk = Join-Path (Split-Path $PSScriptRoot -Parent) 'BiRD-Grant-Access/.tools/dotnet/dotnet.exe'
    $DotnetPath = if (Test-Path -LiteralPath $localSdk) { $localSdk } else { (Get-Command dotnet -ErrorAction Stop).Source }
}
if (!$AndroidToolsPath) {
    $localTools = Join-Path (Split-Path $PSScriptRoot -Parent) 'BiRD-Nest-Android/test-results/AndroidPayload'
    if (Test-Path -LiteralPath (Join-Path $localTools 'adb.exe')) { $AndroidToolsPath = $localTools }
}
$destination = Join-Path $PSScriptRoot 'dist/Nest-Android-Installer'
$env:DOTNET_CLI_HOME = Join-Path (Split-Path $PSScriptRoot -Parent) '.dotnet'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$offlineConfig = Join-Path $PSScriptRoot 'NuGet.Offline.Config'
'<configuration><packageSources><clear /></packageSources><auditSources><clear /></auditSources></configuration>' | Set-Content -LiteralPath $offlineConfig
& $DotnetPath publish (Join-Path $PSScriptRoot 'src/BetterRemoteDesktop.Endpoint/BetterRemoteDesktop.Endpoint.csproj') -c Release -r win-x64 --self-contained true --configfile $offlineConfig -p:NuGetAudit=false -p:DebugType=none -p:OutputType=WinExe -o $destination -v minimal
if ($LASTEXITCODE) { throw 'Nest installer publication failed.' }
& (Join-Path $PSScriptRoot 'Copy-BRDAndroidPayload.ps1') -Destination (Join-Path $destination 'Android') -PlatformToolsDirectory $AndroidToolsPath -Offline
@'
@echo off
start "" "%~dp0brd-endpoint.exe" android-install
'@ | Set-Content -LiteralPath (Join-Path $destination 'Launch-Nest-Installer.cmd') -Encoding ascii
@'
BiRD Nest Android installer — TV test package

Double-click Launch-Nest-Installer.cmd.

1. Enable Wireless debugging on the TV. Open Pair using pairing code.
2. In Nest, choose Wi-Fi pairing. Select the device's Pairing entry, enter its
   six-digit code and click Pair.
3. Select its Connect entry, or enter the IP and port shown on the main Wireless
   debugging screen, and click Connect. This is a different port from pairing.
4. Select the device labeled Android TV and click Install TV client.
5. Open BiRD Watcher TV on the Chromecast and sign in to Nest.

TV APK 0.1.3 is included. Phone APK 0.1.7 is independently included. The installer
will not downgrade an existing newer phone app or uninstall a conflicting app.

This opens the same Android dialog used by Nest. It does not start a Nest
server, replace your installed Nest, or change its accounts or configuration.
Wi-Fi discovery, pairing and installation still need a real-device test.
The TV client supports 1, 4 and 9 desktops; nine-stream performance depends on
the TV's decoder capacity and is not yet verified on a Chromecast.
'@ | Set-Content -LiteralPath (Join-Path $destination 'START-HERE.txt') -Encoding utf8
Write-Output $destination
