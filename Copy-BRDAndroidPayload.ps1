param(
    [Parameter(Mandatory)][string]$Destination,
    [string]$PlatformToolsDirectory,
    [switch]$Offline
)
$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'android'
$manifestPath = Join-Path $source 'payload.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
& (Join-Path $PSScriptRoot 'Test-BRDAndroidPackage.ps1') -ApkPath (Join-Path $source 'BiRD-Watcher.apk')
$required = @('BiRD-Watcher.apk','adb.exe','AdbWinApi.dll','AdbWinUsbApi.dll','libwinpthread-1.dll','NOTICE.txt','source.properties')
if ($manifest.format -ne 1 -or $manifest.package -cne 'com.bird.watcher' -or $manifest.apk -cne 'BiRD-Watcher.apk' -or
    @($manifest.files).Count -ne $required.Count -or @($manifest.files.name | Select-Object -Unique).Count -ne $required.Count -or
    @($manifest.files | Where-Object { $_.name -cnotin $required -or $_.length -le 0 -or $_.length -gt 67108864 -or $_.sha256 -cnotmatch '^[A-F0-9]{64}$' }).Count) {
    throw 'Invalid pinned Android payload manifest.'
}
if (!$PlatformToolsDirectory) {
    $cache = Join-Path $PSScriptRoot '.tools\android'
    $archive = Join-Path $cache 'platform-tools_r37.0.2-win.zip'
    if (!(Test-Path -LiteralPath $archive -PathType Leaf)) {
        if ($Offline) { throw 'Offline Android packaging needs -AndroidToolsPath or the pinned platform-tools cache.' }
        if ($manifest.adbArchiveUrl -cne 'https://dl.google.com/android/repository/platform-tools_r37.0.2-win.zip') { throw 'Unexpected Android tools source.' }
        New-Item -ItemType Directory -Path $cache -Force | Out-Null
        $pending = $archive + '.' + [guid]::NewGuid().ToString('N') + '.partial'
        try {
            Invoke-WebRequest -Uri $manifest.adbArchiveUrl -OutFile $pending -TimeoutSec 180 -UseBasicParsing
            if ((Get-FileHash -LiteralPath $pending).Hash -cne $manifest.adbArchiveSha256) { throw 'Android tools archive checksum mismatch.' }
            Move-Item -LiteralPath $pending -Destination $archive
        } finally { if (Test-Path -LiteralPath $pending -PathType Leaf) { Remove-Item -LiteralPath $pending } }
    }
    if ((Get-FileHash -LiteralPath $archive).Hash -cne $manifest.adbArchiveSha256) { throw 'Cached Android tools checksum mismatch.' }
    $expanded = Join-Path $cache 'expanded-r37.0.2'
    $PlatformToolsDirectory = Join-Path $expanded 'platform-tools'
    if (!(Test-Path -LiteralPath $PlatformToolsDirectory -PathType Container)) { Expand-Archive -LiteralPath $archive -DestinationPath $expanded }
}
# Pin every file before writing any package output. No SDK credentials or private adb keys are copied.
$inputs = @{}
foreach ($pin in $manifest.files) {
    $path = if ($pin.name -ceq 'BiRD-Watcher.apk') { Join-Path $source $pin.name } else { Join-Path $PlatformToolsDirectory $pin.name }
    $file = Get-Item -LiteralPath $path
    if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.Length -ne $pin.length -or
        (Get-FileHash -LiteralPath $path).Hash -cne $pin.sha256) { throw ('Android payload checksum mismatch: ' + $pin.name) }
    $inputs[$pin.name] = $path
}
New-Item -ItemType Directory -Path $Destination -Force | Out-Null
foreach ($name in $required) { Copy-Item -LiteralPath $inputs[$name] -Destination (Join-Path $Destination $name) -Force }
Copy-Item -LiteralPath $manifestPath -Destination (Join-Path $Destination 'manifest.json') -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ANDROID-INSTALL.md') -Destination $Destination -Force
if (Test-Path -LiteralPath (Join-Path $source 'payload-tv.json')) { & (Join-Path $PSScriptRoot 'Copy-BRDAndroidTvPayload.ps1') -Destination $Destination }
Write-Output 'Android client, bounded ADB runtime and license notices packaged with exact checksums.'
