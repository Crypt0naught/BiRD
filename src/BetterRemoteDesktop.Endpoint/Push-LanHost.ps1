$ErrorActionPreference = 'Stop'
[Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$session = $null
$drive = $null
$remoteFolder = $null
function Report([string]$stage, [int]$percent, [string]$message) {
    @{stage=$stage;percent=$percent;message=$message} | ConvertTo-Json -Compress | Write-Output
}
try {
    $request = [Console]::In.ReadToEnd() | ConvertFrom-Json
    $secret = ConvertTo-SecureString $request.password -AsPlainText -Force
    $credential = [pscredential]::new($request.username,$secret)
    $request.password = $null
    Report 'Connecting' -1 'Checking administrator access over Windows RPC and SMB…'
    $option = New-CimSessionOption -Protocol Dcom
    $session = New-CimSession -ComputerName $request.address -Credential $credential -SessionOption $option -OperationTimeoutSec 15
    $operatingSystem = Get-CimInstance -CimSession $session -ClassName Win32_OperatingSystem -OperationTimeoutSec 15
    if (!$operatingSystem.WindowsDirectory) { throw 'The target did not report its Windows directory.' }
    $name = 'BRD' + [Guid]::NewGuid().ToString('N')
    $slash = [char]92
    $share = [string]$slash + $slash + $request.address + $slash + 'ADMIN$'
    $drive = New-PSDrive -Name $name -PSProvider FileSystem -Root $share -Credential $credential -Scope Script
    $relative = Join-Path 'Temp' ('BiRD-deploy-' + [Guid]::NewGuid().ToString('N'))
    $remoteFolder = Join-Path ($name + ':' + $slash) $relative
    New-Item -ItemType Directory -Path $remoteFolder | Out-Null
    $uncFolder = Join-Path $share $relative
    $installer = Join-Path $uncFolder 'BiRD-HostOnly.exe'
    Report 'Connected' 100 ('Authenticated to ' + $request.address)
    $inputFile = [IO.File]::OpenRead($request.package)
    try {
        $outputFile = [IO.File]::Create($installer)
        try {
            $buffer = [byte[]]::new(1048576)
            $sent = 0L
            while (($count = $inputFile.Read($buffer,0,$buffer.Length)) -gt 0) {
                $outputFile.Write($buffer,0,$count); $sent += $count
                Report 'Transferring' ([int](100*$sent/$inputFile.Length)) ('Copied ' + $sent + ' of ' + $inputFile.Length + ' bytes')
            }
            $outputFile.Flush($true)
        } finally { $outputFile.Dispose() }
    } finally { $inputFile.Dispose() }
    if ((Get-FileHash -LiteralPath $installer).Hash -ne (Get-FileHash -LiteralPath $request.package).Hash) { throw 'The transferred installer did not match its source.' }
    $localTicket = Join-Path (Split-Path -Parent $request.package) 'bird-ticket.json'
    if (Test-Path -LiteralPath $localTicket -PathType Leaf) {
        Copy-Item -LiteralPath $localTicket -Destination (Join-Path $uncFolder 'bird-ticket.json') -Force
    }
    $targetFolder = Join-Path $operatingSystem.WindowsDirectory $relative
    $targetInstaller = Join-Path $targetFolder 'BiRD-HostOnly.exe'
    $exitMarker = Join-Path $targetFolder 'exit.txt'
    $script = '$ErrorActionPreference = ''Stop''; try { $p = Start-Process -FilePath ''' + $targetInstaller.Replace("'","''") +
        ''' -ArgumentList ''--quiet'' -WindowStyle Hidden -Wait -PassThru; [IO.File]::WriteAllText(''' + $exitMarker.Replace("'","''") +
        ''', [string]$p.ExitCode) } catch { [IO.File]::WriteAllText(''' + $exitMarker.Replace("'","''") + ''', ''failed'') }'
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($script))
    $command = '"' + (Join-Path $operatingSystem.WindowsDirectory 'System32/WindowsPowerShell/v1.0/powershell.exe') + '" -NoProfile -NonInteractive -EncodedCommand ' + $encoded
    Report 'Installing' -1 'Starting the quiet Host Only installer with the supplied administrator account…'
    $created = Invoke-CimMethod -CimSession $session -ClassName Win32_Process -MethodName Create -Arguments @{CommandLine=$command} -OperationTimeoutSec 15
    if ($created.ReturnValue -ne 0) { throw ('Windows rejected the remote installation. Error ' + $created.ReturnValue + '.') }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $marker = Join-Path $uncFolder 'exit.txt'
    while (!(Test-Path -LiteralPath $marker)) {
        if ($watch.Elapsed.TotalMinutes -gt 8) { throw 'Installation is still running after eight minutes. Check the target before retrying; it may still finish.' }
        Report 'Installing' -1 ('Waiting for installation (' + [int]$watch.Elapsed.TotalSeconds + ' seconds)…')
        Start-Sleep -Seconds 2
    }
    $fs = [IO.File]::OpenRead($marker)
    try {
        $buf = [byte[]]::new(64)
        $n = $fs.Read($buf, 0, $buf.Length)
        $result = [Text.Encoding]::UTF8.GetString($buf, 0, $n).Trim()
    } finally { $fs.Dispose() }
    if ($result -ne '0') { throw ('Host Only installation failed. Exit result: ' + $result) }
    Report 'Verifying' -1 'Checking the installed Windows service…'
    $service = Get-CimInstance -CimSession $session -ClassName Win32_Service -Filter "Name='BetterRemoteDesktop'" -OperationTimeoutSec 15
    if (!$service -or $service.State -ne 'Running') { throw 'The installer exited successfully, but the BiRD host service is not running.' }
    Report 'Succeeded' 100 'Host Only installed successfully; the Windows service is running.'
} catch {
    Report 'Failed' 0 ($_.Exception.Message + ' Verify administrator rights, ADMIN$ access, Windows RPC/WMI firewall rules, and remote management policy.')
    exit 1
} finally {
    if ($remoteFolder -and $drive) { Remove-Item -LiteralPath $remoteFolder -Recurse -Force -ErrorAction SilentlyContinue }
    if ($session) { Remove-CimSession $session }
    if ($drive) { Remove-PSDrive -Name $drive.Name -Scope Script -ErrorAction SilentlyContinue }
}
