#Requires -Version 7.0
#Requires -RunAsAdministrator
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ExpectedComputer,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{32}$')][string]$ExpectedEnrollmentId,
    [Parameter(Mandatory)][string]$ExpectedRelayUrl)
$ErrorActionPreference='Stop'
$root=Join-Path $env:ProgramFiles 'BetterRemoteDesktop Service'
$live=Join-Path $root 'Host';$state=Join-Path $root 'State'
$source=Join-Path $PSScriptRoot 'Host'
$tag=[Guid]::NewGuid().ToString('N')
$stage=Join-Path $root "Host.preview-stage-$tag";$backup=Join-Path $root "Host.preview-backup-$tag"
$receipt=Join-Path $PSScriptRoot "preview-update-$tag.json"
$record=[ordered]@{status='preflight';computer=$env:COMPUTERNAME;source='0d8d072d390afe280642307ae6e6f07745324b3f';startedUtc=[DateTimeOffset]::UtcNow.ToString('o')}
$moved=$installed=$stopped=$false;$lock=$null
function Save {$record | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $receipt}
function Check([string]$path,[string]$parent){
 if([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($path)) -ine $parent){throw 'Path escaped named parent.'}
 if(Test-Path -LiteralPath $path){$i=Get-Item -LiteralPath $path -Force;if(!$i.PSIsContainer -or ($i.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Unexpected directory or link.'}}
}
function MoveChecked([string]$from,[string]$to){Check $from $root;Check $to $root;if(Test-Path -LiteralPath $to){throw 'Staging collision.'};[IO.Directory]::Move($from,$to)}
function StopHost{
 $s=Get-CimInstance Win32_Service -Filter "Name='BetterRemoteDesktop'"
 if($s.State -ne 'Stopped'){Stop-Service BetterRemoteDesktop;(Get-Service BetterRemoteDesktop).WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30))}
 if($s.ProcessId){$p=Get-Process -Id $s.ProcessId -ErrorAction SilentlyContinue;if($p -and !$p.WaitForExit(15000)){throw 'Host worker did not exit.'}}
}
function StartHost{Start-Service BetterRemoteDesktop;(Get-Service BetterRemoteDesktop).WaitForStatus('Running',[TimeSpan]::FromSeconds(30))}
function Verify([string]$folder){
 foreach($pin in $pins){$p=Join-Path $folder $pin.path;if((Get-Item -LiteralPath $p).Length -ne $pin.length -or (Get-FileHash -LiteralPath $p).Hash -cne $pin.sha256){throw 'Host payload integrity failed.'}}
}
try{
 if($env:COMPUTERNAME -ine $ExpectedComputer){throw 'Wrong target computer.'}
 foreach($p in @($live,$stage,$backup,$state)){Check $p $root}
 $manifest=Join-Path $PSScriptRoot 'Host-pins.json'
 if((Get-FileHash -LiteralPath $manifest).Hash -cne 'C7F902EE1D128D58B0559975806341D4C9F71E2468F3A01D0E72C65C799EF8EB'){throw 'Host manifest changed.'}
 $pins=@(Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json)
 Verify $source
 $expected='1.0.15+0d8d072d390afe280642307ae6e6f07745324b3f'
 if((Get-Item -LiteralPath (Join-Path $source 'brd.exe')).VersionInfo.ProductVersion -cne $expected){throw 'Unexpected preview version.'}
 $svc=Get-CimInstance Win32_Service -Filter "Name='BetterRemoteDesktop'"
 if($svc.State -ne 'Running' -or $svc.StartName -ne 'LocalSystem' -or !$svc.PathName.StartsWith(('"'+$live+'\brd.exe" service-run --listen '),[StringComparison]::OrdinalIgnoreCase)){throw 'Unexpected installed service.'}
 $cloud=Get-Content -LiteralPath (Join-Path $state 'cloud.json') -Raw | ConvertFrom-Json
 if(!@($cloud.endpoints | Where-Object {$_.hostId -ceq $ExpectedEnrollmentId -and $_.url -eq $ExpectedRelayUrl}).Count){throw 'Target enrollment does not match.'}
 $oldVersion=(Get-Item -LiteralPath (Join-Path $live 'brd.exe')).VersionInfo.ProductVersion
 if($oldVersion -ceq $expected){throw 'This preview is already installed; verify status instead.'}
 $identity=@{};foreach($n in @('host.json','host.pfx','cloud.json','cloud-viewers.json','host-only.json')){$p=Join-Path $state $n;if(Test-Path -LiteralPath $p){$identity[$n]=(Get-FileHash -LiteralPath $p).Hash}}
 $acl=(Get-Acl -LiteralPath $state).Sddl
 $lock=[IO.File]::Open((Join-Path $root 'update.lock'),'OpenOrCreate','ReadWrite','None')
 Copy-Item -LiteralPath $source -Destination $stage -Recurse;Verify $stage
 $record.priorVersion=$oldVersion;$record.backup=$backup;$record.status='staged';Save
 $stopped=$true;StopHost
 MoveChecked $live $backup;$moved=$true;MoveChecked $stage $live;$installed=$true
 StartHost
 $port=[int](Get-Content -LiteralPath (Join-Path $state 'host.json') -Raw | ConvertFrom-Json).port
 $ready=$false;$until=[DateTime]::UtcNow.AddSeconds(30)
 do{foreach($l in Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue){$p=Get-Process -Id $l.OwningProcess -ErrorAction SilentlyContinue;if($p -and $p.Path -ieq (Join-Path $live 'brd.exe')){$ready=$true;break}};if(!$ready){Start-Sleep -Milliseconds 400}}while(!$ready -and [DateTime]::UtcNow -lt $until)
 if(!$ready){throw 'Updated host listener did not return.'}
 Verify $live
 foreach($n in $identity.Keys){if((Get-FileHash -LiteralPath (Join-Path $state $n)).Hash -cne $identity[$n]){throw 'Host identity/configuration changed.'}}
 if((Get-Acl -LiteralPath $state).Sddl -cne $acl -or (Get-CimInstance Win32_Service -Filter "Name='BetterRemoteDesktop'").PathName -cne $svc.PathName){throw 'Host ACL or service arguments changed.'}
 $record.status='updated';$record.version=$expected;$record.identityAndConfigurationPreserved=$true
}catch{
 $record.status='failed';$record.error=$_.Exception.Message
 try{if($moved){StopHost;if($installed){MoveChecked $live $stage};MoveChecked $backup $live;StartHost;$record.status='rolled-back'}elseif($stopped){StartHost}}catch{$record.rollbackError=$_.Exception.Message}
}finally{if($lock){$lock.Dispose()};$record.finishedUtc=[DateTimeOffset]::UtcNow.ToString('o');Save}
if($record.status -ne 'updated'){throw 'Preview update did not complete. Read the local receipt; do not automatically retry.'}
