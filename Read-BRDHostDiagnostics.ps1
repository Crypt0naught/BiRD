#Requires -Version 5.1
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
 [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$ExpectedComputer,
 [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$OutputFile
)
$ErrorActionPreference='Stop'
if($env:COMPUTERNAME -ine $ExpectedComputer){throw 'Unexpected computer; no inspection performed.'}
$root=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'BetterRemoteDesktop Service'
$hostDir=Join-Path $root 'Host';$state=Join-Path $root 'State'
if($OutputFile -notmatch '^[A-Za-z]:\\' -or $OutputFile.IndexOf(':',2) -ge 0 -or [IO.Path]::GetExtension($OutputFile) -ine '.json'){throw 'Choose a local absolute JSON report path.'}
$out=[IO.Path]::GetFullPath($OutputFile)
$parent=[IO.Path]::GetDirectoryName($out)
if(([IO.DriveInfo]::new([IO.Path]::GetPathRoot($out))).DriveType -eq [IO.DriveType]::Network){throw 'Choose a local report directory.'}
if(Test-Path -LiteralPath $out){throw 'Choose an unused report filename.'}
$parentItem=Get-Item -LiteralPath $parent -Force
if(!$parentItem.PSIsContainer -or ($parentItem.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Choose an existing local report directory.'}
$record=[ordered]@{format=2;utc=[DateTimeOffset]::UtcNow.ToString('o');computer=$env:COMPUTERNAME;readOnly=$true;changes='Only this diagnostic receipt is written.'}
function Failure($errorRecord){[ordered]@{type=$errorRecord.Exception.GetType().FullName;hresult=$errorRecord.Exception.HResult}}
function SafeLine([string]$line){
 $pattern=@'
(?i)(["']?(?:token|password|secret|key)["']?\s*[:=]\s*)(?:"(?:\\.|[^"\\])*"|'(?:''|\\.|[^'\\])*'|\S+)
'@
 $line=[regex]::Replace($line,$pattern,'$1[redacted]')
 $line=$line -replace '(?i)\bBearer\s+\S+','Bearer [redacted]'
 return ($line -replace '\b[A-Fa-f0-9]{48,}\b','[redacted long hex]')
}
function SafeListener([string]$command,[string]$prefix){
 if(!$command.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)){return 'unexpected command; arguments omitted'}
 $ip=$null
 if([Net.IPAddress]::TryParse($command.Substring($prefix.Length).Trim(),[ref]$ip)){return $ip.ToString()}
 return 'unrecognized listener; arguments omitted'
}
function DirectoryMetadata([string]$path){
 if(!(Test-Path -LiteralPath $path)){return [ordered]@{exists=$false}}
 $item=Get-Item -LiteralPath $path -Force
 if(!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Unexpected directory/link.'}
 $acl=Get-Acl -LiteralPath $path
 return [ordered]@{exists=$true;owner=$acl.Owner;sddl=$acl.Sddl}
}
function ServiceEvent($event,[string[]]$names){
 if($event.ProviderName -ne 'Service Control Manager'){return $false}
 foreach($property in @($event.Properties)){
  if($property.Value -is [string] -and $property.Value -in $names){return $true}
 }
 return $false
}
try{
 try{
  $svc=Get-CimInstance Win32_Service -Filter "Name='BetterRemoteDesktop'"
  if(!$svc){$record.service=[ordered]@{present=$false}}
  else{
   $prefix='"'+(Join-Path $hostDir 'brd.exe')+'" service-run --listen '
   $record.service=[ordered]@{present=$true;sampledUtc=[DateTimeOffset]::UtcNow.ToString('o');displayName=(SafeLine $svc.DisplayName);state=$svc.State;pid=$svc.ProcessId;startName=$svc.StartName;startMode=$svc.StartMode;exitCode=$svc.ExitCode;serviceSpecificExitCode=$svc.ServiceSpecificExitCode;expectedCommand=$svc.PathName.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase);listen=(SafeListener $svc.PathName $prefix)}
  }
 }catch{$record.serviceError=Failure $_}
 try{$record.hostDirectory=DirectoryMetadata $hostDir;$record.stateDirectory=DirectoryMetadata $state}catch{$record.directoryError=Failure $_}
 $record.binaries=@(foreach($name in @('brd.exe','brd.dll','brd.runtimeconfig.json','hostfxr.dll','hostpolicy.dll','coreclr.dll')){
  $file=Join-Path $hostDir $name
  if(Test-Path -LiteralPath $file -PathType Leaf){$f=Get-Item -LiteralPath $file;[ordered]@{name=$name;length=$f.Length;version=$f.VersionInfo.ProductVersion;sha256=(Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash;writtenUtc=$f.LastWriteTimeUtc.ToString('o')}}
  else{[ordered]@{name=$name;missing=$true}}
 })
 try{
  $record.processes=@(Get-CimInstance Win32_Process -Filter "Name='brd.exe' OR Name='brd-client.exe'" | Where-Object {$_.ExecutablePath -and ($_.ExecutablePath.StartsWith($root+'\',[StringComparison]::OrdinalIgnoreCase) -or $_.ExecutablePath.StartsWith((Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'BetterRemoteDesktop Tray\'),[StringComparison]::OrdinalIgnoreCase))} | ForEach-Object {[ordered]@{pid=$_.ProcessId;parentPid=$_.ParentProcessId;sessionId=$_.SessionId;name=$_.Name;path=$_.ExecutablePath;version=(Get-Item -LiteralPath $_.ExecutablePath).VersionInfo.ProductVersion}})
 }catch{$record.processError=Failure $_}
 $record.stateFiles=@(foreach($name in @('host.json','host.pfx','cloud.json','cloud-viewers.json','host-only.json')){
  $file=Join-Path $state $name
  if(Test-Path -LiteralPath $file -PathType Leaf){$f=Get-Item -LiteralPath $file;[ordered]@{name=$name;length=$f.Length;writtenUtc=$f.LastWriteTimeUtc.ToString('o');owner=(Get-Acl -LiteralPath $file).Owner}}
  else{[ordered]@{name=$name;missing=$true}}
 })
 try{
  $cfg=Get-Content -LiteralPath (Join-Path $state 'host.json') -Raw | ConvertFrom-Json
  $record.hostIdentity=[ordered]@{port=$cfg.port;certificateFingerprint=$cfg.fingerprint};$cfg=$null
 }catch{$record.hostIdentityError=Failure $_}
 try{
  $cfg=Get-Content -LiteralPath (Join-Path $state 'cloud.json') -Raw | ConvertFrom-Json
  $record.cloudEnrollments=@($cfg.endpoints | ForEach-Object {$uri=[Uri]$_.url;[ordered]@{hostId=$_.hostId;relayOrigin=$uri.GetLeftPart([UriPartial]::Authority);relayPath=$uri.AbsolutePath}})
  $cfg=$null
 }catch{$record.cloudMetadataError=Failure $_}
 try{
  $port=$record.hostIdentity.port
  if($port){$record.listeners=@(Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue | Select-Object LocalAddress,LocalPort,OwningProcess)}
 }catch{$record.listenerError=Failure $_}
 try{
  $log=Join-Path $state 'service.log'
  $record.serviceLogMetadata=[ordered]@{exists=(Test-Path -LiteralPath $log -PathType Leaf);tailLineLimit=120;lineCharacterLimit=5000;keywordFiltered=$false;priorRotationUnknown=$true}
  $record.serviceLog=@()
  if($record.serviceLogMetadata.exists){
   $info=Get-Item -LiteralPath $log
   $record.serviceLogMetadata.byteLength=$info.Length;$record.serviceLogMetadata.writtenUtc=$info.LastWriteTimeUtc.ToString('o')
   $lines=@(Get-Content -LiteralPath $log -Tail 121 -ErrorAction Stop)
   $record.serviceLogMetadata.olderLinesOmitted=$lines.Count -gt 120
   $truncated=0
   $record.serviceLog=@($lines | Select-Object -Last 120 | ForEach-Object {$line=SafeLine $_;if($line.Length -gt 5000){$truncated++;$line=$line.Substring(0,5000)};$line})
   $record.serviceLogMetadata.returnedLines=$record.serviceLog.Count;$record.serviceLogMetadata.longLinesTruncated=$truncated
   $after=Get-Item -LiteralPath $log
   $record.serviceLogMetadata.changedDuringRead=$after.Length -ne $info.Length -or $after.LastWriteTimeUtc -ne $info.LastWriteTimeUtc
  }
 }catch{$record.serviceLogError=Failure $_}
 try{
  $since=(Get-Date).AddHours(-2)
  $record.serviceControlManagerMetadata=[ordered]@{sinceUtc=$since.ToUniversalTime().ToString('o');windowMinutes=120;scannedEventLimit=200;matchingEventLimit=24;messageCharacterLimit=5000;selection='Exact service name or display name in SCM event properties'}
  $record.serviceControlManager=@()
  $events=@(Get-WinEvent -FilterHashtable @{LogName='System';ProviderName='Service Control Manager';StartTime=$since} -MaxEvents 200 -ErrorAction Stop)
  $names=@('BetterRemoteDesktop','Better Remote Desktop');if($svc.DisplayName){$names+=$svc.DisplayName}
  $matching=@($events | Where-Object {ServiceEvent $_ $names})
  $record.serviceControlManagerMetadata.scannedEvents=$events.Count;$record.serviceControlManagerMetadata.scanCapReached=$events.Count -ge 200
  $record.serviceControlManagerMetadata.matchingEvents=$matching.Count;$record.serviceControlManagerMetadata.matchingEventsOmitted=$matching.Count -gt 24
  $record.serviceControlManager=@($matching | Select-Object -First 24 | ForEach-Object {$message=SafeLine $_.Message;$truncated=$message.Length -gt 5000;if($truncated){$message=$message.Substring(0,5000)};[ordered]@{utc=$_.TimeCreated.ToUniversalTime().ToString('o');provider=$_.ProviderName;id=$_.Id;message=$message;messageTruncated=$truncated}})
 }catch{
  if($_.FullyQualifiedErrorId -like 'NoMatchingEventsFound*'){$record.serviceControlManagerMetadata.emptyWindow=$true}
  else{$record.serviceControlManagerError=Failure $_}
 }
 try{
  $events=Get-WinEvent -FilterHashtable @{LogName='Application';StartTime=(Get-Date).AddMinutes(-40)} -MaxEvents 150 -ErrorAction Stop
  $record.applicationErrors=@($events | Where-Object {$_.ProviderName -in @('.NET Runtime','Application Error','Windows Error Reporting') -and $_.Message -match '(?i)brd\.exe|brd\.dll|BetterRemoteDesktop'} | Select-Object -First 8 | ForEach-Object {$message=SafeLine $_.Message;if($message.Length -gt 5000){$message=$message.Substring(0,5000)};[ordered]@{utc=$_.TimeCreated.ToUniversalTime().ToString('o');provider=$_.ProviderName;id=$_.Id;message=$message}})
 }catch{$record.eventLogError=Failure $_}
}catch{$record.collectionError=Failure $_}finally{
 $record.finishedUtc=[DateTimeOffset]::UtcNow.ToString('o')
 $bytes=[Text.Encoding]::UTF8.GetBytes(($record | ConvertTo-Json -Depth 8)+[Environment]::NewLine)
 $stream=[IO.File]::Open($out,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
 try{
  $acl=[Security.AccessControl.FileSecurity]::new()
  $acl.SetAccessRuleProtection($true,$false)
  $sid=[Security.Principal.WindowsIdentity]::GetCurrent().User
  $acl.SetOwner($sid)
  foreach($owner in @($sid,[Security.Principal.SecurityIdentifier]::new('S-1-5-18'),[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))){
   $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($owner,'FullControl','Allow'))
  }
  Set-Acl -LiteralPath $out -AclObject $acl
  $stream.Write($bytes,0,$bytes.Length);$stream.Flush()
 }finally{$stream.Dispose()}
 Write-Output $out
}

