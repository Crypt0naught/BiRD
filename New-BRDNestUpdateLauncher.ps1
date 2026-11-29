#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9A-Fa-f]{64}\z')][string]$Sha256,
    [string]$StageRoot,
    [switch]$VerifyOnly
)

$ErrorActionPreference = 'Stop'
$setup = Get-Item -LiteralPath $Installer
if ($setup.PSIsContainer -or ($setup.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    $setup.Name -notmatch '^BiRD-NestSetup-\d+\.\d+\.\d+-win-x64\.exe$') {
    throw 'Select the verified BiRD Nest Setup executable.'
}
if ((Get-FileHash -LiteralPath $setup.FullName -Algorithm SHA256).Hash -ine $Sha256) {
    throw 'Nest Setup does not match the expected SHA-256.'
}

if (!$StageRoot) { $StageRoot = [Environment]::GetFolderPath('MyDocuments') }
if (!$StageRoot) { throw 'Supply an existing staging directory with -StageRoot.' }
$root = Get-Item -LiteralPath $StageRoot
if ($root -isnot [IO.DirectoryInfo] -or ($root.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Select an existing staging directory for the Windows Run launcher.'
}
$stage = Join-Path $root.FullName ('NestLaunch-' + [Guid]::NewGuid().ToString('N').Substring(0, 10))
$launcher = Join-Path $stage 'Run.ps1'
$entry = Join-Path $stage 'Run.cmd'
$command = if ($entry -match '\s') { '"' + $entry + '"' } else { $entry }
# Keep the whole command comfortably within the Windows Run dialog's input limit.
if ($command.Length -gt 240) { throw 'The Windows profile path is too long for the Run dialog launcher.' }

$null = New-Item -ItemType Directory -Path $stage
$configuration = [ordered]@{
    installer = $setup.FullName
    sha256 = $Sha256.ToUpperInvariant()
    computer = $env:COMPUTERNAME
    verifyOnly = $VerifyOnly.IsPresent
}
[IO.File]::WriteAllText((Join-Path $stage 'release.json'), ($configuration | ConvertTo-Json -Compress))
[IO.File]::WriteAllText($launcher, @'
#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$release = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'release.json') -Raw | ConvertFrom-Json
$resultPath = Join-Path $PSScriptRoot 'result.json'
$report = [ordered]@{ state = 'checking'; computer = $env:COMPUTERNAME; verifyOnly = $release.verifyOnly; processId = $null; exitCode = $null; error = $null }

function Save-Result {
    $pending = $resultPath + '.pending'
    [IO.File]::WriteAllText($pending, ($report | ConvertTo-Json -Compress))
    if ([IO.File]::Exists($resultPath)) { [IO.File]::Replace($pending, $resultPath, [NullString]::Value) }
    else { [IO.File]::Move($pending, $resultPath) }
}

# Hold the launch lock while Setup is running so a repeated submission cannot start a second copy.
$lease = [IO.File]::Open((Join-Path $PSScriptRoot 'run.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    if ([IO.File]::Exists($resultPath) -and (Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json).state -eq 'complete') {
        $report = $null
        return
    }
    Save-Result
    if ($release.computer -ne $env:COMPUTERNAME) { throw 'This launcher belongs to a different computer.' }
    $setup = Get-Item -LiteralPath $release.installer
    if ($setup.PSIsContainer -or ($setup.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $setup.Name -notmatch '^BiRD-NestSetup-\d+\.\d+\.\d+-win-x64\.exe$') {
        throw 'Nest Setup no longer matches the staged release.'
    }
    $file = [IO.File]::OpenRead($setup.FullName)
    $hasher = [Security.Cryptography.SHA256]::Create()
    try { $digest = [BitConverter]::ToString($hasher.ComputeHash($file)).Replace('-', '') }
    finally { $hasher.Dispose(); $file.Dispose() }
    if ($digest -ine $release.sha256) { throw 'Nest Setup no longer matches the staged release.' }
    $arguments = if ($release.verifyOnly) { '--verify-payload' } else { '--install', '--nest' }
    $process = Start-Process -FilePath $setup.FullName -ArgumentList $arguments -Verb RunAs -WindowStyle Hidden -PassThru
    try {
        $report.state = 'started'
        $report.processId = $process.Id
        try { Save-Result } finally { $process.WaitForExit() }
        $report.exitCode = $process.ExitCode
        if ($process.ExitCode -ne 0) { throw "Nest Setup exited with code $($process.ExitCode)." }
        $report.state = 'complete'
    } finally { $process.Dispose() }
} catch {
    $report.state = 'failed'
    $report.error = $_.Exception.Message
} finally {
    try { if ($null -ne $report) { Save-Result } } finally { $lease.Dispose() }
}
if ($report.state -ne 'complete') { exit 1 }
'@)

$batch = @'
@echo off
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy RemoteSigned -File "%~dp0Run.ps1" > "%~dp0launcher.log" 2>&1
exit /b %ERRORLEVEL%
'@
[IO.File]::WriteAllText($entry, ($batch -replace '\r?\n', "`r`n") + "`r`n", [Text.Encoding]::ASCII)

[pscustomobject]@{
    runCommand = $command
    resultPath = Join-Path $stage 'result.json'
    logPath = Join-Path $stage 'launcher.log'
    verifyOnly = $VerifyOnly.IsPresent
}
