$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $powershell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    try {
        Start-Process -FilePath $powershell -Verb RunAs -WindowStyle Hidden -ArgumentList @(
            '-NoProfile', '-ExecutionPolicy', 'RemoteSigned', '-File', ('"' + $PSCommandPath + '"'))
    }
    catch [System.ComponentModel.Win32Exception] { if ($_.Exception.NativeErrorCode -ne 1223) { throw } }
    return
}

$programFiles = [Environment]::GetFolderPath('ProgramFiles')
$endpoint = Join-Path $programFiles 'BRD Endpoint\App\brd-endpoint.exe'
$state = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'BRD Endpoint'
$port = 47992
$service = Get-CimInstance Win32_Service -Filter "Name='BetterRemoteDesktopEndpoint'"
$expected = '"' + $endpoint + '" service '
if (!$service -or !$service.PathName.StartsWith($expected, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The expected BiRD Nest service is not installed.'
}
if ($service.PathName -match '(?:^|\s)--state\s+(?:"([^"]+)"|(\S+))') {
    $state = if ($Matches[1]) { $Matches[1] } else { $Matches[2] }
}
if ($service.PathName -match '(?:^|\s)--admin-port\s+(\d+)(?:\s|$)') { $port = [int]$Matches[1] }
if ($port -lt 1 -or $port -gt 65535) { throw 'The installed Nest administration port is invalid.' }
& $endpoint monitor --state $state --admin-port $port
exit $LASTEXITCODE
