$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$tokens = $null; $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'Update-BRDService.ps1'), [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw 'Updater syntax failed' }
$native = $ast.Find({param($node) $node -is [Management.Automation.Language.StringConstantExpressionAst] -and
    $node.Value -like '*public static class BrdUpdateConsole*'}, $true)
if (!$native) { throw 'Native readiness helper missing' }
Add-Type -TypeDefinition $native.Value
$wait = $ast.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Wait-Ready'}, $true)
. ([scriptblock]::Create($wait.Extent.Text))
$listener = New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback, 0)
try {
    $listener.Start()
    $port = $listener.LocalEndpoint.Port
    if ([BrdUpdateConsole]::ListeningProcesses($port) -notcontains $PID) { throw 'Native IPv4 owner lookup failed' }
    Write-Output 'PASS native IPv4 lookup identifies the actual listening process'
    $hostExe = (Get-Process -Id $PID).Path
    if ([BrdUpdateConsole]::Ready('C:\Unrelated\brd.exe', $port)) { throw 'An unrelated executable passed readiness' }
    Write-Output 'PASS unrelated listener cannot satisfy Host readiness'
    $session = (Get-Process -Id $PID).SessionId
    if ($session -eq [BrdUpdateConsole]::WTSGetActiveConsoleSessionId()) {
        if (![BrdUpdateConsole]::Ready($hostExe, $port)) { throw 'Active-session listener was not recognized' }
        function Wait-Service { param($Status) }
        function Get-NetTCPConnection { throw 'Readiness must not depend on the CIM provider' }
        $hostOnly = $false
        $timer = [Diagnostics.Stopwatch]::StartNew()
        Wait-Ready
        if ($timer.ElapsedMilliseconds -gt 1500) { throw 'Readiness delayed a working listener' }
        Write-Output 'PASS actual readiness function succeeds independently of the NetTCPIP CIM provider'
    }
    $listener.Stop()
    if ([BrdUpdateConsole]::ListeningProcesses($port) -contains $PID) { throw 'Closed listener still appears ready' }
    Write-Output 'PASS a stopped listener is not reported ready'
    if ([Net.Sockets.Socket]::OSSupportsIPv6) {
        $listener = New-Object Net.Sockets.TcpListener([Net.IPAddress]::IPv6Loopback, 0)
        $listener.Start()
        if ([BrdUpdateConsole]::ListeningProcesses($listener.LocalEndpoint.Port) -notcontains $PID) { throw 'Native IPv6 owner lookup failed' }
        Write-Output 'PASS native IPv6 lookup identifies the actual listening process'
    }
} finally { $listener.Stop() }
