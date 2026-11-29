$ErrorActionPreference='Stop'
$path=Join-Path $PSScriptRoot '..\Update-BRDService.ps1'
$tokens=$null;$errors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile((Resolve-Path $path),[ref]$tokens,[ref]$errors)
if($errors.Count){throw 'Updater syntax failed.'}
$check=$ast.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Check-Directory'},$true)
$trayPolicy=$ast.Find({param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -eq '$updateTray'},$true)
$try=$ast.Find({param($n) $n -is [Management.Automation.Language.TryStatementAst] -and $n.Body.Extent.Text.Contains('The installed BiRD service changed')},$true)
$preflight=@()
foreach($statement in $try.Body.Statements){
 if($statement.Extent.Text.StartsWith('New-Item -ItemType Directory -Path $newHost')){break}
 $preflight+=$statement.Extent.Text
}
if(!$check -or !$trayPolicy -or !$preflight.Count){throw 'Actual updater preflight was not found.'}
$wait=$ast.Find({param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Wait-ProcessExit'},$true)
if(!$wait){throw 'Actual updater process wait was not found.'}
. ([scriptblock]::Create($wait.Extent.Text))
$exited=Start-Process -FilePath "$env:SystemRoot\System32\cmd.exe" -ArgumentList '/c exit 0' -WindowStyle Hidden -PassThru
try{
 $exited.WaitForExit()
 Wait-ProcessExit -Id $exited.Id -Timeout 1
 Write-Output 'PASS an exited service or tray process does not fail the updater'
}finally{$exited.Dispose()}
$live=Start-Process -FilePath (Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe') -ArgumentList '-NoProfile -NonInteractive -Command "Start-Sleep -Seconds 8"' -WindowStyle Hidden -PassThru
try{
 Wait-ProcessExit -Id $live.Id -Timeout 1
 throw 'The updater continued before the process exited.'
}catch{
 if($_.FullyQualifiedErrorId -notlike 'ProcessNotTerminated,*'){throw}
 Write-Output 'PASS the updater still rejects a process that does not exit in time'
}finally{
 if(!$live.HasExited){$live.Kill();$live.WaitForExit()}
 $live.Dispose()
}
$temp=[IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$fixture=Join-Path $temp ('bird-host-update-fixture-'+[Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
try{
 foreach($scenario in @(@($false,$true,$true),@($false,$false,$true),@($true,$false,$true))){
  & {
   $root=Join-Path $fixture 'Installed';$hostDirectory=Join-Path $root 'Host';$state=Join-Path $root 'State'
   $sourceHost=Join-Path $fixture 'Package\Host';$sourceTray=Join-Path $fixture 'Package\Tray\brd-client.exe'
   $hostExe=Join-Path $hostDirectory 'brd.exe';$trayRoot=Join-Path $fixture 'InstalledTray'
   New-Item -ItemType Directory -Path $root,$hostDirectory,$state,$sourceHost -Force | Out-Null
   Set-Content -LiteralPath (Join-Path $state 'host.json') -Value '{"port":47990}'
   foreach($name in @('brd.exe','brd.runtimeconfig.json')){Set-Content -LiteralPath (Join-Path $sourceHost $name) -Value 'inert fixture'}
   $hostOnly=$scenario[0];$HostPayloadOnly=$scenario[1];$Sequence=0;$Supervisor=0;$lock=$null
   $fixtureService=[pscustomobject]@{State='Running';StartName='LocalSystem';PathName=('"'+$hostExe+'" service-run --listen 127.0.0.1');ProcessId=0}
   function Get-CimInstance {$fixtureService}
   function Repair-PrivateDirectoryAcl { param($Path) }
   . ([scriptblock]::Create($check.Extent.Text))
   . ([scriptblock]::Create($trayPolicy.Extent.Text))
   $passed=$false
   try{. ([scriptblock]::Create(($preflight -join "`n")));$passed=$true}catch{if($scenario[2]){throw}}
   finally{if($lock){$lock.Dispose()}}
   if($passed -ne $scenario[2]){throw 'Unexpected tray requirement in actual updater preflight.'}
   Write-Output "PASS actual preflight: installedHostOnly=$hostOnly hostPayloadOnly=$HostPayloadOnly noTrayPackage accepted=$passed"
  }
 }
 $hostInstaller=Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\Install-BRDHostOnly.ps1') -Raw
 if(!$hostInstaller.Contains("'Update-BRDService.ps1') -HostPayloadOnly") -or $hostInstaller.IndexOf('-HostPayloadOnly') -gt $hostInstaller.IndexOf('Win32_ComputerSystem')){throw 'Host Only installer does not route existing services to the preserving updater first.'}
 Write-Output 'PASS Host Only upgrades reuse the preserving updater before fresh-install configuration'
}finally{
 if([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($fixture)) -ine $temp.TrimEnd('\') -or [IO.Path]::GetFileName($fixture) -notlike 'bird-host-update-fixture-*'){throw 'Unexpected fixture cleanup path.'}
 Remove-Item -LiteralPath $fixture -Recurse -Force
}
