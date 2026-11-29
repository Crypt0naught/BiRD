$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$tempBase = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$fixture = Join-Path $tempBase ('bird-local-install-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
try {
    # Execute the real wrapper with inert child installers. No service or firewall is touched.
    $source = [IO.File]::ReadAllText((Join-Path $repo 'Install-BRDHostOnly.ps1'))
    $source = $source.Replace('Global\BetterRemoteDesktop.HostOnlyDeploy', ('Local\BiRD.Test.' + [guid]::NewGuid().ToString('N')))
    $source = $source.Replace("Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'BetterRemoteDesktop Service\State\host-only.json'",
        'Join-Path $PSScriptRoot ''host-only.json''')
    $wrapper = Join-Path $fixture 'Install-BRDHostOnly.ps1'
    [IO.File]::WriteAllText($wrapper, $source)
    @'
param([switch]$HostOnly,[switch]$HostOnlyTrayOnly,[string]$EnrollmentFile,[string]$NestRelay,[string]$DefaultMachineKind,[string]$ListenAddress='127.0.0.1',[string[]]$LanSubnet)
if ($HostOnlyTrayOnly) { [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'tray.txt'),'updated'); return }
@{kind='install';listen=$ListenAddress;subnets=$LanSubnet;hostOnly=[bool]$HostOnly;relay=$NestRelay}|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $PSScriptRoot 'receipt.json')
'@ | Set-Content -LiteralPath (Join-Path $fixture 'Install-BRDService.ps1')
    @'
param([switch]$HostPayloadOnly)
@{kind='update';preserve=[bool]$HostPayloadOnly}|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $PSScriptRoot 'receipt.json')
'@ | Set-Content -LiteralPath (Join-Path $fixture 'Update-BRDService.ps1')
    '[IO.File]::WriteAllText((Join-Path $PSScriptRoot ''network.txt''),''explicitly enabled'')' | Set-Content -LiteralPath (Join-Path $fixture 'Enable-BRDLocalNetwork.ps1')
    foreach ($scenario in @('workgroup','domain','cloud-only','existing','existing-enable','fresh-nest','existing-nest','existing-host-only')) {
        $global:BiRDHostLocalFixtureScenario = $scenario
        $networkReceipt = Join-Path $fixture 'network.txt'
        $trayReceipt = Join-Path $fixture 'tray.txt'
        if ($scenario -eq 'existing-host-only') { [IO.File]::WriteAllText((Join-Path $fixture 'host-only.json'),'{}') }
        if (Test-Path -LiteralPath $networkReceipt) { Remove-Item -LiteralPath $networkReceipt }
        function Get-CimInstance {
            param($ClassName,$Filter)
            if ($ClassName -eq 'Win32_Service') {
                if ($global:BiRDHostLocalFixtureScenario -like 'existing*') { return [pscustomobject]@{Name='BetterRemoteDesktop'} }
                return $null
            }
            if ($ClassName -ne 'Win32_ComputerSystem') { throw 'Unexpected system query.' }
            if ($global:BiRDHostLocalFixtureScenario -like 'existing*') { throw 'An upgrade must return before fresh network configuration.' }
            [pscustomobject]@{Model='Notebook';PartOfDomain=($global:BiRDHostLocalFixtureScenario -eq 'domain')}
        }
        if ($scenario -eq 'cloud-only') { & $wrapper -CloudOnly } elseif ($scenario -eq 'existing-enable') { & $wrapper -EnableLocal } elseif ($scenario -like '*-nest') { & $wrapper -NestRelay 'wss://nest.example.invalid/relay' } else { & $wrapper }
        $receipt = Get-Content -LiteralPath (Join-Path $fixture 'receipt.json') -Raw | ConvertFrom-Json
        if ($scenario -like 'existing*') {
            if ($receipt.kind -ne 'update' -or !$receipt.preserve) { throw 'Upgrade changed the network policy.' }
        } elseif ($scenario -eq 'cloud-only') {
            if ($receipt.listen -ne '127.0.0.1' -or $receipt.subnets) { throw 'Cloud Only did not retain loopback.' }
        } elseif ($receipt.listen -ne '0.0.0.0' -or @($receipt.subnets).Count -ne 1 -or $receipt.subnets[0] -ne 'LocalSubnet') {
            throw 'Fresh host did not select a scoped LAN listener.'
        }
        if ((Test-Path -LiteralPath $networkReceipt) -ne ($scenario -eq 'existing-enable')) { throw 'LAN migration did not require the explicit update selection.' }
        if ((Test-Path -LiteralPath $trayReceipt) -ne ($scenario -eq 'existing-host-only')) { throw 'Host Only tray staging escaped its update path.' }
        if ($scenario -eq 'fresh-nest' -and $receipt.relay -ne 'wss://nest.example.invalid/relay') { throw 'Public Nest routing was not forwarded to fresh staging.' }
        Write-Output "PASS actual Host Only wrapper: $scenario"
    }
    $tokens=$null; $errors=$null
    $ast=[Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'Install-BRDService.ps1'),[ref]$tokens,[ref]$errors)
    if ($errors.Count) { throw 'Service installer syntax failed.' }
    $guard = $ast.Find({param($n) $n -is [Management.Automation.Language.IfStatementAst] -and
        $n.Extent.Text.Contains('Extract the full BRD Windows Service package')},$true)
    if (!$guard) { throw 'Service package validation not found.' }
    $payload = Join-Path $fixture 'Host'
    New-Item -ItemType Directory -Path $payload | Out-Null
    foreach ($file in 'brd.exe','brd.dll','brd.runtimeconfig.json') { [IO.File]::WriteAllText((Join-Path $payload $file),'fixture') }
    $trayPayload = Join-Path $fixture 'missing-viewer.exe'
    $HostOnly = $false
    $HostOnlyTrayOnly = $true
    . ([scriptblock]::Create($guard.Extent.Text))
    Write-Output 'PASS Host Only tray update accepts the host runtime without a Viewer package'
    $lan = $ast.Find({param($n) $n -is [Management.Automation.Language.IfStatementAst] -and $n.Extent.Text.Contains("New-NetFirewallRule -Name 'BiRD-HostOnly-LAN'")},$true)
    if (!$lan) { throw 'Actual LAN firewall block not found.' }
    $script:rules=@(); $script:collision=$false
    function Get-NetFirewallRule { param($Name,$ErrorAction) if ($script:collision) { [pscustomobject]@{Name=$Name} } }
    function New-NetFirewallRule {
        param($Name,$DisplayName,$Direction,$Action,[string[]]$Profile,$Protocol,$LocalPort,[string[]]$RemoteAddress,$Program,$EdgeTraversalPolicy,$IcmpType)
        $script:rules += [pscustomobject]@{Name=$Name;Profile=$Profile;Protocol=$Protocol;Port=$LocalPort;Remote=$RemoteAddress;Program=$Program;Echo=$IcmpType;Direction=$Direction;Action=$Action;Edge=$EdgeTraversalPolicy}
    }
    $LanSubnet=@('LocalSubnet'); $Port=47990; $executable='C:\Fixture\brd.exe'; $addedLanRules=@()
    . ([scriptblock]::Create($lan.Extent.Text))
    if ($script:rules.Count -ne 3 -or $addedLanRules.Count -ne 3) { throw 'Expected exactly three tracked rules.' }
    foreach ($rule in $script:rules) {
        if (($rule.Profile -join ',') -ne 'Private,Domain' -or ($rule.Remote -join ',') -ne 'LocalSubnet' -or
            $rule.Direction -ne 'Inbound' -or $rule.Action -ne 'Allow' -or $rule.Edge -ne 'Block') { throw 'LAN rule escaped its intended scope.' }
    }
    if ($script:rules[0].Protocol -ne 'TCP' -or $script:rules[0].Port -ne 47990 -or $script:rules[0].Program -ne $executable -or
        $script:rules[1].Protocol -ne 'UDP' -or $script:rules[1].Port -ne 47990 -or $script:rules[1].Program -ne $executable -or
        $script:rules[2].Protocol -ne 'ICMPv4' -or $script:rules[2].Echo -ne 8) { throw 'Unexpected LAN protocols.' }
    Write-Output 'PASS actual firewall block: program-bound TCP and echo type 8, LocalSubnet, Private/Domain, no Public or edge traversal'
    $script:collision=$true; $script:rules=@(); $refused=$false
    try { . ([scriptblock]::Create($lan.Extent.Text)) } catch { $refused=$true }
    if (!$refused -or $script:rules.Count) { throw 'Fresh install altered an existing named firewall rule.' }
    Write-Output 'PASS actual firewall block: conflicting rules are refused before mutation'
} finally {
    Remove-Variable -Name BiRDHostLocalFixtureScenario -Scope Global -ErrorAction SilentlyContinue
    if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($fixture)) -ine $tempBase -or [IO.Path]::GetFileName($fixture) -notlike 'bird-local-install-*') { throw 'Unexpected fixture cleanup path.' }
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
