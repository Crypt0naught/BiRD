param([switch]$Test, [switch]$TestOnly, [switch]$Service, [switch]$Endpoint, [switch]$Suite, [switch]$HostOnly, [switch]$ClientSetup, [switch]$NestSetup, [switch]$Mcp,
    [version]$ReleaseVersion = '1.0.25', [long]$UpdateSequence, [string]$UpdatePublicKey, [string]$CaddyPath, [string]$UpdateSigningKey, [switch]$Offline,
    [string]$AndroidToolsPath, [string]$WireGuardDllPath, [string]$EmbeddedSshPythonPath,
    [string]$SigningThumbprint, [string]$SigningCertSha256, [string]$SignToolPath, [uri]$TimestampServer,
    [ValidateSet('CurrentUser','LocalMachine')][string]$SigningStoreLocation = 'CurrentUser')
$ErrorActionPreference = 'Stop'
$script:mcpReady = $false
$script:mcpArchive = $null
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = 'true'
$sdk = Join-Path $PSScriptRoot '.tools\dotnet\dotnet.exe'
if (!(Test-Path $sdk)) { $sdk = (Get-Command dotnet -ErrorAction Stop).Source }
$project = Join-Path $PSScriptRoot 'src\BetterRemoteDesktop\BetterRemoteDesktop.csproj'
$clientProject = Join-Path $PSScriptRoot 'src\BetterRemoteDesktop.Client\BetterRemoteDesktop.Client.csproj'
$clientOutput = Join-Path $PSScriptRoot 'dist\BetterRemoteDesktop-client-win-x64'
$client = Join-Path $clientOutput 'brd-client.exe'
$serviceZip = Join-Path $PSScriptRoot 'dist\BetterRemoteDesktop-service-win-x64.zip'
$readme = Join-Path $PSScriptRoot 'README.md'
$rootLicense = Join-Path $PSScriptRoot 'LICENSE'
$thirdPartyNotices = Join-Path $PSScriptRoot 'THIRD-PARTY-NOTICES.md'
$patentsDoc = Join-Path $PSScriptRoot 'PATENTS-AND-CODECS.md'
$localRouting = Join-Path $PSScriptRoot 'LOCAL-ROUTING.md'
$enableLocal = Join-Path $PSScriptRoot 'Enable-BRDLocalNetwork.ps1'
$sshSetup = Join-Path $PSScriptRoot 'New-BRDSshGatewayConfig.ps1'
$versionProperty = "-p:Version=$ReleaseVersion"
if (($UpdateSequence -gt 0) -ne (![string]::IsNullOrWhiteSpace($UpdatePublicKey))) {
    throw 'Supply a positive UpdateSequence and its release UpdatePublicKey together.'
}
if (![string]::IsNullOrWhiteSpace($UpdatePublicKey)) {
    $trimmedKey = $UpdatePublicKey.Trim()
    if ($trimmedKey.StartsWith('{')) {
        $parsedKey = ($trimmedKey | ConvertFrom-Json).publicKey
        if ([string]::IsNullOrWhiteSpace($parsedKey)) { throw 'UpdatePublicKey JSON did not contain a publicKey property.' }
        $UpdatePublicKey = $parsedKey.Trim()
    } else {
        $UpdatePublicKey = $trimmedKey
    }
    try { $keyBytes = [Convert]::FromBase64String($UpdatePublicKey) } catch { throw "UpdatePublicKey is not valid Base64: $_" }
    if ($keyBytes.Length -ne 91) { throw "UpdatePublicKey must decode to a 91-byte P-256 SubjectPublicKeyInfo (got $($keyBytes.Length) bytes)." }
}
$releaseProperties = @($versionProperty)
$shippingProperties = @('-p:IncludeSelfTests=false')
$offlineConfig = $null
if ($Offline) {
    $offlineConfig = Join-Path $PSScriptRoot 'NuGet.Offline.Config'
    '<configuration><packageSources><clear /></packageSources><auditSources><clear /></auditSources></configuration>' | Set-Content -LiteralPath $offlineConfig
    $releaseProperties += @("-p:RestoreConfigFile=$offlineConfig", '-p:NuGetAudit=false')
}
if ($UpdateSequence -gt 0) { $releaseProperties += @("-p:BrdUpdateSequence=$UpdateSequence", "-p:BrdUpdatePublicKey=$UpdatePublicKey") }

function Run-FullTestSuite {
    Write-Output '=== Building Release test assemblies ==='
    $epProj = Join-Path $PSScriptRoot 'src\BetterRemoteDesktop.Endpoint\BetterRemoteDesktop.Endpoint.csproj'
    $rlProj = Join-Path $PSScriptRoot 'src\BetterRemoteDesktop.Relay\BetterRemoteDesktop.Relay.csproj'
    $setupProj = Join-Path $PSScriptRoot 'src\BetterRemoteDesktop.Setup\BetterRemoteDesktop.Setup.csproj'
    foreach ($proj in @($project, $clientProject, $epProj, $rlProj)) {
        & $sdk build $proj -c Release --nologo @releaseProperties
        if ($LASTEXITCODE) { throw "Release test build failed for $proj (exit $LASTEXITCODE)." }
    }
    & $sdk restore $setupProj --nologo @releaseProperties
    if ($LASTEXITCODE) { throw "Setup restore failed for $setupProj (exit $LASTEXITCODE)." }

    $brdDll = Join-Path $PSScriptRoot 'src\BetterRemoteDesktop\bin\Release\net10.0-windows\brd.dll'
    $brdExe = Join-Path $PSScriptRoot 'src\BetterRemoteDesktop\bin\Release\net10.0-windows\brd.exe'
    $clientDll = Join-Path $PSScriptRoot 'src\BetterRemoteDesktop.Client\bin\Release\net10.0-windows\brd-client.dll'
    $endpointDll = Join-Path $PSScriptRoot 'src\BetterRemoteDesktop.Endpoint\bin\Release\net10.0-windows\brd-endpoint.dll'
    $relayDll = Join-Path $PSScriptRoot 'src\BetterRemoteDesktop.Relay\bin\Release\net10.0\bird-relay.dll'

    Write-Output '=== Running compliance & asset gates ==='
    $ps51 = Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe'
    & $ps51 -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Sync-BRDBirdsEyeAssets.ps1') -Check
    if ($LASTEXITCODE) { throw 'Bird''s Eye asset sync check failed.' }

    $bannedPngHashes = @(
        '55B7AE25B05A8AC2F8B4138F9B306E5B24A4F1711867C1346A418569C5D183B8E',
        '7A1D3D3F1C5840FA5F4000A43E292AFCA52882A149DF8E8285051646C6E81492',
        '6C8F4B859FC4997CD184A4086F9E16638D698D6472B97C0BDAD2423415730CE10',
        'FB428F89C98E8059751727E2BE11C029C05E06E12F3504DF4247349468E080DC'
    )
    $scanRoots = @((Join-Path $PSScriptRoot 'src'), (Join-Path $PSScriptRoot 'android'))
    foreach ($scanRoot in $scanRoots) {
        if (!(Test-Path -LiteralPath $scanRoot)) { continue }
        foreach ($png in (Get-ChildItem -LiteralPath $scanRoot -Filter '*.png' -Recurse -File)) {
            if ($png.FullName -match '\\(bin|obj|\.gradle|build)\\') { continue }
            $h = (Get-FileHash -LiteralPath $png.FullName -Algorithm SHA256).Hash.ToUpperInvariant()
            if ($h -in $bannedPngHashes) { throw "Forbidden third-party asset hash found at $($png.FullName) ($h)." }
        }
        $textExts = @('.cs','.csproj','.txt','.md','.json','.xml','.kt','.java','.gradle','.kts','.ps1','.js','.cjs','.html','.css')
        foreach ($item in (Get-ChildItem -LiteralPath $scanRoot -Recurse -File)) {
            if ($item.FullName -match '\\(bin|obj|\.gradle|build)\\') { continue }
            if ($item.Extension -notin $textExts) { continue }
            $raw = [IO.File]::ReadAllText($item.FullName)
            if ($raw -match 'C:\\Users\\(?!OtherUser\\)[A-Za-z0-9._-]+|@(?:gmail|outlook|hotmail)\.com') {
                throw "Hardcoded personal path or email found in $($item.FullName)."
            }
            if ($env:BIRD_FORBIDDEN_PATTERNS) {
                foreach ($pat in ($env:BIRD_FORBIDDEN_PATTERNS -split ',' | Where-Object { $_ })) {
                    if ($raw.IndexOf($pat.Trim(), [StringComparison]::OrdinalIgnoreCase) -ge 0) {
                        throw "Forbidden deployment literal found in $($item.FullName)."
                    }
                }
            }
            if ($item.Extension -eq '.cs' -and $raw -match 'ExecutionPolicy[^"\r\n]*Bypass|"-ExecutionPolicy"\s*,\s*"Bypass"') {
                throw "Banned -ExecutionPolicy Bypass spawn found in $($item.FullName)."
            }
            if ($scanRoot.EndsWith('\android', [StringComparison]::OrdinalIgnoreCase) -and (
                $raw.IndexOf('spake2-android', [StringComparison]::OrdinalIgnoreCase) -ge 0 -or
                $raw.IndexOf('libspake2.so', [StringComparison]::OrdinalIgnoreCase) -ge 0)) {
                throw "Removed LGPL spake2-android reference found in $($item.FullName)."
            }
        }
    }
    foreach ($reqDoc in @($rootLicense, $thirdPartyNotices, $patentsDoc, (Join-Path $PSScriptRoot 'src\BetterRemoteDesktop\Assets\AsyncSsh.LICENSE.txt'))) {
        if (!(Test-Path -LiteralPath $reqDoc -PathType Leaf) -or (Get-Item -LiteralPath $reqDoc).Length -lt 64) {
            throw "Required legal/license notice file is missing or empty: $reqDoc"
        }
    }
    foreach ($removedNotice in @('android\phone-client\assets\ADB-LGPL-3.0.txt', 'android\phone-client\assets\ADB-GPL-3.0.txt')) {
        if (Test-Path -LiteralPath (Join-Path $PSScriptRoot $removedNotice)) {
            throw "Removed copyleft notice still present: $removedNotice"
        }
    }
    Write-Output 'PASS compliance & asset gates'

    $javacCmd = Get-Command javac -ErrorAction SilentlyContinue
    $javaCmd = Get-Command java -ErrorAction SilentlyContinue
    if ($javacCmd -and $javaCmd) {
        Write-Output '=== Running clean-room Java SPAKE2 self-test ==='
        $spakeTmp = Join-Path ([IO.Path]::GetTempPath()) ('bird-spake2-test-' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $spakeTmp -Force | Out-Null
        try {
            & $javacCmd.Source --release 8 -Xlint:-options -encoding UTF-8 -d $spakeTmp `
                (Join-Path $PSScriptRoot 'android\phone-client\src\io\github\muntashirakon\crypto\spake2\Spake2Role.java') `
                (Join-Path $PSScriptRoot 'android\phone-client\src\io\github\muntashirakon\crypto\spake2\Spake2Context.java') `
                (Join-Path $PSScriptRoot 'tests\Spake2SelfTest.java')
            if ($LASTEXITCODE) { throw 'Clean-room SPAKE2 Java compilation failed.' }
            & $javaCmd.Source -cp $spakeTmp io.github.muntashirakon.crypto.spake2.Spake2SelfTest
            if ($LASTEXITCODE) { throw 'Clean-room SPAKE2 Java self-test failed.' }
        } finally {
            if (Test-Path -LiteralPath $spakeTmp) { Remove-Item -LiteralPath $spakeTmp -Recurse -Force }
        }
    }
    else {
        Write-Output 'SKIP Spake2SelfTest (javac/java not found on PATH)'
    }

    Write-Output '=== Running PowerShell script tests ==='
    $psFixtures = @(
        'HostLocalNetwork.Tests.ps1',
        'HostLocalMigration.Tests.ps1',
        'HostPayloadUpdate.Tests.ps1',
        'HostUpdateReadiness.Tests.ps1',
        'HostDiagnostics.Tests.ps1',
        'NestInstallerMonitor.Tests.ps1',
        'BirdboxAlertHealth.Tests.ps1',
        'TestPublisherCreation.Tests.ps1'
    )
    foreach ($fixture in $psFixtures) {
        Write-Output "--- PS test: $fixture ---"
        & $ps51 -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot "tests\$fixture")
        if ($LASTEXITCODE) { throw "PowerShell test failed: $fixture" }
    }
    Write-Output '--- PS test: BirdboxGuardInstaller.Tests.ps1 ---'
    $singleBrdOut = Join-Path $PSScriptRoot 'dist\BetterRemoteDesktop-test-singlefile-brd'
    & $sdk publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o $singleBrdOut --nologo @releaseProperties @shippingProperties
    if ($LASTEXITCODE) { throw 'Single-file brd publish for BirdboxGuardInstaller.Tests.ps1 failed.' }
    $singleBrdExe = Join-Path $singleBrdOut 'brd.exe'
    & $ps51 -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'tests\BirdboxGuardInstaller.Tests.ps1') -BrdPath $singleBrdExe
    if ($LASTEXITCODE) { throw 'PowerShell test failed: BirdboxGuardInstaller.Tests.ps1' }

    Write-Output '--- PS test: PublisherTrust.Tests.ps1 ---'
    $pubArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $PSScriptRoot 'tests\PublisherTrust.Tests.ps1'), '-DotnetPath', $sdk)
    if ($offlineConfig) { $pubArgs += @('-RestoreConfigFile', $offlineConfig) }
    & $ps51 @pubArgs
    if ($LASTEXITCODE) { throw 'PowerShell test failed: PublisherTrust.Tests.ps1' }

    Write-Output '--- PS test: NestSetup.Tests.ps1 ---'
    & $ps51 -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'tests\NestSetup.Tests.ps1') -Dotnet $sdk
    if ($LASTEXITCODE) { throw 'PowerShell test failed: NestSetup.Tests.ps1' }

    $nodeCmd = Get-Command node -ErrorAction SilentlyContinue
    if ($nodeCmd) {
        Write-Output '=== Running Node.js tests ==='
        & $nodeCmd.Source --check (Join-Path $PSScriptRoot 'src\BetterRemoteDesktop.Endpoint\WebViewer\app.js')
        if ($LASTEXITCODE) { throw 'Node syntax check failed: WebViewer/app.js' }
        & $nodeCmd.Source (Join-Path $PSScriptRoot 'tests\birdseye-native.test.cjs')
        if ($LASTEXITCODE) { throw 'Node test failed: birdseye-native.test.cjs' }
        & $nodeCmd.Source -e "try { require.resolve('playwright'); } catch { process.exit(1); }"
        if ($LASTEXITCODE -eq 0) {
            & $nodeCmd.Source (Join-Path $PSScriptRoot 'tests\birdseye-web.test.cjs')
            if ($LASTEXITCODE) { throw 'Node test failed: birdseye-web.test.cjs' }
        }
        else {
            Write-Output 'SKIP birdseye-web.test.cjs (playwright not installed)'
        }
    }

    Write-Output '=== Running headless C# self-tests ==='
    Write-Output '--- relay: --selftest ---'
    & $sdk $relayDll --selftest
    if ($LASTEXITCODE) { throw 'Relay self-test failed: --selftest' }

    $brdTests = @(
        'selftest','resourceselftest','presentationselftest','sshselftest','wireguardselftest','quicselftest',
        'agentselftest','secureattentionselftest','serviceupdateselftest','localinputlockselftest','hostupdateselftest',
        'viewerreconnectselftest','viewermediaselftest','vieweraudiointentselftest','routemigrationselftest',
        'routeswitchselftest','preparedvideoselftest','localroutingselftest','nesthandoffselftest',
        'handoffselftest','resumeselftest','fwzselftest','h264randomaccessselftest',
        'capturerecoveryselftest','nativevideoselftest','audio-render-clock-selftest',
        'aacaudioselftest','opusaudioselftest','audiorestartselftest','birdboxguardsetupselftest',
        'birdseyedesignselftest','host-connection-diagnostics-selftest','host-connection-trace-selftest',
        'session-read-diagnostic-selftest','reminder-client-selftest','artifacttransferselftest','file-mcp-selftest',
        'local-file-guard-selftest','mcp-connect-selftest','remotecallselftest','collaborationdiagnosticselftest',
        'inboxalertenrollmentselftest','inboxalerthealthselftest','nativeinboxqueueselftest',
        'birdboxalertguardselftest','inboxalertfreshnessselftest','clouddriveselftest','crs-support-selftest',
        'crs-selftest'
    )
    if (!$Offline) { $brdTests += 'publictimeselftest' }
    foreach ($t in $brdTests) {
        Write-Output "--- brd: $t ---"
        & $sdk $brdDll $t
        if ($LASTEXITCODE) { throw "brd self-test failed: $t" }
    }

    $clientTests = @(
        '--human-reply-selftest','--viewer-upgrade-selftest','--tray-cleanup-selftest','--admin-routing-selftest'
    )
    foreach ($t in $clientTests) {
        Write-Output "--- brd-client: $t ---"
        & $sdk $clientDll $t
        if ($LASTEXITCODE) { throw "brd-client self-test failed: $t" }
    }

    $endpointTests = @(
        'nestselftest','wireguardselftest','resourceselftest','mediahubselftest','envelopekeyselftest','identityselftest',
        'quicrelayselftest','relaybudgetselftest','bandwidthselftest','tvlinkselftest','sessionselftest','sessionhttpselftest',
        'machineaccessselftest','machine-management-selftest','codexpanelselftest','agenticselftest',
        'hostmigrationselftest','hostmigrationhttpselftest','recentactivityselftest','updatesigningselftest',
        'humanreplyselftest','workspacefeedselftest','collaborationselftest','reminderselftest',
        'scopedmessageselftest','workselftest','backupscheduleselftest','deviceloginselftest',
        'diagnosticsselftest','downloadselftest','androidtvstoreselftest','androiddownloadselftest','webviewerselftest','relayselftest'
    )
    foreach ($t in $endpointTests) {
        Write-Output "--- brd-endpoint: $t ---"
        & $sdk $endpointDll $t
        if ($LASTEXITCODE) { throw "brd-endpoint self-test failed: $t" }
    }

    Write-Output 'PASS Run-FullTestSuite completed all checks'
}

function Sign-HostUpdates {
    if (!$UpdateSigningKey) { return }
    if (!(Test-Path -LiteralPath $UpdateSigningKey -PathType Leaf)) { throw 'The existing publisher key is required.' }
    $singleHost = Join-Path $PSScriptRoot 'dist\BetterRemoteDesktop-update-host-win-x64'
    & $sdk publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o $singleHost --nologo @releaseProperties @shippingProperties
    if ($LASTEXITCODE) { throw 'Update host publish failed.' }
    $updates = Join-Path $PSScriptRoot 'dist\host-updates'
    & (Join-Path $PSScriptRoot 'New-BRDHostUpdate.ps1') -Executable (Join-Path $singleHost 'brd.exe') -Target 'brd.exe' -SigningKey $UpdateSigningKey -OutputDirectory $updates
    & (Join-Path $PSScriptRoot 'New-BRDHostUpdate.ps1') -Executable $client -Target 'brd-client.exe' -SigningKey $UpdateSigningKey -OutputDirectory $updates
}
function New-PosixZip([string[]]$Paths, [string]$DestinationPath) {
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    if (Test-Path -LiteralPath $DestinationPath) { Remove-Item -LiteralPath $DestinationPath -Force }
    $zip = [IO.Compression.ZipFile]::Open($DestinationPath, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($itemPath in $Paths) {
            $item = Get-Item -LiteralPath $itemPath
            if ($item.PSIsContainer) {
                $parentRoot = [IO.Path]::GetDirectoryName($item.FullName).TrimEnd('\', '/')
                foreach ($file in (Get-ChildItem -LiteralPath $item.FullName -Recurse -File)) {
                    $rel = $file.FullName.Substring($parentRoot.Length).TrimStart('\', '/').Replace('\', '/')
                    [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $rel, [IO.Compression.CompressionLevel]::Optimal)
                }
            }
            else {
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $item.FullName, $item.Name, [IO.Compression.CompressionLevel]::Optimal)
            }
        }
    }
    finally { $zip.Dispose() }
}

function Invoke-SignIfConfigured([string]$ArtifactPath) {
    if (!$SigningThumbprint) { return }
    if (!(Test-Path -LiteralPath $ArtifactPath -PathType Leaf)) { throw "Cannot sign missing artifact: $ArtifactPath" }
    $signScript = Join-Path $PSScriptRoot 'Sign-BRDWindowsArtifact.ps1'
    $args = @{
        Path = $ArtifactPath
        CertificateThumbprint = $SigningThumbprint
        CertificateSha256 = $SigningCertSha256
        TimestampServer = $TimestampServer
        StoreLocation = $SigningStoreLocation
        SignToolPath = $(if ($SignToolPath) { $SignToolPath } else { 'signtool.exe' })
    }
    & $signScript @args | Out-Null
}

function Publish-Client {
    & $sdk publish $clientProject -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o $clientOutput --nologo @releaseProperties @shippingProperties
    if ($LASTEXITCODE) { throw 'Client publish failed.' }
    Invoke-SignIfConfigured $client
}

function Publish-Service([switch]$SkipArchive, [switch]$HostOnlyPayload) {
    $name = if ($HostOnlyPayload) { "BiRD-HostOnly-$ReleaseVersion-win-x64" } else { 'BetterRemoteDesktop-service-win-x64' }
    $package = Join-Path $PSScriptRoot "dist\$name"
    $payload = Join-Path $package 'Host'
    $tray = Join-Path $package 'Tray'
    & $sdk publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:DebugType=None -o $payload --nologo @releaseProperties @shippingProperties
    if ($LASTEXITCODE) { throw 'Service host publish failed.' }
    $sshWorkerSrc = Join-Path $PSScriptRoot 'tools\EmbeddedSshWorker'
    if (Test-Path -LiteralPath $sshWorkerSrc -PathType Container) {
        $sshWorkerDst = Join-Path $payload 'EmbeddedSshWorker'
        New-Item -ItemType Directory -Path $sshWorkerDst -Force | Out-Null
        foreach ($wf in @('worker.py','windows_native.py','asyncssh-2.24.1-py3-none-any.whl')) {
            $wfSrc = Join-Path $sshWorkerSrc $wf
            if (Test-Path -LiteralPath $wfSrc -PathType Leaf) { Copy-Item -LiteralPath $wfSrc -Destination $sshWorkerDst -Force }
        }
    }
    if ($WireGuardDllPath) {
        if (!(Test-Path -LiteralPath $WireGuardDllPath -PathType Leaf)) { throw "Signed wireguard.dll not found at $WireGuardDllPath." }
        $wgSig = Get-AuthenticodeSignature -LiteralPath $WireGuardDllPath
        if ($wgSig.Status -ne 'Valid') { throw "Refusing to package unsigned or invalid wireguard.dll ($($wgSig.Status))." }
        Copy-Item -LiteralPath $WireGuardDllPath -Destination (Join-Path $payload 'wireguard.dll') -Force
    }
    if ($EmbeddedSshPythonPath) {
        if (!(Test-Path -LiteralPath (Join-Path $EmbeddedSshPythonPath 'python.exe') -PathType Leaf)) {
            throw "Embedded SSH portable Python not found at $EmbeddedSshPythonPath."
        }
        Copy-Item -LiteralPath $EmbeddedSshPythonPath -Destination (Join-Path $payload 'EmbeddedSshPython') -Recurse -Force
    }
    if ($SigningThumbprint) {
        if (!$SigningCertSha256 -or !$TimestampServer) { throw 'Supply -SigningCertSha256 and -TimestampServer alongside -SigningThumbprint.' }
        foreach ($bin in @((Join-Path $payload 'brd.exe'), (Join-Path $payload 'brd.dll'))) { Invoke-SignIfConfigured $bin }
    }
    $installer = Join-Path $PSScriptRoot 'Install-BRDService.ps1'
    $updater = Join-Path $PSScriptRoot 'Update-BRDService.ps1'
    if ($HostOnlyPayload) {
        $deploy = Join-Path $PSScriptRoot 'Install-BRDHostOnly.ps1'
        $instructions = Join-Path $PSScriptRoot 'HOST-ONLY.md'
        $hostTray = Join-Path $package 'HostTray'
        New-Item -ItemType Directory -Path $hostTray -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Show-BRDHostOnlyTray.ps1'),(Join-Path $PSScriptRoot 'Get-BRDCodexHandoff.ps1'),(Join-Path $PSScriptRoot 'src\BetterRemoteDesktop\Assets\BiRD.ico'),(Join-Path $PSScriptRoot 'src\BetterRemoteDesktop\TrayActivityDisplay.cs') -Destination $hostTray -Force
        $handoff = & (Join-Path $PSScriptRoot 'Get-BRDCodexHandoff.ps1') -Worker -NestUrl 'wss://nest-placeholder.invalid/relay'
        [IO.File]::WriteAllText((Join-Path $hostTray 'WorkerHandoff.txt'), ($handoff -join [Environment]::NewLine))
        $diagnostics = Join-Path $PSScriptRoot 'Read-BRDHostDiagnostics.ps1'
        Copy-Item -LiteralPath $installer,$updater,$deploy,$instructions,$diagnostics,$localRouting,$enableLocal,$rootLicense,$thirdPartyNotices,$patentsDoc -Destination $package
        $zip = "$package.zip"
        New-PosixZip -Paths @($payload,$hostTray,$installer,$updater,$deploy,$instructions,$diagnostics,$localRouting,$enableLocal,$rootLicense,$thirdPartyNotices,$patentsDoc) -DestinationPath $zip
        $setupProject = Join-Path $PSScriptRoot 'src\BetterRemoteDesktop.Setup\BetterRemoteDesktop.Setup.csproj'
        $setupOutput = Join-Path $package 'Setup'
        & $sdk publish $setupProject -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
            -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None @releaseProperties "-p:HostOnlyPayload=$zip" -o $setupOutput --nologo
        if ($LASTEXITCODE) { throw 'Host Only installer publish failed.' }
        $setup = Join-Path $setupOutput 'BiRD-HostOnly.exe'
        $check = Start-Process -FilePath $setup -ArgumentList '--verify-payload' -WindowStyle Hidden -Wait -PassThru
        try { if ($check.ExitCode -ne 0) { throw 'Host Only installer payload failed verification.' } }
        finally { $check.Dispose() }
        $diagnosticCheck = Start-Process -FilePath $setup -ArgumentList '--verify-diagnostics' -WindowStyle Hidden -Wait -PassThru
        try { if ($diagnosticCheck.ExitCode -ne 0) { throw 'Host Only diagnostics workflow failed verification.' } }
        finally { $diagnosticCheck.Dispose() }
        $installerPath = "$package.exe"
        Copy-Item -LiteralPath $setup -Destination $installerPath -Force
        Invoke-SignIfConfigured $installerPath
        Get-FileHash -Algorithm SHA256 -LiteralPath $installerPath | Format-List
        return
    }
    Copy-Item -LiteralPath $installer,$updater,$readme,$sshSetup,$localRouting,$enableLocal,$rootLicense,$thirdPartyNotices,$patentsDoc -Destination $package
    New-Item -ItemType Directory -Path $tray -Force | Out-Null
    Copy-Item -LiteralPath $client -Destination $tray
    $hostTray = Join-Path $package 'HostTray'
    New-Item -ItemType Directory -Path $hostTray -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Show-BRDHostOnlyTray.ps1'),(Join-Path $PSScriptRoot 'Get-BRDCodexHandoff.ps1'),(Join-Path $PSScriptRoot 'src\BetterRemoteDesktop\Assets\BiRD.ico'),(Join-Path $PSScriptRoot 'src\BetterRemoteDesktop\TrayActivityDisplay.cs') -Destination $hostTray -Force
    if ($SkipArchive) { return }
    New-PosixZip -Paths @($payload,$tray,$hostTray,$installer,$updater,$readme,$sshSetup,$localRouting,$enableLocal,$rootLicense,$thirdPartyNotices,$patentsDoc) -DestinationPath $serviceZip
    Get-FileHash -Algorithm SHA256 -LiteralPath $serviceZip | Format-List
}

function Publish-Mcp([switch]$UsePublished) {
    if ($script:mcpReady) { return }
    $coreOutput = Join-Path $PSScriptRoot 'dist\BetterRemoteDesktop-win-x64'
    $devOutput = Join-Path $PSScriptRoot 'dist\BetterRemoteDesktop-dev-win-x64'
    if (!$UsePublished) {
        & $sdk publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o $coreOutput --nologo @releaseProperties @shippingProperties
        if ($LASTEXITCODE) { throw 'MCP CLI publish failed.' }
        $devProject = Join-Path $PSScriptRoot 'src\BetterRemoteDesktop.Dev\BetterRemoteDesktop.Dev.csproj'
        & $sdk publish $devProject -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o $devOutput --nologo @releaseProperties @shippingProperties
        if ($LASTEXITCODE) { throw 'MCP developer wrapper publish failed.' }
    }
    $mcpPackage = Join-Path $PSScriptRoot "dist\BiRD-MCP-$ReleaseVersion-win-x64"
    New-Item -ItemType Directory -Path $mcpPackage -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $coreOutput 'brd.exe'),(Join-Path $devOutput 'brd-dev.exe'),
        (Join-Path $PSScriptRoot 'Install-BRDMcp.ps1'),(Join-Path $PSScriptRoot 'New-BRDNestUpdateLauncher.ps1'),
        (Join-Path $PSScriptRoot 'MCP.md'),(Join-Path $PSScriptRoot 'MCP-FILES.md'),(Join-Path $PSScriptRoot 'MCP-SESSION-SUCCESSION.md'),
        $localRouting,$rootLicense,$thirdPartyNotices,$patentsDoc -Destination $mcpPackage -Force
    $mcpFiles = @('brd.exe','brd-dev.exe','Install-BRDMcp.ps1','New-BRDNestUpdateLauncher.ps1',
        'MCP.md','MCP-FILES.md','MCP-SESSION-SUCCESSION.md','LOCAL-ROUTING.md','LICENSE','THIRD-PARTY-NOTICES.md','PATENTS-AND-CODECS.md')
    @{ version = [string]$ReleaseVersion; build = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $mcpPackage 'brd.exe')).ProductVersion
        files = @($mcpFiles | ForEach-Object {
            $file = Get-Item -LiteralPath (Join-Path $mcpPackage $_)
            @{ name = $_; length = $file.Length; sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash }
        }) } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $mcpPackage 'manifest.json')
    $script:mcpArchive = "$mcpPackage.zip"
    Compress-Archive -LiteralPath @($mcpFiles + 'manifest.json' | ForEach-Object { Join-Path $mcpPackage $_ }) -DestinationPath $script:mcpArchive -Force
    $script:mcpReady = $true
}

function Publish-Endpoint([switch]$SkipArchive) {
    Publish-Mcp
    Publish-Service -HostOnlyPayload
    Publish-Suite -WithoutNest
    $endpointProject = Join-Path $PSScriptRoot 'src\BetterRemoteDesktop.Endpoint\BetterRemoteDesktop.Endpoint.csproj'
    $package = Join-Path $PSScriptRoot 'dist\BetterRemoteDesktop-endpoint-win-x64'
    & $sdk publish $endpointProject -c Release -r win-x64 --self-contained true -p:DebugType=None -o (Join-Path $package 'App') --nologo @releaseProperties @shippingProperties
    if ($LASTEXITCODE) { throw 'Endpoint publish failed.' }
    & (Join-Path $PSScriptRoot 'Copy-BRDAndroidPayload.ps1') -Destination (Join-Path $package 'App\Android') -PlatformToolsDirectory $AndroidToolsPath -Offline:$Offline
    $downloads = Join-Path (Join-Path $package 'App') 'Downloads'
    New-Item -ItemType Directory -Path $downloads -Force | Out-Null
    Copy-Item -LiteralPath $client -Destination $downloads
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "dist\BiRD-ClientSetup-$ReleaseVersion-win-x64.exe") -Destination (Join-Path $downloads 'BiRD-Setup.exe')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "dist\BiRD-HostOnly-$ReleaseVersion-win-x64.exe") `
        -Destination (Join-Path $downloads 'BiRD-HostOnly.exe')
    $preview = Join-Path $downloads 'Preview'
    New-Item -ItemType Directory -Path $preview -Force | Out-Null
    Copy-Item -LiteralPath $script:mcpArchive -Destination $preview -Force
    @{ format = 1; preview = $true; packages = @(@{
        name = [IO.Path]::GetFileName($script:mcpArchive); version = [string]$ReleaseVersion
        source = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $package 'App\brd-endpoint.exe')).ProductVersion
        length = (Get-Item -LiteralPath $script:mcpArchive).Length
        sha256 = (Get-FileHash -LiteralPath $script:mcpArchive -Algorithm SHA256).Hash
    }) } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $preview 'manifest.json')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-BRDEndpoint.ps1'),
        (Join-Path $PSScriptRoot 'New-BRDNestShortcut.ps1'),
        (Join-Path $PSScriptRoot 'Open-BRDNestMonitor.ps1'),
        (Join-Path $PSScriptRoot 'src\BetterRemoteDesktop.Endpoint\Assets\Nest.ico'),$readme,$localRouting,$rootLicense,$thirdPartyNotices,$patentsDoc -Destination $package
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-BRDEndpoint.ps1') -Destination (Join-Path $package 'App\Manage-BRDEndpoint.ps1') -Force
    $caddy = Join-Path $package 'App\Caddy'
    $caddyExe = Join-Path $caddy 'caddy.exe'
    if ($CaddyPath) {
        New-Item -ItemType Directory -Path $caddy -Force | Out-Null
        Copy-Item -LiteralPath $CaddyPath -Destination $caddyExe -Force
        foreach ($notice in @('LICENSE','NOTICE')) {
            $sourceNotice = Join-Path (Split-Path -Parent (Resolve-Path -LiteralPath $CaddyPath).Path) $notice
            if (Test-Path -LiteralPath $sourceNotice -PathType Leaf) { Copy-Item -LiteralPath $sourceNotice -Destination $caddy -Force }
        }
    }
    elseif (Test-Path -LiteralPath $caddyExe) { Remove-Item -LiteralPath $caddyExe }
    if (!$SkipArchive) {
        $zip = Join-Path $PSScriptRoot 'dist\BetterRemoteDesktop-endpoint-win-x64.zip'
        Compress-Archive -Path "$package\*" -DestinationPath $zip -Force
        Get-FileHash -Algorithm SHA256 -LiteralPath $zip | Format-List
    }
}

function Publish-Suite([switch]$WithoutNest, [switch]$NestOnly) {
    if ($WithoutNest -and $NestOnly) { throw 'Select either client or Nest packaging.' }
    $dist = Join-Path $PSScriptRoot 'dist'
    $stage = Join-Path $dist ('Suite.stage-' + [guid]::NewGuid().ToString('N'))
    if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($stage)) -ine $dist) { throw 'Invalid suite staging path.' }
    New-Item -ItemType Directory -Path $stage | Out-Null
    try {
        $tree = New-Item -ItemType Directory -Path (Join-Path $stage 'Payload')
        if (!$NestOnly) {
            Copy-Item -LiteralPath (Join-Path $dist 'BetterRemoteDesktop-service-win-x64') -Destination (Join-Path $tree 'Client') -Recurse
        }
        if (!$WithoutNest) {
            Copy-Item -LiteralPath (Join-Path $dist 'BetterRemoteDesktop-endpoint-win-x64') -Destination (Join-Path $tree 'Nest') -Recurse
            if (!$NestOnly) { Remove-Item -LiteralPath (Join-Path $tree 'Nest\App\Downloads\brd-client.exe') }
        }
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-BRDSuite.ps1') -Destination $tree
        $payload = Join-Path $stage 'BiRD.Suite.zip'
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::CreateFromDirectory($tree.FullName, $payload)
        $setupProject = Join-Path $PSScriptRoot 'src\BetterRemoteDesktop.Setup\BetterRemoteDesktop.Setup.csproj'
        $setupOutput = Join-Path $stage 'Setup'
        $resource = if ($NestOnly) { "-p:NestSetupPayload=$payload" } elseif ($WithoutNest) { "-p:ClientSetupPayload=$payload" } else { "-p:SuitePayload=$payload" }
        & $sdk publish $setupProject -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true `
            -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None @releaseProperties $resource -o $setupOutput --nologo
        if ($LASTEXITCODE) { throw 'Suite installer publish failed.' }
        $setup = Join-Path $setupOutput 'BiRD-Setup.exe'
        $check = Start-Process -FilePath $setup -ArgumentList '--verify-payload' -WindowStyle Hidden -Wait -PassThru
        try { if ($check.ExitCode -ne 0) { throw 'The single-file installer payload did not verify.' } }
        finally { $check.Dispose() }
        $name = if ($NestOnly) { 'BiRD-NestSetup' } elseif ($WithoutNest) { 'BiRD-ClientSetup' } else { 'BiRD-Setup' }
        $installer = Join-Path $dist "$name-$ReleaseVersion-win-x64.exe"
        Copy-Item -LiteralPath $setup -Destination $installer -Force
        Invoke-SignIfConfigured $installer
        Get-FileHash -Algorithm SHA256 -LiteralPath $installer | Format-List
    }
    finally {
        if ([IO.Directory]::Exists($stage) -and ((Get-Item -LiteralPath $stage).Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) {
            [IO.Directory]::Delete($stage, $true)
        }
    }
}

if ($TestOnly) { Run-FullTestSuite; return }
if ($Test) { Run-FullTestSuite }

if ($Mcp) { Publish-Mcp; return }
if ($HostOnly) { Publish-Service -HostOnlyPayload; return }
if ($ClientSetup) { Publish-Client; Publish-Service -SkipArchive; Publish-Suite -WithoutNest; return }
if ($NestSetup) { Publish-Client; Publish-Service -SkipArchive; Publish-Endpoint -SkipArchive; Publish-Suite -NestOnly; return }
if ($Suite) { Publish-Client; Publish-Service -SkipArchive; Publish-Endpoint -SkipArchive; Publish-Suite; return }
if ($Endpoint) { Publish-Client; Publish-Service -SkipArchive; Publish-Endpoint; return }

if ($Service) {
    Publish-Client
    Publish-Service
    Sign-HostUpdates
    return
}
& $sdk build $project -c Release --nologo @releaseProperties
if ($LASTEXITCODE) { throw 'Build failed.' }
$output = Join-Path $PSScriptRoot 'dist\BetterRemoteDesktop-win-x64'
& $sdk publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o $output --nologo @releaseProperties @shippingProperties
if ($LASTEXITCODE) { throw 'Publish failed.' }
Publish-Client
$devProject = Join-Path $PSScriptRoot 'src\BetterRemoteDesktop.Dev\BetterRemoteDesktop.Dev.csproj'
$devOutput = Join-Path $PSScriptRoot 'dist\BetterRemoteDesktop-dev-win-x64'
& $sdk publish $devProject -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o $devOutput --nologo @releaseProperties @shippingProperties
if ($LASTEXITCODE) { throw 'Dev publish failed.' }
$dev = Join-Path $devOutput 'brd-dev.exe'
$developerZip = Join-Path $PSScriptRoot 'dist\BetterRemoteDesktop-developer-win-x64.zip'
Compress-Archive -LiteralPath $client,$dev,$readme,$sshSetup,$localRouting,$rootLicense,$thirdPartyNotices,$patentsDoc -DestinationPath $developerZip -Force
Publish-Mcp -UsePublished
Publish-Service
Sign-HostUpdates
Publish-Endpoint
Publish-Suite
Publish-Suite -NestOnly
Copy-Item -LiteralPath $client,$dev,$readme,$serviceZip -Destination $output
if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'VALIDATION.md')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'VALIDATION.md') -Destination $output
}
$zip = Join-Path $PSScriptRoot 'dist\BetterRemoteDesktop-win-x64.zip'
Compress-Archive -Path "$output\*" -DestinationPath $zip -Force
Get-FileHash -Algorithm SHA256 -LiteralPath $zip | Format-List
