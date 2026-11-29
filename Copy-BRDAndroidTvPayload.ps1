param([Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'android'
$manifest = Get-Content -LiteralPath (Join-Path $source 'payload-tv.json') -Raw | ConvertFrom-Json
$required = @('BiRD-Watcher-TV.apk','adb.exe','AdbWinApi.dll','AdbWinUsbApi.dll','libwinpthread-1.dll','NOTICE.txt','source.properties')
if ($manifest.format -ne 1 -or $manifest.package -cne 'com.bird.watcher.tv' -or $manifest.apk -cne $required[0] -or
    @($manifest.files).Count -ne $required.Count -or @($manifest.files.name | Select-Object -Unique).Count -ne $required.Count -or
    @($manifest.files | Where-Object { $_.name -cnotin $required -or $_.length -le 0 -or $_.sha256 -cnotmatch '^[A-F0-9]{64}$' }).Count) { throw 'Invalid pinned TV payload manifest.' }
foreach ($pin in $manifest.files) {
    $path = if ($pin.name -ceq $required[0]) { Join-Path $source $pin.name } else { Join-Path $Destination $pin.name }
    $file = Get-Item -LiteralPath $path
    if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.Length -ne $pin.length -or (Get-FileHash -LiteralPath $path).Hash -cne $pin.sha256) {
        throw ('TV payload checksum mismatch: ' + $pin.name)
    }
}
Copy-Item -LiteralPath (Join-Path $source $required[0]) -Destination $Destination -Force
Copy-Item -LiteralPath (Join-Path $source 'payload-tv.json') -Destination (Join-Path $Destination 'manifest-tv.json') -Force
Write-Output 'TV client packaged with exact checksums; shared ADB tools verified.'
