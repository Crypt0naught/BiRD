#Requires -RunAsAdministrator
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$programFiles = [Environment]::GetFolderPath('ProgramFiles')
$endpoint = Join-Path $programFiles 'BRD Endpoint\App\brd-endpoint.exe'
$desktop = [Environment]::GetFolderPath('CommonDesktopDirectory')
if (!$desktop -or !(Test-Path -LiteralPath $endpoint -PathType Leaf)) { throw 'Install BiRD Nest before creating its desktop shortcut.' }

# Explorer must be able to read this icon before the monitor is elevated.
$icons = Join-Path $programFiles 'BiRD Nest Launcher'
$admin = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$acl = [Security.AccessControl.DirectorySecurity]::new()
$acl.SetAccessRuleProtection($true, $false)
$acl.SetOwner($admin)
foreach ($sid in @('S-1-5-32-544', 'S-1-5-18', 'S-1-5-11')) {
    $rights = if ($sid -eq 'S-1-5-11') { 'ReadAndExecute' } else { 'FullControl' }
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        [Security.Principal.SecurityIdentifier]::new($sid), $rights, 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
}
if (Test-Path -LiteralPath $icons) {
    $item = Get-Item -LiteralPath $icons -Force
    if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'The Nest icon directory is invalid.' }
    Set-Acl -LiteralPath $icons -AclObject $acl
}
elseif ($PSVersionTable.PSEdition -eq 'Desktop') { [IO.Directory]::CreateDirectory($icons, $acl) | Out-Null }
else { [IO.FileSystemAclExtensions]::CreateDirectory($acl, $icons) | Out-Null }

function Install-NestShortcutAsset([string]$Name) {
    $source = Join-Path $PSScriptRoot $Name
    $bytes = [IO.File]::ReadAllBytes($source)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $hash = ([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-', '') }
    finally { $sha.Dispose() }
    $asset = Join-Path $icons ([IO.Path]::GetFileNameWithoutExtension($Name) + '-' + $hash.Substring(0, 16) + [IO.Path]::GetExtension($Name))
    if (!(Test-Path -LiteralPath $asset)) {
        # Create the file here so it inherits the Explorer-readable ACL.
        $staged = Join-Path $icons ([guid]::NewGuid().ToString('N') + '.tmp')
        try {
            [IO.File]::WriteAllBytes($staged, $bytes)
            try { [IO.File]::Move($staged, $asset) }
            catch [IO.IOException] { if (![IO.File]::Exists($asset)) { throw } }
        }
        finally { if (Test-Path -LiteralPath $staged -PathType Leaf) { Remove-Item -LiteralPath $staged -Force } }
    }
    if ((Get-Item -LiteralPath $asset -Force).Attributes -band [IO.FileAttributes]::ReparsePoint -or
        (Get-FileHash -LiteralPath $asset).Hash -cne $hash) { throw 'The Nest shortcut asset could not be verified.' }
    return $asset
}

function Write-NestDesktopShortcut([string]$Path, [string]$Launcher, [string]$Icon) {
    $powershell = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    $shell = New-Object -ComObject WScript.Shell
    try {
        $shortcut = $shell.CreateShortcut($Path)
        try {
            $shortcut.TargetPath = $powershell
            $shortcut.WorkingDirectory = Split-Path -Parent $powershell
            $shortcut.Arguments = '-NoProfile -WindowStyle Hidden -ExecutionPolicy RemoteSigned -File "' + $Launcher + '"'
            $shortcut.IconLocation = "$Icon,0"
            $shortcut.Description = 'BiRD Nest'
            $shortcut.Save()
        }
        finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shortcut) }
    }
    finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) }
}

$shortcutPath = Join-Path $desktop 'BiRD Nest.lnk'
if ((Test-Path -LiteralPath $shortcutPath) -and ((Get-Item -LiteralPath $shortcutPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'The existing Nest desktop shortcut is linked.'
}
Write-NestDesktopShortcut $shortcutPath (Install-NestShortcutAsset 'Open-BRDNestMonitor.ps1') (Install-NestShortcutAsset 'Nest.ico')
Write-Output 'Open BiRD Nest from the desktop to manage the relay.'
