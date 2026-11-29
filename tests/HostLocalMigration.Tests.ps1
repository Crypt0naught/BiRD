$ErrorActionPreference='Stop'
$repo=Split-Path -Parent $PSScriptRoot
$tokens=$null;$errors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'Enable-BRDLocalNetwork.ps1'),[ref]$tokens,[ref]$errors)
if($errors.Count){throw 'LAN helper syntax failed.'}
$function=$ast.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Enable-LocalHostNetwork'},$true)
if(!$function){throw 'LAN transaction function missing.'}
. ([scriptblock]::Create($function.Extent.Text))
$tempBase=[IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$root=Join-Path $tempBase ('bird-local-migration-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root|Out-Null
try {
    $files=@((Join-Path $root 'identity.fixture'),(Join-Path $root 'certificate.fixture'))
    foreach($file in $files){[IO.File]::WriteAllText($file,'inert identity fixture')}
    $exe='C:\Fixture\Host\brd.exe';$prefix='"'+$exe+'" service-run --listen '
    function Get-CimInstance {
        param($ClassName,$Filter)
        [pscustomobject]@{Name='BetterRemoteDesktop';StartName='LocalSystem';State=$global:BiRDLocalMigrationFixture.State;PathName=$global:BiRDLocalMigrationFixture.Path}
    }
    function Get-NetIPAddress {
        param($AddressFamily,$IPAddress,$ErrorAction)
        if($AddressFamily -ne 'IPv4'){throw 'Unexpected address family.'}
        if($IPAddress -eq '192.0.2.174') { [pscustomobject]@{IPAddress=$IPAddress;AddressState='Preferred'} }
    }
    function Get-Service {
        param($Name)
        $result=[pscustomobject]@{Status=$global:BiRDLocalMigrationFixture.State}
        $result|Add-Member -MemberType ScriptMethod -Name WaitForStatus -Value {param($value,$timeout) if($global:BiRDLocalMigrationFixture.State -ne [string]$value){throw 'Inert wait failed.'}}
        $result
    }
    function Stop-Service {param($Name) $global:BiRDLocalMigrationFixture.Stops++;$global:BiRDLocalMigrationFixture.State='Stopped'}
    function Start-Service {
        param($Name)
        $global:BiRDLocalMigrationFixture.Starts++
        if($global:BiRDLocalMigrationFixture.FailStart){$global:BiRDLocalMigrationFixture.FailStart=$false;throw 'Synthetic start failure.'}
        $global:BiRDLocalMigrationFixture.State='Running'
    }
    function Invoke-CimMethod {
        param($InputObject,$MethodName,$Arguments)
        $global:BiRDLocalMigrationFixture.Changes++
        if($global:BiRDLocalMigrationFixture.FailChange){return [pscustomobject]@{ReturnValue=5}}
        $global:BiRDLocalMigrationFixture.Path=$Arguments.PathName
        [pscustomobject]@{ReturnValue=0}
    }
    function Get-NetFirewallRule {param($Name,$ErrorAction) if($global:BiRDLocalMigrationFixture.Rules.ContainsKey($Name)){$global:BiRDLocalMigrationFixture.Rules[$Name]}}
    function New-NetFirewallRule {
        param($Name,$DisplayName,$Direction,$Action,$Profile,$Protocol,$LocalPort,$RemoteAddress,$Program,$EdgeTraversalPolicy,$IcmpType)
        if(($Profile -join ',') -ne 'Private,Domain' -or $RemoteAddress -ne 'LocalSubnet' -or $EdgeTraversalPolicy -ne 'Block'){throw 'Synthetic rule escaped intended scope.'}
        $global:BiRDLocalMigrationFixture.Rules[$Name]=[pscustomobject]@{Name=$Name;Profile=3;Enabled='True';Direction=$Direction;Action=$Action;EdgeTraversalPolicy=$EdgeTraversalPolicy;Protocol=$Protocol;LocalPort=$LocalPort;Program=$Program;IcmpType=$IcmpType;RemoteAddress=$RemoteAddress}
    }
    function Remove-NetFirewallRule {param($Name,$ErrorAction) $global:BiRDLocalMigrationFixture.Rules.Remove($Name)}
    function Get-NetFirewallAddressFilter {param([Parameter(ValueFromPipeline)]$InputObject) process{[pscustomobject]@{RemoteAddress=$InputObject.RemoteAddress}}}
    function Get-NetFirewallPortFilter {param([Parameter(ValueFromPipeline)]$InputObject) process{[pscustomobject]@{Protocol=$InputObject.Protocol;LocalPort=$InputObject.LocalPort;IcmpType=$InputObject.IcmpType}}}
    function Get-NetFirewallApplicationFilter {param([Parameter(ValueFromPipeline)]$InputObject) process{[pscustomobject]@{Program=$InputObject.Program}}}
    foreach($scenario in @('running','stopped','already-local','bound-lan','bound-lan-stopped','unassigned-lan','noncanonical-ip','multicast','extra-arguments','ipv6','change-refused','start-failed','foreign-service','conflicting-rule')) {
        $global:BiRDLocalMigrationFixture=@{State='Running';Path=($prefix+'127.0.0.1');Rules=@{};Stops=0;Starts=0;Changes=0;FailChange=$false;FailStart=$false}
        if($scenario -eq 'stopped'){$global:BiRDLocalMigrationFixture.State='Stopped'}
        if($scenario -eq 'already-local'){$global:BiRDLocalMigrationFixture.Path=$prefix+'0.0.0.0'}
        if($scenario -like 'bound-lan*'){$global:BiRDLocalMigrationFixture.Path=$prefix+'192.0.2.174'}
        if($scenario -eq 'bound-lan-stopped'){$global:BiRDLocalMigrationFixture.State='Stopped'}
        if($scenario -eq 'unassigned-lan'){$global:BiRDLocalMigrationFixture.Path=$prefix+'192.0.2.175'}
        if($scenario -eq 'noncanonical-ip'){$global:BiRDLocalMigrationFixture.Path=$prefix+'0x0A6464AE'}
        if($scenario -eq 'multicast'){$global:BiRDLocalMigrationFixture.Path=$prefix+'224.0.0.1'}
        if($scenario -eq 'extra-arguments'){$global:BiRDLocalMigrationFixture.Path=$prefix+'192.0.2.174 --port 12345'}
        if($scenario -eq 'ipv6'){$global:BiRDLocalMigrationFixture.Path=$prefix+'::1'}
        if($scenario -eq 'change-refused'){$global:BiRDLocalMigrationFixture.FailChange=$true}
        if($scenario -eq 'start-failed'){$global:BiRDLocalMigrationFixture.FailStart=$true}
        if($scenario -eq 'foreign-service'){$global:BiRDLocalMigrationFixture.Path='C:\Other\unrelated.exe'}
        if($scenario -eq 'conflicting-rule'){$global:BiRDLocalMigrationFixture.Rules['BiRD-HostOnly-LAN']=[pscustomobject]@{Name='BiRD-HostOnly-LAN';Profile=7}}
        $before=Get-CimInstance Win32_Service
        $failed=$false
        try{Enable-LocalHostNetwork -Service $before -Executable $exe -Port 47990 -IdentityFiles $files|Out-Null}catch{$failed=$true}
        $state=$global:BiRDLocalMigrationFixture
        if($scenario -in @('running','stopped','already-local','bound-lan','bound-lan-stopped')) {
            $expectedPath=if($scenario -like 'bound-lan*'){$before.PathName}else{$prefix+'0.0.0.0'}
            if($failed -or $state.Path -ne $expectedPath -or $state.Rules.Count -ne 3){throw "LAN configuration failed: $scenario"}
            if($state.State -ne $before.State){throw 'Original stopped/running state changed.'}
            if(($scenario -eq 'already-local' -or $scenario -like 'bound-lan*') -and ($state.Stops -or $state.Starts -or $state.Changes)){throw 'Already-local service was needlessly restarted or rebound.'}
            if($scenario -like 'bound-lan*') {
                Enable-LocalHostNetwork -Service (Get-CimInstance Win32_Service) -Executable $exe -Port 47990 -IdentityFiles $files|Out-Null
                if($state.Stops -or $state.Starts -or $state.Changes -or $state.Rules.Count -ne 3){throw 'Explicit LAN binding was not preserved on repeated enable.'}
            }
            if($scenario -eq 'running') {
                Enable-LocalHostNetwork -Service (Get-CimInstance Win32_Service) -Executable $exe -Port 47990 -IdentityFiles $files|Out-Null
                if($state.Stops -ne 1 -or $state.Changes -ne 1){throw 'Repeated explicit enable was not idempotent.'}
            }
        } elseif(!$failed){throw "Unsafe/failing scenario unexpectedly succeeded: $scenario"}
        elseif($scenario -in @('change-refused','start-failed')) {
            if($state.Path -ne ($prefix+'127.0.0.1') -or $state.State -ne 'Running' -or $state.Rules.Count){throw 'Listener/rules/running-state rollback failed.'}
        } elseif($state.Stops -or $state.Starts -or $state.Changes -or ($scenario -ne 'conflicting-rule' -and $state.Rules.Count)){throw 'Preflight refusal mutated the service or firewall.'}
        foreach($file in $files){if([IO.File]::ReadAllText($file) -ne 'inert identity fixture'){throw 'Identity fixture changed.'}}
        Write-Output "PASS actual LAN transaction: $scenario; identity retained"
    }
} finally {
    Remove-Variable -Name BiRDLocalMigrationFixture -Scope Global -ErrorAction SilentlyContinue
    if([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($root)) -ine $tempBase -or [IO.Path]::GetFileName($root) -notlike 'bird-local-migration-*'){throw 'Unexpected fixture cleanup path.'}
    Remove-Item -LiteralPath $root -Recurse -Force
}
