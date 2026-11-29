param(
    [Parameter(Mandatory=$true)][string]$DeviceAddress,
    [string]$PairAddress,
    [string]$Apk,
    [string]$Adb,
    [switch]$Launch
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
if ($DeviceAddress -notmatch '^[a-zA-Z0-9.\-]+:\d{1,5}$') { throw 'Use the TV IP address and connection port, for example 192.168.1.50:37123.' }
if (!$Adb) {
    $command = Get-Command adb.exe -ErrorAction SilentlyContinue
    if ($command) { $Adb = $command.Source }
    else {
        foreach ($paths in @((Join-Path $projectRoot '.tools/paths.json'),(Join-Path (Split-Path $projectRoot -Parent) 'BiRD-Watcher-Android/.tools/paths.json'))) {
            if (Test-Path -LiteralPath $paths) { $Adb = (Get-Content -LiteralPath $paths -Raw | ConvertFrom-Json).Adb; break }
        }
    }
}
if (!$Adb -or !(Test-Path -LiteralPath $Adb)) { throw 'Install Android SDK Platform-Tools, or supply -Adb with the full path to adb.exe.' }
if (!$Apk) {
    $latest = Join-Path $projectRoot 'build/latest-build.json'
    if (!(Test-Path -LiteralPath $latest)) { throw 'Build the TV APK first or supply -Apk with its full path.' }
    $Apk = (Get-Content -LiteralPath $latest -Raw | ConvertFrom-Json).Apk
}
if (!(Test-Path -LiteralPath $Apk)) { throw 'The APK file does not exist.' }
if ($PairAddress) {
    if ($PairAddress -notmatch '^[a-zA-Z0-9.\-]+:\d{1,5}$') { throw 'Use the pairing dialog IP address and pairing port.' }
    # adb prompts for the one-time code. Do not save it in scripts or build metadata.
    & $Adb pair $PairAddress
    if ($LASTEXITCODE) { throw 'Pairing failed. Keep the pairing dialog open and try again.' }
}
& $Adb connect $DeviceAddress
if ($LASTEXITCODE) { throw 'Cannot connect to the TV. Check its connection address and local network.' }
$state = & $Adb -s $DeviceAddress get-state
if ($LASTEXITCODE -or $state -ne 'device') { throw 'Approve debugging on the intended TV before installing.' }
& $Adb -s $DeviceAddress install -r $Apk
if ($LASTEXITCODE) { throw 'TV installation failed.' }
if ($Launch) {
    & $Adb -s $DeviceAddress shell am start -n com.bird.watcher.tv/.MainActivity
    if ($LASTEXITCODE) { throw 'Installed, but could not launch. Open BiRD Watcher TV from the TV launcher.' }
}
Write-Output 'BiRD Watcher TV is installed. You can turn off wireless debugging after installation.'
