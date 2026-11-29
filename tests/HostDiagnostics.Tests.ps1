$ErrorActionPreference='Stop'
$source=Join-Path $PSScriptRoot '..\Read-BRDHostDiagnostics.ps1'
$tokens=$null;$errors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile((Resolve-Path $source),[ref]$tokens,[ref]$errors)
if($errors.Count){throw 'Collector syntax failed.'}
$body=$ast.EndBlock.Extent.Text.Replace("[Environment]::GetFolderPath('ProgramFiles')",'$FixtureProgramFiles')
$fixture=Join-Path ([IO.Path]::GetTempPath()) ('bird-diagnostics-fixture-'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
try{
 $fixtureProgram=Join-Path $fixture 'ProgramFiles'
 $hostDir=Join-Path $fixtureProgram 'BetterRemoteDesktop Service\Host'
 $stateDir=Join-Path $fixtureProgram 'BetterRemoteDesktop Service\State'
 New-Item -ItemType Directory -Path $hostDir,$stateDir | Out-Null
 foreach($name in @('brd.exe','brd.dll','brd.runtimeconfig.json','hostfxr.dll','hostpolicy.dll','coreclr.dll')){Set-Content -LiteralPath (Join-Path $hostDir $name) -Value 'synthetic binary fixture'}
 $secret='CANARY-not-hex-private-value-with \"escaped\" spaces'
 @{port=47990;fingerprint=('A'*64);token=$secret;password=$secret} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $stateDir 'host.json')
 @{endpoints=@(@{name='Fixture';hostId='fixture-host';url='wss://relay.example.test/relay';key=$secret})} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $stateDir 'cloud.json')
 $logLines=@(1..125 | ForEach-Object {"Service: historical fixture line $_"})+@(('Service: '+('x'*6000)),'Service: codec unavailable',('worker failed: {"token":"'+$secret+'","password":"'+$secret+'","secret":"'+$secret+'","key":"'+$secret+'"} Bearer CANARY-bearer-value'))
 Set-Content -LiteralPath (Join-Path $stateDir 'service.log') -Value $logLines
 & {
  param($Body,$FixtureProgramFiles,$HostDir,$StateDir,$Secret,$Fixture)
  $script:queries=0
  function Get-CimInstance {
   param([string]$ClassName,[string]$Filter)
   $script:queries++
   if($ClassName -eq 'Win32_Service'){
    if($script:failServiceQuery){throw 'Synthetic service query failure.'}
    return [pscustomobject]@{State='Stopped';DisplayName='Better Remote Desktop';ProcessId=0;ExitCode=1067;ServiceSpecificExitCode=42;StartName='LocalSystem';StartMode='Auto';PathName=('"'+(Join-Path $HostDir 'brd.exe')+'" service-run --listen 127.0.0.1 --token "'+$Secret+'"')}
   }
   if($ClassName -eq 'Win32_Process'){return @()}
   throw 'Unexpected fixture query.'
  }
  function Get-NetTCPConnection {param($State,$LocalPort) return @()}
  function Get-WinEvent {
   param($FilterHashtable,$MaxEvents)
   if($FilterHashtable.LogName -eq 'System'){
    if($script:emptyScm){Write-Error -Message 'Synthetic empty event window.' -ErrorId NoMatchingEventsFound;return}
    $result=@(1..26 | ForEach-Object {[pscustomobject]@{ProviderName='Service Control Manager';TimeCreated=[DateTime]::UtcNow;Id=7036;Properties=@([pscustomobject]@{Value='Better Remote Desktop'});Message=('Better Remote Desktop stopped {"password":"'+$Secret+'"}')}})
    $result+=[pscustomobject]@{ProviderName='Service Control Manager';TimeCreated=[DateTime]::UtcNow;Id=7031;Properties=@([pscustomobject]@{Value='BetterRemoteDesktop-other'});Message='UNRELATED_SERVICE_MARKER'}
    $result+=[pscustomobject]@{ProviderName='DeviceSetupManager';TimeCreated=[DateTime]::UtcNow;Id=131;Properties=@([pscustomobject]@{Value='Better Remote Desktop'});Message='UNRELATED_METADATA_MARKER'}
    return $result
   }
   return [pscustomobject]@{ProviderName='.NET Runtime';TimeCreated=[DateTime]::UtcNow;Id=1026;Message=('brd.exe failed {"access_token":"'+$Secret+'"} Bearer CANARY-bearer-value')}
  }
  $ExpectedComputer=$env:COMPUTERNAME
  $OutputFile=Join-Path $Fixture 'report.json'
  . ([scriptblock]::Create($Body)) -ExpectedComputer $ExpectedComputer -OutputFile $OutputFile | Out-Null
  $json=Get-Content -LiteralPath $OutputFile -Raw
  $report=$json | ConvertFrom-Json
  if($report.service.state -ne 'Stopped' -or $report.hostIdentity.port -ne 47990 -or $report.cloudEnrollments[0].hostId -ne 'fixture-host'){throw 'Required diagnostic metadata was lost.'}
  Write-Output 'PASS synthetic collection retains service, port and enrollment identity metadata'
  if($report.service.exitCode -ne 1067 -or $report.service.serviceSpecificExitCode -ne 42){throw 'Service exit codes were lost.'}
  Write-Output 'PASS stopped-service exit codes are captured independently of process presence'
  if($report.serviceLog.Count -ne 120 -or $report.serviceLog -notcontains 'Service: codec unavailable' -or !$report.serviceLogMetadata.olderLinesOmitted -or $report.serviceLogMetadata.longLinesTruncated -ne 1 -or $report.serviceLogMetadata.keywordFiltered){throw 'Service log completeness or bounds were misreported.'}
  Write-Output 'PASS all selected service-log lines including Service messages retain honest line and character bounds'
  if($report.serviceControlManager.Count -ne 24 -or $report.serviceControlManagerMetadata.matchingEvents -ne 26 -or !$report.serviceControlManagerMetadata.matchingEventsOmitted -or $json.Contains('UNRELATED_') -or $report.serviceControlManager[0].id -ne 7036 -or !$report.serviceControlManager[0].utc){throw 'SCM selection or bounds failed.'}
  Write-Output 'PASS bounded SCM events select exact service properties and exclude unrelated metadata events'
  if($json.Contains('CANARY') -or $json.Contains('--token')){throw 'Private data escaped redaction.'}
  Write-Output 'PASS quoted JSON credentials, bearer values and unrecognized service arguments are omitted'
  $acl=Get-Acl -LiteralPath $OutputFile
  $allowed=@([Security.Principal.WindowsIdentity]::GetCurrent().User.Value,'S-1-5-18','S-1-5-32-544')
  if(!$acl.AreAccessRulesProtected -or @($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]) | Where-Object {$_.IdentityReference.Value -notin $allowed}).Count){throw 'Report permissions are too broad.'}
  Write-Output 'PASS persistent report permissions exclude inherited readers'
  $before=(Get-FileHash -LiteralPath $OutputFile).Hash;$count=$script:queries;$refused=$false
  try{. ([scriptblock]::Create($Body)) -ExpectedComputer $ExpectedComputer -OutputFile $OutputFile | Out-Null}catch{$refused=$true}
  if(!$refused -or (Get-FileHash -LiteralPath $OutputFile).Hash -ne $before -or $script:queries -ne $count){throw 'Existing report was not protected.'}
  Write-Output 'PASS existing reports are never overwritten or recollected'
  $OutputFile=Join-Path $Fixture 'wrong-machine.json';$ExpectedComputer='different-fixture-computer';$refused=$false
  try{. ([scriptblock]::Create($Body)) -ExpectedComputer $ExpectedComputer -OutputFile $OutputFile | Out-Null}catch{$refused=$true}
  if(!$refused -or (Test-Path -LiteralPath $OutputFile) -or $script:queries -ne $count){throw 'Wrong-machine guard failed.'}
  Write-Output 'PASS wrong-machine requests stop before queries and report creation'
  $ExpectedComputer=$env:COMPUTERNAME;$OutputFile=(Join-Path $StateDir 'host.json')+':report.json';$refused=$false
  $identityBefore=(Get-FileHash -LiteralPath (Join-Path $StateDir 'host.json')).Hash
  try{. ([scriptblock]::Create($Body)) -ExpectedComputer $ExpectedComputer -OutputFile $OutputFile | Out-Null}catch{$refused=$true}
  if(!$refused -or (Get-FileHash -LiteralPath (Join-Path $StateDir 'host.json')).Hash -ne $identityBefore -or $script:queries -ne $count){throw 'Alternate data stream guard failed.'}
  Write-Output 'PASS output streams cannot modify an existing identity file or trigger queries'
  $ExpectedComputer=$env:COMPUTERNAME;$OutputFile=Join-Path $Fixture 'malformed-cloud.json'
  Set-Content -LiteralPath (Join-Path $StateDir 'cloud.json') -Value ('{"key":"'+$Secret+'" BROKEN JSON')
  . ([scriptblock]::Create($Body)) -ExpectedComputer $ExpectedComputer -OutputFile $OutputFile | Out-Null
  $json=Get-Content -LiteralPath $OutputFile -Raw;$report=$json | ConvertFrom-Json
  if(!$report.cloudMetadataError -or $json.Contains('CANARY')){throw 'Malformed private configuration leaked in errors.'}
  Write-Output 'PASS malformed configuration errors retain safe type/code without private input'
  $script:failServiceQuery=$true;$OutputFile=Join-Path $Fixture 'unavailable-service-query.json'
  . ([scriptblock]::Create($Body)) -ExpectedComputer $ExpectedComputer -OutputFile $OutputFile | Out-Null
  $report=Get-Content -LiteralPath $OutputFile -Raw | ConvertFrom-Json
  if(!$report.serviceError -or $report.serviceControlManager.Count -ne 24){throw 'Default service-name events were lost after a failed service query.'}
  Write-Output 'PASS SCM evidence remains selectable when the service query itself fails'
  $script:failServiceQuery=$false;$script:emptyScm=$true;$OutputFile=Join-Path $Fixture 'empty-event-window.json'
  . ([scriptblock]::Create($Body)) -ExpectedComputer $ExpectedComputer -OutputFile $OutputFile | Out-Null
  $report=Get-Content -LiteralPath $OutputFile -Raw | ConvertFrom-Json
  if(!$report.serviceControlManagerMetadata.emptyWindow -or $report.serviceControlManager.Count -ne 0 -or $report.serviceControlManagerError){throw 'An empty SCM window was misreported as an inspection failure.'}
  Write-Output 'PASS an empty event window is distinguished from a collection failure'
 } $body $fixtureProgram $hostDir $stateDir $secret $fixture
}finally{
 $parent=[IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
 if([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($fixture)) -ine $parent -or ![IO.Path]::GetFileName($fixture).StartsWith('bird-diagnostics-fixture-')){throw 'Unsafe fixture cleanup path.'}
 Remove-Item -LiteralPath $fixture -Recurse -Force
}
