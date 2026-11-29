$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$exe = Join-Path $root 'dist\BetterRemoteDesktop-win-x64\brd.exe'
$testDirectory = Join-Path $root ('test-results\cli-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testDirectory -Force | Out-Null
$state = Join-Path $testDirectory 'state'
$connection = Join-Path $testDirectory 'connection.json'
$reserve = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
$reserve.Start(); $port = $reserve.LocalEndpoint.Port; $reserve.Stop()
& $exe init --state $state --port $port
if ($LASTEXITCODE) { throw 'Initialization failed.' }
& $exe export --state $state --address 127.0.0.1 --out $connection
if ($LASTEXITCODE) { throw 'Export failed.' }
$hostProcess = Start-Process -FilePath $exe -ArgumentList @('host','--state',('"'+$state+'"'),'--listen','127.0.0.1','--test-pattern') -WindowStyle Hidden -PassThru -RedirectStandardError (Join-Path $testDirectory 'host.log') -RedirectStandardOutput (Join-Path $testDirectory 'host.stdout')
try {
    $status = $null
    for ($attempt = 0; $attempt -lt 20; $attempt++) {
        Start-Sleep -Milliseconds 250
        $result = & $exe status --connection $connection --timeout 2
        if ($LASTEXITCODE -eq 0) { $status = $result | ConvertFrom-Json; break }
        if ($hostProcess.HasExited) { throw 'Host exited before readiness.' }
    }
    if (!$status.ok -or !$status.data.synthetic) { throw 'Separate-process status failed.' }
    $capture = & $exe screenshot --connection $connection --out (Join-Path $testDirectory 'screen.jpg') --width 960 --quality 60 | ConvertFrom-Json
    if ($LASTEXITCODE -or !$capture.ok -or $capture.data.width -ne 960 -or $capture.data.height -ne 540) { throw 'Screenshot failed.' }
    $rejected = & $exe click --connection $connection --x 10 --y 10 | ConvertFrom-Json
    if ($LASTEXITCODE -ne 1 -or $rejected.ok -or $rejected.error -notlike '*Input disabled*') { throw 'Synthetic host accepted input.' }
    $wrong = Get-Content $connection -Raw | ConvertFrom-Json
    $wrong.token = '0' * 64
    $wrongPath = Join-Path $testDirectory 'wrong-token.json'
    $wrong | ConvertTo-Json | Set-Content $wrongPath
    $auth = & $exe status --connection $wrongPath | ConvertFrom-Json
    if ($LASTEXITCODE -ne 1 -or $auth.ok -or $auth.error -notlike '*Authentication failed*') { throw 'Wrong credential accepted.' }
    $invalid = & $exe screenshot --connection $connection --out (Join-Path $testDirectory 'invalid.jpg') --width 0 | ConvertFrom-Json
    if ($LASTEXITCODE -ne 1 -or $invalid.ok) { throw 'Invalid width accepted.' }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    for ($index=0; $index -lt 5; $index++) {
        & $exe screenshot --connection $connection --out (Join-Path $testDirectory 'screen.jpg') --width 960 | Out-Null
        if ($LASTEXITCODE) { throw 'Repeated screenshot failed.' }
    }
    $hostProcess.Refresh()
    $summary = [ordered]@{
        success = $true
        tests = @('separate-process TLS CLI status','JPEG screenshot','synthetic input rejection','bad token rejection','invalid dimensions rejected','repeated CLI connections')
        environmentIntegrity = (whoami /groups | Select-String 'Mandatory Label').ToString().Trim()
        screenshot = $capture.data.path
        hostWorkingSetBytes = $hostProcess.WorkingSet64
        fiveScreenshotCommandsMs = $timer.ElapsedMilliseconds
    }
    $summary | ConvertTo-Json | Tee-Object -FilePath (Join-Path $testDirectory 'summary.json')
} finally {
    if (!$hostProcess.HasExited) { $hostProcess.Kill(); $hostProcess.WaitForExit() }
}
