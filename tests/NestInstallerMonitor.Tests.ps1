$ErrorActionPreference = 'Stop'
$installer = Join-Path $PSScriptRoot '..\Install-BRDEndpoint.ps1'
$tokens=$null; $errors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile((Resolve-Path $installer),[ref]$tokens,[ref]$errors)
if($errors.Count){throw 'Installer syntax failed.'}
$function=$ast.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Close-NestMonitors'},$true)
if(!$function){throw 'Monitor guard is missing.'}
# Load only the actual guard, never execute the elevated installer or services.
. ([scriptblock]::Create($function.Extent.Text))
Add-Type @'
public sealed class NestProcessFixture {
 public int Id {get;set;}
 public string Path {get;set;}
 public bool HasExited {get;set;}
 public System.IntPtr MainWindowHandle {get;set;}
 public NestProcessFixture() { MainWindowHandle = new System.IntPtr(1); }
 public bool CloseResult = true, WaitResult = true;
 public int Closed, Waited, WaitBudget;
 public bool CloseMainWindow() { Closed++; return CloseResult; }
 public bool WaitForExit(int milliseconds) { Waited++; WaitBudget=milliseconds; if(WaitResult)HasExited=true; return WaitResult; }
}
'@
$expected='C:\Program Files\BRD Endpoint\App\brd-endpoint.exe'
function Fake([int]$id,[string]$path=$expected){[NestProcessFixture]@{Id=$id;Path=$path}}
function Check([bool]$value,[string]$label){if(!$value){throw "FAILED: $label"};Write-Output "PASS: $label"}
$monitor=Fake 10
$service=Fake 20; $service.MainWindowHandle=[IntPtr]::Zero
$other=Fake 30 'C:\OtherNest\brd-endpoint.exe'
Close-NestMonitors -Executable $expected -ServiceProcessId 20 -Processes @($service,$other,$monitor) | Out-Null
Check ($monitor.Closed -eq 1 -and $monitor.Waited -eq 1 -and $monitor.HasExited) 'installed monitor closes normally and finishes before replacement'
Check ($monitor.WaitBudget -eq 15000) 'monitor shutdown has a bounded wait'
Check ($service.Closed -eq 0 -and $other.Closed -eq 0) 'service worker and other Nest installation are untouched'
$already=Fake 40; $already.HasExited=$true
Close-NestMonitors -Executable $expected -ServiceProcessId 20 -Processes @($already) | Out-Null
Check ($already.Closed -eq 0) 'exited process is harmless'
$case=Fake 50 ($expected.ToUpperInvariant())
Close-NestMonitors -Executable $expected -ServiceProcessId 20 -Processes @($case) | Out-Null
Check ($case.Closed -eq 1) 'Windows executable path comparison is case insensitive'
foreach($kind in @('no-window','refused','timeout','unknown-path')){
 $blocked=Fake 60
 switch($kind){
  'no-window' {$blocked.MainWindowHandle=[IntPtr]::Zero}
  'refused' {$blocked.CloseResult=$false}
  'timeout' {$blocked.WaitResult=$false}
  'unknown-path' {$blocked.Path=$null}
 }
 $rejected=$false
 try{Close-NestMonitors -Executable $expected -ServiceProcessId 20 -Processes @($blocked) | Out-Null}catch{$rejected=$true}
 Check $rejected "replacement is blocked for $kind"
}
$source=Get-Content -LiteralPath $installer -Raw
$normal=$source.IndexOf('# Also covers upgrades launched by the setup package')
$guard=$source.IndexOf('Close-NestMonitors -Executable $exe',$normal)
$protect=$source.IndexOf('Protect-Directory $root',$normal)
Check ($normal -gt 0 -and $guard -gt $normal -and $guard -lt $protect) 'install/update guard runs before directory or file mutation'
$remove=$source.IndexOf('if ($Remove) {')
$removeGuard=$source.IndexOf('Close-NestMonitors -Executable $exe',$remove)
$removeStop=$source.IndexOf('Stop-Service',$remove)
Check ($removeGuard -gt $remove -and $removeGuard -lt $removeStop) 'removal also closes the monitor before stopping services'
Check ($function.Extent.Text -notmatch '(?i)\.Kill\(|Stop-Process|taskkill') 'guard never forcibly terminates a process'
$suite=Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\Install-BRDSuite.ps1') -Raw
Check ($suite.Contains("'Install-BRDEndpoint.ps1') -UpdateOnly")) 'suite upgrades call the guarded endpoint installer instead of skipping Nest'
Check ($source.Contains('if (!$UpdateOnly) {') -and $source.Contains('UpdateOnly preserves the registered service arguments.')) 'update mode rejects replacement service settings and guards service reconfiguration'
$workerWait=$source.IndexOf('$oldWorker.WaitForExit(15000)')
$payloadCopy=$source.IndexOf("Copy-Item -Path (Join-Path `$PSScriptRoot 'App\*')")
Check ($workerWait -gt 0 -and $workerWait -lt $payloadCopy) 'old service worker exit is checked before application copying'
foreach($script in @($installer,(Join-Path $PSScriptRoot '..\Install-BRDSuite.ps1'))){
 $scriptTokens=$null; $scriptErrors=$null
 [Management.Automation.Language.Parser]::ParseFile((Resolve-Path $script),[ref]$scriptTokens,[ref]$scriptErrors) | Out-Null
 Check ($scriptErrors.Count -eq 0) ('installer syntax: '+[IO.Path]::GetFileName($script))
}
Write-Output 'Nest installer monitor regression checks passed.'
