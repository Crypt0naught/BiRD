param([Parameter(Mandatory)][string]$Dotnet, [string]$Bridge)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$endpoint = Join-Path $root 'src/BetterRemoteDesktop.Endpoint/bin/Release/net10.0-windows/brd-endpoint.dll'
$dev = Join-Path $root 'src/BetterRemoteDesktop.Dev/bin/Release/net10.0-windows/brd-dev.dll'
$fixture = Join-Path $root ('test-results/reservations-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture -Force | Out-Null
$nest = Join-Path $fixture 'nest'
$enrollment = Join-Path $fixture 'enrollment'
$runner = Join-Path $fixture 'runner'
$password = Join-Path $fixture 'password'
$session = Join-Path $fixture 'session.bin'
$second = Join-Path $fixture 'second.bin'
$pairing = Join-Path $fixture 'pairing.json'
$direct = Join-Path $fixture 'direct.json'
$seedFile = Join-Path $fixture 'seed'
$seedPairing = Join-Path $fixture 'seed-pairing.json'
$seedDirect = Join-Path $fixture 'seed-direct.json'
$lease = Join-Path $fixture 'lease.bin'
$tasks = Join-Path $fixture 'tasks.json'
$script = Join-Path $fixture 'job.ps1'
$result = Join-Path $fixture 'job-result.json'

function Start-Quiet([string]$Name, [string[]]$Arguments) {
    $quoted = $Arguments | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }
    Start-Process -FilePath $Dotnet -ArgumentList $quoted -PassThru -WindowStyle Hidden `
        -RedirectStandardError (Join-Path $fixture "$Name.err") -RedirectStandardOutput (Join-Path $fixture "$Name.log")
}
function Invoke-Dev([string[]]$Arguments, [string]$Rejection) {
    $raw = & $Dotnet $dev @Arguments
    $code = $LASTEXITCODE
    $response = $raw | ConvertFrom-Json
    if ($Rejection) {
        if ($code -ne 1 -or $response.ok -or $response.error -notlike $Rejection) {
            throw "Expected rejection for $($Arguments[0]), got $($response.error)"
        }
    } elseif ($code -ne 0 -or !$response.ok) {
        throw "$($Arguments[0]) failed: $($response.error)"
    }
    $response.data
}
function Assert($Condition, [string]$Message) { if (!$Condition) { throw $Message } }
function Wait-Port([int]$Port, $Process) {
    for ($i = 0; $i -lt 40; $i++) {
        if ($Process.HasExited) { throw "Test process $($Process.Id) exited; inspect $fixture" }
        $socket = [Net.Sockets.TcpClient]::new()
        try { $socket.Connect('127.0.0.1', $Port); return } catch { Start-Sleep -Milliseconds 250 } finally { $socket.Dispose() }
    }
    throw "Test port $Port did not listen"
}

Add-Type -TypeDefinition @'
using System;
using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

public static class SeedSessionProbe
{
    public static SslStream Connect(string host, int port, string pin, string token)
    {
        var tcp = new TcpClient(host, port);
        var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, _) =>
            cert != null && cert.GetCertHashString(HashAlgorithmName.SHA256).Equals(pin, StringComparison.OrdinalIgnoreCase));
        try
        {
            ssl.ReadTimeout = 8000;
            ssl.AuthenticateAsClient("BetterRemoteDesktop");
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { op = "auth", token });
            var header = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
            ssl.Write(header);
            ssl.Write(payload);
            ssl.ReadExactly(header);
            byte[] response = new byte[BinaryPrimitives.ReadInt32BigEndian(header)];
            ssl.ReadExactly(response);
            using var json = JsonDocument.Parse(response);
            if (!json.RootElement.GetProperty("ok").GetBoolean()) throw new InvalidOperationException("Direct Seed session failed authentication.");
            return ssl;
        }
        catch { ssl.Dispose(); throw; }
    }
}
'@

$listeners = @(1..3 | ForEach-Object {
    $socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $socket.Start()
    $socket
})
$port, $adminPort, $runnerPort = $listeners | ForEach-Object { $_.LocalEndpoint.Port }
$listeners | ForEach-Object { $_.Stop() }
$relay = "ws://127.0.0.1:$port/relay"

$nestProcess = $runnerProcess = $null
try {
    & $Dotnet $endpoint init --state $nest | Out-Null
    Assert ($LASTEXITCODE -eq 0) 'Nest init failed.'
    & $Dotnet $endpoint enroll --state $nest --machine-kind physical --name 'Host-A test runner' --url $relay --out $enrollment | Out-Null
    Assert ($LASTEXITCODE -eq 0) 'Nest enrollment failed.'
    $nestProcess = Start-Quiet 'nest' @($endpoint, 'run', '--state', $nest, '--port', $port, '--admin-port', $adminPort)
    Wait-Port $port $nestProcess
    $machine = (Invoke-Dev @('jobs-init', '--state', $runner, '--enrollment', $enrollment, '--port', $runnerPort)).machine
    # An unreachable LAN IP demonstrates that Cloud resolution uses the enrollment and pin.
    Invoke-Dev @('jobs-export', '--state', $runner, '--address', '192.0.2.44', '--out', $pairing) | Out-Null
    $config = Get-Content -LiteralPath $pairing -Raw | ConvertFrom-Json
    $config.host = '127.0.0.1'
    $config.route = 'direct'
    $config | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $direct
    @'
Add-Content -LiteralPath starts.log -Value 'start'
Write-Output 'before-disconnect'
Start-Sleep -Seconds 12
[Console]::Error.WriteLine('fixture stderr')
Write-Output 'after-reconnect'
'@ | Set-Content -LiteralPath $script
    ConvertTo-Json -InputObject @(@{
        name = 'disconnect-test'; executable = (Get-Command pwsh).Source
        arguments = @('-NoProfile', '-File', $script); workingDirectory = $fixture; timeoutSeconds = 60
    }) -Depth 4 | Set-Content -LiteralPath $tasks
    $runnerProcess = Start-Quiet 'runner' @($dev, 'jobs-host', '--state', $runner, '--tasks', $tasks)
    Wait-Port $runnerPort $runnerProcess

    $adminKey = (Get-Content -LiteralPath (Join-Path $nest 'endpoint.json') -Raw | ConvertFrom-Json).adminKey
    $headers = @{ Authorization = 'Bearer ' + $adminKey }
    $tagged = Invoke-RestMethod "http://127.0.0.1:$adminPort/admin/enrollments" -Method Post -Headers $headers `
        -ContentType 'application/json' -Body (@{ op = 'worker-tags'; hostId = $machine; tags = @('testing', 'build') } | ConvertTo-Json)
    Assert ($tagged.machines.Count -eq 1 -and $tagged.machines[0].workerTags -contains 'build') 'The runner was not tagged.'

    [guid]::NewGuid().ToString('N') | Set-Content -LiteralPath $password
    Invoke-Dev @('nest-register', '--session', $session, '--nest-url', $relay, '--username', 'runner-test', '--password-file', $password) | Out-Null
    Invoke-Dev @('nest-register', '--session', $second, '--nest-url', $relay, '--username', 'second-test', '--password-file', $password) | Out-Null
    $request = [guid]::NewGuid().ToString()
    $reserve = @('nest-reserve', '--session', $session, '--machine', $machine, '--id', $request, '--lease-file', $lease)
    Invoke-Dev $reserve '*Save the machine*' | Out-Null
    Assert (@(Invoke-Dev @('nest-assigned', '--session', $session)).Count -eq 0) 'A new worker account should wait for an assignment.'
    $uri = "http://127.0.0.1:$adminPort/admin/seeds"
    function Post-Grant($Command) {
        Invoke-RestMethod $uri -Method Post -Headers $headers -ContentType 'application/json' -Body ($Command | ConvertTo-Json)
    }
    for ($i = 0; $i -lt 25; $i++) {
        $grantOptions = Post-Grant @{ op = 'grant-options' }
        if ($grantOptions.hosts.Count -eq 1) { break }
        Start-Sleep -Milliseconds 200
    }
    Assert ($grantOptions.hosts.Count -eq 1 -and $grantOptions.hosts[0].kind -eq 'runner') 'The enrolled runner did not report its grant details.'
    Post-Grant @{ op = 'grant-access'; hostId = $machine; username = 'runner-test' } | Out-Null
    $assigned = @(Invoke-Dev @('nest-assigned', '--session', $session))
    Assert ($assigned.Count -eq 1 -and $assigned[0].machine -eq $machine -and $assigned[0].kind -eq 'runner') 'The selected worker did not receive its assignment.'
    Assert (@(Invoke-Dev @('nest-assigned', '--session', $second)).Count -eq 0) 'The grant was visible to an unassigned account.'
    Post-Grant @{ op = 'grant-access'; hostId = $machine; username = 'second-test' } | Out-Null
    for ($i = 0; $i -lt 12; $i++) {
        $listed = @(Invoke-Dev @('nest-machines', '--session', $session))
        if ($listed.Count -eq 1 -and $listed[0].online) { break }
        Start-Sleep -Milliseconds 250
    }
    Assert ($listed.Count -eq 1 -and $listed[0].online) 'Runner did not check in on startup.'
    $filtered = @(Invoke-Dev @('nest-machines', '--session', $session, '--tag', 'BUILD'))
    Assert ($filtered.Count -eq 1 -and $filtered[0].id -eq $machine) 'Worker tag did not select the assigned runner.'
    Assert (@(Invoke-Dev @('nest-machines', '--session', $session, '--tag', 'unmatched')).Count -eq 0) 'A nonmatching tag selected a runner.'
    Assert ((Invoke-Dev @('status', '--connection', $pairing)).hostname -eq $env:COMPUTERNAME) 'Cloud did not reach the correct host.'
    Assert ((Invoke-Dev @('status', '--session', $session, '--machine', $machine)).machine -eq $machine) 'The account grant could not authenticate to the runner.'
    if ($Bridge) {
        $messages = @(
            '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"smoke","version":"1"}}}',
            '{"jsonrpc":"2.0","method":"notifications/initialized"}',
            '{"jsonrpc":"2.0","id":2,"method":"tools/list"}',
            '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"bird_status","arguments":{}}}'
        )
        $responses = @($messages | & $Dotnet $Bridge 'Host-A fixture' $pairing $relay | ForEach-Object { $_ | ConvertFrom-Json })
        Assert ($LASTEXITCODE -eq 0 -and $responses.Count -eq 3 -and
            $responses[0].result.protocolVersion -eq '2025-11-25' -and
            $responses[1].result.tools[0].name -eq 'bird_status' -and $responses[1].result.tools[0].annotations.readOnlyHint -and
            $responses[2].result.structuredContent.authenticated -and $responses[2].result.structuredContent.port -eq $port) 'MCP discovery or pinned Cloud status failed.'
        Write-Output 'MCP discovery and authenticated status passed over the isolated Nest relay.'
    }
    $first = Invoke-Dev $reserve
    $retry = Invoke-Dev $reserve
    Assert ($first.expires -eq $retry.expires) 'A reservation retry changed expiry.'
    Invoke-Dev @('nest-reserve', '--session', $second, '--machine', $machine, '--id', [guid]::NewGuid().ToString(), '--lease-file', (Join-Path $fixture 'second-lease')) '*already reserved*' | Out-Null
    Invoke-Dev @('nest-release', '--session', $second, '--lease-file', $lease) '*No matching reservation*' | Out-Null
    Invoke-Dev @('job-tasks', '--session', $second, '--lease-file', $lease) '*reservation is no longer active*' | Out-Null
    Assert ((Invoke-Dev @('job-tasks', '--session', $session, '--lease-file', $lease)) -eq 'disconnect-test') 'Task discovery failed.'
    $job = [guid]::NewGuid().ToString()
    $begin = @('job-start', '--session', $session, '--lease-file', $lease, '--id', $job, '--name', 'disconnect-test')
    Assert ((Invoke-Dev $begin).state -eq 'running') 'Job did not start.'
    # The first client process and its relay socket are now gone. The task is still running.
    Start-Sleep -Seconds 2
    $lookup = @('job-status', '--session', $session, '--lease-file', $lease, '--id', $job)
    $resumed = Invoke-Dev $lookup
    Assert ($resumed.state -eq 'running' -and $resumed.stdout -match 'before-disconnect') 'A fresh client could not resume the active job.'
    Invoke-Dev $begin | Out-Null
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 600
        $done = Invoke-Dev ($lookup + @('--out', $result))
        if ($done.state -ne 'running') { break }
    }
    Assert ($done.state -eq 'succeeded' -and $done.exitCode -eq 0 -and
        $done.stdout -match 'after-reconnect' -and $done.stderr -match 'fixture stderr') 'Job result was incomplete.'
    Assert (@(Get-Content -LiteralPath (Join-Path $fixture 'starts.log')).Count -eq 1) 'Retry ran the same job twice.'
    Invoke-Dev @('nest-release', '--session', $session, '--lease-file', $lease) | Out-Null
    Invoke-Dev $lookup '*reservation is no longer active*' | Out-Null
    $grants = Post-Grant @{ op = 'seeds' }
    foreach ($access in $grants.access) { Post-Grant @{ op = 'seed-revoke'; id = $access.id } | Out-Null }
    Invoke-Dev @('status', '--session', $session, '--machine', $machine) '*has not granted*' | Out-Null

    $seed = Invoke-Dev @('seed-create', '--state', $runner, '--nest-url', $relay, '--address', '127.0.0.1')
    Assert ($seed.code -match '^[A-Z2-9]{12}$') 'Wrong Bird Seed format.'
    $seed.code.ToLowerInvariant() | Set-Content -LiteralPath $seedFile
    Invoke-Dev @('nest-seed', '--session', $session, '--seed-file', $seedFile, '--out', $seedPairing) | Out-Null
    Invoke-Dev @('nest-seed', '--session', $second, '--seed-file', $seedFile, '--out', (Join-Path $fixture 'unused.json')) '*expired, was used, or is invalid*' | Out-Null
    $seedConfig = Get-Content -LiteralPath $seedPairing -Raw | ConvertFrom-Json
    Assert ($seedConfig.token -ne $config.token -and $seedConfig.cloud[0].key -ne $config.cloud[0].key) 'Seed used a shared pairing secret.'
    $seedConfig.route = 'direct'
    $seedConfig | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $seedDirect
    Assert ((Invoke-Dev @('status', '--connection', $seedPairing)).machine -eq $machine) 'Cloud Seed failed.'
    Assert ((Invoke-Dev @('status', '--connection', $seedDirect)).machine -eq $machine) 'Direct Seed failed.'

    $access = Invoke-RestMethod $uri -Method Post -Headers $headers -ContentType 'application/json' -Body '{"op":"seeds"}'
    Assert ($access.access.Count -eq 1 -and $access.access[0].owner -eq 'runner-test') 'Nest admin could not see the active Seed.'
    $body = @{ op = 'seed-revoke'; id = $access.access[0].id } | ConvertTo-Json
    $held = [SeedSessionProbe]::Connect($seedConfig.host, $seedConfig.port, $seedConfig.fingerprint, $seedConfig.token)
    try {
        $revoked = Invoke-RestMethod $uri -Method Post -Headers $headers -ContentType 'application/json' -Body $body
        $timer = [Diagnostics.Stopwatch]::StartNew()
        try { $closed = $held.ReadByte() -eq -1 } catch [IO.IOException] { $closed = $true }
        Assert ($closed -and $timer.ElapsedMilliseconds -lt 7500) 'The active direct Seed session did not close after revocation.'
    } finally { $held.Dispose() }
    Assert ($revoked.access.Count -eq 0) 'Nest admin could not revoke the Seed.'
    Invoke-Dev @('status', '--connection', $seedPairing) '*No configured cloud endpoint*' | Out-Null
    Invoke-Dev @('status', '--connection', $seedDirect) '*Authentication failed*' | Out-Null
    Assert ((Invoke-Dev @('status', '--connection', $direct)).machine -eq $machine) 'Revoking Seed broke the independent JSON pairing.'
    [pscustomobject]@{ machine = $env:COMPUTERNAME; route = 'Nest relay on loopback'; job = $job; state = $done.state; exitCode = $done.exitCode;
        resumedWhileRunning = $true; launchCount = 1; workerTagFilter = $true; separateSeedAccess = $true; directAndCloudRevocation = $true;
        activeDirectSessionClosed = $true; namedWorkerGrant = $true; accountBoundLease = $true } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixture 'summary.json')
    Get-Content -LiteralPath (Join-Path $fixture 'summary.json')
} finally {
    foreach ($process in @($runnerProcess, $nestProcess)) {
        if ($process -and !$process.HasExited) { $process.Kill(); $process.WaitForExit() }
    }
    foreach ($file in @($password, $session, $second, $pairing, $direct, $seedFile, $seedPairing, $seedDirect, $lease,
        (Join-Path $nest 'endpoint.json'), (Join-Path $nest 'nest.bin'), (Join-Path $nest 'reservations.bin'),
        (Join-Path $enrollment 'cloud.json'), (Join-Path $enrollment 'cloud-viewers.json'),
        (Join-Path $runner 'cloud.json'), (Join-Path $runner 'cloud-viewers.json'), (Join-Path $runner 'host.json'), (Join-Path $runner 'host.pfx'))) {
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
    }
}
