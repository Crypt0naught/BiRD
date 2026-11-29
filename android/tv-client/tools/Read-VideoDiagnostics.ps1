#Requires -Version 7.0
param([string]$Adb,[string]$DeviceSerial,[ValidateRange(1,128)][int]$Count=128,[switch]$SelfTest)
$ErrorActionPreference='Stop'
$recordKeys=@('schema','localId','diagnosticId','kind','phase','route','width','height','epoch','receipt','packetBytes','elapsedMs','errno','codecCode','transient','recoverable','closeCode')
$numberKeys=@('schema','localId','width','height','epoch','receipt','packetBytes','elapsedMs','errno','codecCode','closeCode')
function Convert-SafeRecord([string]$Line){
    if($Line.Length -gt 4096){return $null}
    try{
        $item=ConvertFrom-Json -InputObject $Line -AsHashtable
        if($item -isnot [Collections.IDictionary] -or $item.Count -ne $recordKeys.Count){return $null}
        foreach($key in $recordKeys){if(!$item.Contains($key)){return $null}}
        foreach($key in $numberKeys){if($item[$key] -isnot [int] -and $item[$key] -isnot [long]){return $null}}
        if($item.schema -ne 1 -or $item.localId -lt 1 -or $item.elapsedMs -lt 0 -or $item.elapsedMs -gt 86400000){return $null}
        if($item.diagnosticId -ne $null -and ($item.diagnosticId -isnot [string] -or $item.diagnosticId -cnotmatch '^[0-9a-f]{32}$')){return $null}
        if($item.route -cnotin @('UNKNOWN','DIRECT','CLOUD') -or $item.phase -cnotin @('OPEN','REQUEST','METADATA','PACKET','CONFIGURE','INPUT','QUEUE','ACK','DRAIN')){return $null}
        if($item.kind -cnotin @('CONNECTED','FORMAT','STOP','EOF','TRANSPORT_EOF','TLS_CLOSED','RELAY_CLOSED','TIMEOUT','SSL','SOCKET','DECODER_STALL','CODEC','PROTOCOL','OTHER')){return $null}
        if($item.transient -isnot [bool] -or $item.recoverable -isnot [bool]){return $null}
        return $item
    }catch{return $null}
}
if($SelfTest){
    $sample='{"schema":1,"localId":1,"diagnosticId":null,"kind":"EOF","phase":"PACKET","route":"DIRECT","width":1920,"height":1088,"epoch":3,"receipt":4,"packetBytes":1000,"elapsedMs":10,"errno":0,"codecCode":0,"transient":false,"recoverable":false,"closeCode":0}'
    if(!(Convert-SafeRecord $sample)){throw 'Valid schema rejected.'}
    $bad=@($sample.Replace('"schema":1','"schema":2'),$sample.Replace('"localId":1','"localId":"private-fixture-secret"'),$sample.Replace('"route":"DIRECT"','"route":"private-fixture-secret"'),$sample.Replace('"diagnosticId":null','"diagnosticId":"private-fixture-secret"'),$sample.Replace('"transient":false','"transient":"false"'),$sample.Replace('"width":1920,',''),$sample.Replace('"schema":1','"url":"private-fixture-secret","schema":1'),'not-json')
    foreach($invalid in $bad){if($null -ne (Convert-SafeRecord $invalid)){throw 'Unsafe diagnostic record accepted.'}}
    [ordered]@{selfTestPassed=$true;checks=1+$bad.Count;deviceContacted=$false;rawRecordsPrinted=$false}|ConvertTo-Json
    return
}
if(!$Adb -or !(Test-Path -LiteralPath $Adb) -or !$DeviceSerial){throw 'Select the trusted ADB executable and exact already-paired TV serial.'}
function Invoke-BoundedAdb([string[]]$Arguments){
    $info=[Diagnostics.ProcessStartInfo]::new($Adb);$info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.RedirectStandardOutput=$true;$info.RedirectStandardError=$true
    foreach($argument in @('-s',$DeviceSerial)+$Arguments){$info.ArgumentList.Add($argument)}
    $process=[Diagnostics.Process]::Start($info)
    try{
        $stdout=$process.StandardOutput.ReadToEndAsync();$stderr=$process.StandardError.ReadToEndAsync()
        if(!$process.WaitForExit(8000)){$process.Kill();throw 'The selected TV diagnostic read timed out.'}
        $text=$stdout.GetAwaiter().GetResult();$null=$stderr.GetAwaiter().GetResult()
        if($process.ExitCode -ne 0 -or $text.Length -gt 524288){throw 'The selected TV diagnostic read was unavailable.'}
        return $text
    }finally{$process.Dispose()}
}
$tvPid=(Invoke-BoundedAdb @('shell','pidof','com.bird.watcher.tv')).Trim()
if($tvPid -notmatch '^\d{1,10}$'){throw 'Open BiRD Watcher TV before reading its diagnostics.'}
$raw=Invoke-BoundedAdb @('logcat','-d','-b','main',"--pid=$tvPid",'-v','raw','-t',"$Count",'-s','BiRDVideo:I','*:S')
$records=[Collections.Generic.List[object]]::new();$rejected=0
foreach($line in ($raw -split '\r?\n')){
    if(!$line.Trim() -or $line.StartsWith('---------')){continue}
    $record=Convert-SafeRecord $line
    if($null -eq $record){$rejected++}else{$records.Add($record)}
}
[ordered]@{schema=1;recordCount=$records.Count;rejectedRecordCount=$rejected;records=@($records.ToArray())}|ConvertTo-Json -Depth 4
