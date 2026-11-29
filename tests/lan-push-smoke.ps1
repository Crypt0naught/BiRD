$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '../test-results/lan-push-fixture'
New-Item -ItemType Directory -Path $root -Force | Out-Null
$source = Join-Path $root 'fixture.exe'
[IO.File]::WriteAllBytes($source, [byte[]](1..128))
$networkRoot = Join-Path $root ([Guid]::NewGuid().ToString('N'))
$script = Get-Content (Join-Path $PSScriptRoot '../src/BetterRemoteDesktop.Endpoint/Push-LanHost.ps1') -Raw
$script = $script -replace '(?m)^    [$]share =.*$', '    $share = $env:BIRD_LAN_FIXTURE'
$script = $script -replace '(?m)^    [$]drive = New-PSDrive.*$', '    $drive = [pscustomobject]@{Name=$name}'
$script = $script -replace '(?m)^    [$]remoteFolder =.*$', '    $remoteFolder = Join-Path $share $relative'
$mocks = @'
function New-CimSessionOption { [pscustomobject]@{} }
function New-CimSession { [pscustomobject]@{} }
function Get-CimInstance {
    param($ClassName)
    if ($ClassName -eq 'Win32_OperatingSystem') { return [pscustomobject]@{WindowsDirectory=$env:BIRD_LAN_FIXTURE} }
    if ($ClassName -eq 'Win32_Service') { return [pscustomobject]@{State='Running'} }
    throw 'Unexpected class in deployment fixture.'
}
function Invoke-CimMethod {
    param($Arguments)
    $encoded = $Arguments.CommandLine.Split(' ')[-1]
    $decoded = [Text.Encoding]::Unicode.GetString([Convert]::FromBase64String($encoded))
    if (!$decoded.Contains('--quiet')) { throw 'Remote installer must be quiet.' }
    if ($decoded.Contains('fixture-password')) { throw 'Credentials leaked into a command line.' }
    [IO.File]::WriteAllText((Join-Path $uncFolder 'exit.txt'),'0')
    [pscustomobject]@{ReturnValue=0}
}
function Remove-CimSession { }
function Remove-PSDrive { }
'@
$launch = [Diagnostics.ProcessStartInfo]::new((Join-Path $env:WINDIR 'System32/WindowsPowerShell/v1.0/powershell.exe'))
$launch.UseShellExecute=$false; $launch.CreateNoWindow=$true
$launch.RedirectStandardInput=$true; $launch.RedirectStandardOutput=$true; $launch.RedirectStandardError=$true
$launch.Environment['PSModulePath'] = Join-Path $env:WINDIR 'System32/WindowsPowerShell/v1.0/Modules'
$launch.Environment['BIRD_LAN_FIXTURE'] = [IO.Path]::GetFullPath($networkRoot)
foreach ($argument in @('-NoProfile','-NonInteractive','-OutputFormat','Text','-EncodedCommand',[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($mocks+[Environment]::NewLine+$script)))) { $launch.ArgumentList.Add($argument) }
$process = [Diagnostics.Process]::Start($launch)
$process.StandardInput.WriteLine((@{address='192.0.2.40';username='FixtureAdmin';password='fixture-password';package=[IO.Path]::GetFullPath($source)} | ConvertTo-Json -Compress))
$process.StandardInput.Close()
$stdout=$process.StandardOutput.ReadToEndAsync(); $stderr=$process.StandardError.ReadToEndAsync()
if (!$process.WaitForExit(30000)) { $process.Kill(); throw 'Deployment fixture timed out.' }
$text=$stdout.GetAwaiter().GetResult(); $errors=$stderr.GetAwaiter().GetResult()
if ($process.ExitCode -ne 0) { throw ($text+$errors) }
if ($text.Contains('fixture-password')) { throw 'Password leaked into progress output.' }
$updates=@($text.Trim().Split([char]10) | ForEach-Object { $_ | ConvertFrom-Json })
foreach ($stage in @('Connecting','Connected','Transferring','Installing','Verifying','Succeeded')) {
    if ($stage -notin $updates.stage) { throw ('Missing stage: '+$stage) }
    Write-Output ('PASS deployment stage '+$stage)
}
Write-Output 'PASS quiet installation and credential privacy with mocked Windows management'
$process.Dispose()
