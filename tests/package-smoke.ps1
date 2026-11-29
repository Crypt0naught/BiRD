#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$Client,
    [Parameter(Mandatory)][string]$ClientInstaller,
    [Parameter(Mandatory)][string]$HostInstaller,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [long]$UpdateSequence = 0
)
$ErrorActionPreference = 'Stop'
$Client = (Resolve-Path -LiteralPath $Client).Path
$ClientInstaller = (Resolve-Path -LiteralPath $ClientInstaller).Path
$HostInstaller = (Resolve-Path -LiteralPath $HostInstaller).Path
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'Choose a new output directory for cold-start testing.' }
New-Item -ItemType Directory -Path $output | Out-Null
$results = [Collections.Generic.List[object]]::new()

function Invoke-Check([string]$Name, [string]$File, [string[]]$Arguments, [int]$Expected, [string]$Cache) {
    $start = [Diagnostics.ProcessStartInfo]::new($File)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $start.Environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = $Cache
    # The self-contained packages must not depend on a machine-wide SDK/runtime.
    $start.Environment['DOTNET_ROOT'] = Join-Path $output 'no-runtime'
    $start.Environment['DOTNET_ROOT_X64'] = Join-Path $output 'no-runtime'
    $start.Environment['DOTNET_MULTILEVEL_LOOKUP'] = '0'
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(30000)) { $process.Kill(); throw "$Name timed out." }
        $watch.Stop()
        $stdout.GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $output "$Name.stdout.log")
        $stderr.GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $output "$Name.stderr.log")
        $row = [pscustomobject]@{name=$Name;exitCode=$process.ExitCode;expected=$Expected;passed=($process.ExitCode -eq $Expected);milliseconds=$watch.ElapsedMilliseconds}
        $results.Add($row)
        $results | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'results.json')
        if (!$row.passed) { throw "$Name exited with $($process.ExitCode); expected $Expected. See the captured logs." }
        "PASS $Name"
    } finally { $process.Dispose() }
}

$before = @($Client,$ClientInstaller,$HostInstaller | ForEach-Object { Get-FileHash -LiteralPath $_ -Algorithm SHA256 })
foreach ($phase in 'cold','warm') {
    # An unsigned candidate deliberately reports update support disabled (exit 1).
    $probeExit = if ($UpdateSequence -gt 0) { 0 } else { 1 }
    Invoke-Check "client-$phase" $Client @('--update-probe',"$UpdateSequence") $probeExit (Join-Path $output 'client-cache')
    Invoke-Check "client-installer-$phase" $ClientInstaller @('--verify-payload') 0 (Join-Path $output 'client-installer-cache')
    Invoke-Check "host-installer-$phase" $HostInstaller @('--verify-payload') 0 (Join-Path $output 'host-installer-cache')
}

# Nest appends a ticket after the single-file bundle. Exercise that format without
# enrollment, installing services, or using real credentials.
$valid = Join-Path $output 'host-ticket-fixture.exe'
$invalid = Join-Path $output 'host-invalid-ticket-fixture.exe'
try {
    foreach ($fixture in @(@{path=$valid;length=2},@{path=$invalid;length=0})) {
        Copy-Item -LiteralPath $HostInstaller -Destination $fixture.path
        $stream = [IO.File]::Open($fixture.path,[IO.FileMode]::Append,[IO.FileAccess]::Write)
        try {
            $stream.Write([Text.Encoding]::UTF8.GetBytes('{}'))
            $stream.Write([BitConverter]::GetBytes([int]$fixture.length))
            $stream.Write([Text.Encoding]::UTF8.GetBytes('BiRD deployment ticket v1'))
        } finally { $stream.Dispose() }
    }
    Invoke-Check 'host-ticket-envelope' $valid @('--verify-payload') 0 (Join-Path $output 'ticket-cache')
    Invoke-Check 'host-invalid-ticket-envelope' $invalid @('--verify-payload') 1 (Join-Path $output 'ticket-cache')
} finally {
    foreach ($file in @($valid,$invalid)) { if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file -Force } }
}
foreach ($item in $before) {
    if ((Get-FileHash -LiteralPath $item.Path -Algorithm SHA256).Hash -cne $item.Hash) { throw 'A candidate changed during testing.' }
}
$before | Select-Object Path,Hash | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'candidate-hashes.json')
"Passed $($results.Count) package smoke checks. Installation and interactive sessions require a test machine."
