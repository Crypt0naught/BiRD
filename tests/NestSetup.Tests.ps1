param([Parameter(Mandatory)][string]$Dotnet)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$repo = Split-Path -Parent $PSScriptRoot
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$fixture = Join-Path $tempRoot ('bird-nest-setup-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
try {
    # Exercise the actual embedded-payload verifier without opening UI or installing anything.
    $required = @('Install-BRDSuite.ps1', 'Nest/Install-BRDEndpoint.ps1', 'Nest/App/brd-endpoint.exe',
        'Nest/Nest.ico', 'Nest/New-BRDNestShortcut.ps1', 'Nest/Open-BRDNestMonitor.ps1',
        'Nest/App/Downloads/brd-client.exe', 'Nest/App/Downloads/BiRD-Setup.exe', 'Nest/App/Downloads/BiRD-HostOnly.exe',
        'Nest/App/Downloads/Preview/manifest.json', 'Nest/App/Downloads/Preview/BiRD-MCP-1.0.23-win-x64.zip')
    foreach ($scenario in @('valid', 'missing-viewer', 'missing-endpoint', 'missing-mcp', 'extra-client')) {
        $case = Join-Path $fixture $scenario
        $tree = Join-Path $case 'Payload'
        New-Item -ItemType Directory -Path $tree -Force | Out-Null
        foreach ($entry in $required) {
            if ($scenario -eq 'missing-viewer' -and $entry -eq 'Nest/App/Downloads/brd-client.exe') { continue }
            if ($scenario -eq 'missing-endpoint' -and $entry -eq 'Nest/App/brd-endpoint.exe') { continue }
            if ($scenario -eq 'missing-mcp' -and $entry -like '*BiRD-MCP*') { continue }
            $file = Join-Path $tree $entry
            New-Item -ItemType Directory -Path (Split-Path -Parent $file) -Force | Out-Null
            Set-Content -LiteralPath $file -Value 'inert synthetic fixture'
        }
        if ($scenario -eq 'extra-client') {
            New-Item -ItemType Directory -Path (Join-Path $tree 'Client') | Out-Null
            Set-Content -LiteralPath (Join-Path $tree 'Client/private.txt') -Value 'inert synthetic fixture'
        }
        $zip = Join-Path $case 'payload.zip'
        [IO.Compression.ZipFile]::CreateFromDirectory($tree, $zip)
        $output = Join-Path $case 'Build'
        $buildLog = & $Dotnet build (Join-Path $repo 'src/BetterRemoteDesktop.Setup/BetterRemoteDesktop.Setup.csproj') `
            -c Release --no-restore --nologo '-p:Version=1.0.23' "-p:NestSetupPayload=$zip" -o $output 2>&1
        if ($LASTEXITCODE) { throw ($buildLog -join "`n") }
        & $Dotnet (Join-Path $output 'BiRD-Setup.dll') --verify-payload
        $expected = if ($scenario -eq 'valid') { 0 } else { 1 }
        if ($LASTEXITCODE -ne $expected) { throw "Unexpected Nest payload verification result: $scenario" }
        Write-Output "PASS Nest payload: $scenario (valid case also checks defaults, selection restrictions and elevation arguments)"
    }

    # Run only the real Nest installation branch with inert files and a mocked service query.
    $tokens = $null; $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'Install-BRDSuite.ps1'), [ref]$tokens, [ref]$errors)
    if ($errors.Count) { throw 'Suite installer syntax failed.' }
    $nest = $ast.EndBlock.Statements | Where-Object {
        $_ -is [Management.Automation.Language.IfStatementAst] -and $_.Clauses[0].Item1.Extent.Text -eq '$Nest'
    }
    if (@($nest).Count -ne 1) { throw 'Could not identify the actual Nest installation branch.' }
    $body = $nest.Clauses[0].Item2.Extent.Text
    $body = $body.Substring(1, $body.Length - 2)
    foreach ($scenario in @('nest-fresh', 'nest-update', 'suite-viewer', 'missing-viewer')) {
        & {
            $PSScriptRoot = Join-Path $fixture ('Install-' + $scenario)
            $programFiles = Join-Path $PSScriptRoot 'ProgramFiles'
            $NestPublicAddress = 'nest.example.invalid'; $UseCaddy = $false
            $downloads = Join-Path $PSScriptRoot 'Nest/App/Downloads'
            New-Item -ItemType Directory -Path $downloads -Force | Out-Null
            if ($scenario -ne 'missing-viewer') { Set-Content -LiteralPath (Join-Path $downloads 'brd-client.exe') -Value 'bundled viewer' }
            if ($scenario -eq 'suite-viewer') {
                New-Item -ItemType Directory -Path (Join-Path $PSScriptRoot 'Client/Tray') -Force | Out-Null
                Set-Content -LiteralPath (Join-Path $PSScriptRoot 'Client/Tray/brd-client.exe') -Value 'suite viewer'
            }
            $script = Join-Path $PSScriptRoot 'Nest/Install-BRDEndpoint.ps1'
            @'
param([switch]$UpdateOnly, [string]$PublicDomain, [switch]$UseCaddy)
@{UpdateOnly=[bool]$UpdateOnly; PublicDomain=$PublicDomain} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $PSScriptRoot 'called.json')
'@ | Set-Content -LiteralPath $script
            $service = if ($scenario -eq 'nest-update') {
                [pscustomobject]@{PathName=('"' + (Join-Path $programFiles 'BRD Endpoint\App\brd-endpoint.exe') + '" service --state "synthetic"')}
            } else { $null }
            function Get-CimInstance { $service }
            $branch = Join-Path $PSScriptRoot 'Branch.ps1'
            Set-Content -LiteralPath $branch -Value $body
            $failed = $false
            try { . $branch } catch { if ($scenario -ne 'missing-viewer') { throw }; $failed = $true }
            $receipt = Join-Path $PSScriptRoot 'Nest/called.json'
            if ($scenario -eq 'missing-viewer') {
                if (!$failed -or (Test-Path -LiteralPath $receipt)) { throw 'Missing viewer must fail before invoking the endpoint installer.' }
            }
            else {
                $call = Get-Content -LiteralPath $receipt -Raw | ConvertFrom-Json
                if ($call.UpdateOnly -ne ($scenario -eq 'nest-update')) { throw 'Nest update did not preserve the update-only path.' }
                if ($scenario -eq 'nest-update' -and $call.PublicDomain) { throw 'Update unexpectedly changed deployment settings.' }
                if ($scenario -ne 'nest-update' -and $call.PublicDomain -ne $NestPublicAddress) { throw 'Fresh setup lost the selected public address.' }
                $viewer = (Get-Content -LiteralPath (Join-Path $downloads 'brd-client.exe') -Raw).Trim()
                $expected = if ($scenario -eq 'suite-viewer') { 'suite viewer' } else { 'bundled viewer' }
                if ($viewer -ne $expected) { throw 'Incorrect viewer source.' }
            }
            Write-Output "PASS actual Nest install branch: $scenario"
        }
    }
}
finally {
    if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($fixture)) -ine $tempRoot -or
        [IO.Path]::GetFileName($fixture) -notlike 'bird-nest-setup-*') { throw 'Unexpected fixture cleanup path.' }
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
