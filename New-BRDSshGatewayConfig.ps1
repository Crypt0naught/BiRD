param(
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][string]$TargetsFile,
    [Parameter(Mandatory)][string]$PublicKeyFile,
    [string]$BrdExe,
    [ValidateRange(1024, 65535)][int]$Port = 2222,
    [ipaddress]$ListenAddress = [ipaddress]::Loopback
)
$ErrorActionPreference = 'Stop'

function GatewayPath([string]$Path) {
    $full = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    # Keep paths literal in both sshd_config and the Windows command shell.
    if ($full -cnotmatch '^[a-zA-Z]:\\[a-zA-Z0-9_ .()\\-]+$') {
        throw 'Gateway paths must be local and contain only letters, numbers, spaces, dots, parentheses, hyphens, or underscores.'
    }
    return $full
}

if (!$BrdExe) {
    $BrdExe = Join-Path $PSScriptRoot 'brd-dev.exe'
    if (!(Test-Path -LiteralPath $BrdExe -PathType Leaf)) { $BrdExe = Join-Path $PSScriptRoot 'Host\brd.exe' }
}
$binary = GatewayPath $BrdExe
$targets = GatewayPath $TargetsFile
$root = GatewayPath $Directory
if (!(Test-Path -LiteralPath $binary -PathType Leaf) -or !(Test-Path -LiteralPath $targets -PathType Leaf)) {
    throw 'Supply a BiRD gateway executable and an existing targets JSON file.'
}
if (Test-Path -LiteralPath $root) { throw 'Choose a new gateway directory.' }
if ($ListenAddress.Equals([ipaddress]::Any) -or $ListenAddress.Equals([ipaddress]::IPv6Any)) {
    throw 'Supply one specific listen address.'
}
$shell = (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\OpenSSH' -ErrorAction SilentlyContinue).DefaultShell
if ($shell -and $shell -ine (Join-Path $env:SystemRoot 'System32\cmd.exe')) {
    throw 'The generated forced command requires the default Windows OpenSSH shell (cmd.exe).'
}
$user = $env:USERNAME.ToLowerInvariant()
if ($user -cnotmatch '^[a-z0-9][a-z0-9._-]*$') { throw 'Run setup as a local Windows gateway account.' }
$key = (Get-Content -LiteralPath $PublicKeyFile -Raw).Trim()
if ($key -cnotmatch '^(ssh-ed25519|ssh-rsa|ecdsa-sha2-nistp(256|384|521)) [A-Za-z0-9+/]+={0,2}( [^\r\n]*)?$') {
    throw 'Supply a single OpenSSH public key.'
}
$keygen = (Get-Command ssh-keygen.exe -CommandType Application).Source

$acl = [System.Security.AccessControl.DirectorySecurity]::new()
$acl.SetAccessRuleProtection($true, $false)
$owner = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
$system = [System.Security.Principal.SecurityIdentifier]::new('S-1-5-18')
$acl.SetOwner($owner)
foreach ($sid in $owner, $system) {
    $acl.AddAccessRule([System.Security.AccessControl.FileSystemAccessRule]::new($sid, 'FullControl',
        'ContainerInherit,ObjectInherit', 'None', 'Allow'))
}
New-Item -ItemType Directory -Path $root | Out-Null
Set-Acl -LiteralPath $root -AclObject $acl
$hostKey = Join-Path $root 'ssh_host_ed25519_key'
$result = Start-Process -FilePath $keygen -ArgumentList ('-q -t ed25519 -N "" -f "{0}"' -f $hostKey) -Wait -PassThru -WindowStyle Hidden
if ($result.ExitCode) { throw 'OpenSSH could not generate the gateway host key.' }
$authorized = Join-Path $root 'authorized_keys'
$config = Join-Path $root 'sshd_config'
Set-Content -LiteralPath $authorized -Value $key -Encoding ascii
@"
Port $Port
ListenAddress $ListenAddress
HostKey "$($hostKey.Replace('\', '/'))"
AuthorizedKeysFile "$($authorized.Replace('\', '/'))"
AllowUsers $user
AuthenticationMethods publickey
PasswordAuthentication no
KbdInteractiveAuthentication no
PermitUserEnvironment no
PermitUserRC no
PermitTTY no
DisableForwarding yes
ForceCommand "$binary" ssh-gateway --config "$targets"
"@ | Set-Content -LiteralPath $config -Encoding ascii
[pscustomobject]@{ Config = $config; HostPublicKey = "$hostKey.pub"; Account = $user; Address = $ListenAddress; Port = $Port }
