param(
    [Parameter(Mandatory)][string]$Source,
    [Parameter(Mandatory)][string]$Destination,
    [Parameter(Mandatory)][string]$DefaultRelay
)

$relay = [uri]$DefaultRelay
if ($DefaultRelay.Length -gt 512 -or !$relay.IsAbsoluteUri -or $relay.Scheme -cne 'wss' -or !$relay.Host -or
    $relay.UserInfo -or $relay.Query -or $relay.Fragment -or $relay.AbsolutePath -eq '/') {
    throw 'Use a public wss:// Nest relay URL.'
}
$config = [IO.File]::ReadAllText($Source)
if (!$config.Contains('DEFAULT_RELAY=""')) { throw 'The Android relay build setting is missing.' }
$value = $relay.AbsoluteUri | ConvertTo-Json -Compress
[IO.File]::WriteAllText($Destination, $config.Replace('DEFAULT_RELAY=""', ('DEFAULT_RELAY=' + $value)))
