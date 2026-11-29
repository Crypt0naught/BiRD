param(
    [Parameter(Mandatory)][string]$ToolchainFile,
    [Parameter(Mandatory)][string]$Serial,
    [Parameter(Mandatory)][string]$Fixture
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) -Parent
$tools = Get-Content -LiteralPath $ToolchainFile -Raw | ConvertFrom-Json
$run = [guid]::NewGuid().ToString('N')
$output = Join-Path $repo "test-results/opus-interop-$run"
$classes = Join-Path $output 'classes'
$dex = Join-Path $output 'dex'
$jar = Join-Path $output 'fixture.jar'
$remoteJar = "/data/local/tmp/bird-opus-$run.jar"
$remoteAudio = "/data/local/tmp/bird-opus-$run.audio"

function Check-Badge {
    if (!$env:BIRD_TEST_CODEX_THREAD -or !$env:BIRD_TEST_CLI -or !$env:BIRD_TEST_PAIRING) { throw 'Supply the current-chat BiRD test identity and existing protected connection.' }
    $status = ((& $env:BIRD_TEST_CLI status --protected-connection $env:BIRD_TEST_PAIRING 2>$null) -join [Environment]::NewLine) | ConvertFrom-Json
    $presence = $status.data.presence
    if (!$status.ok -or !$presence.badgeActive -or !$presence.activity.connected -or
        $presence.badgeActor.clientKind -ne 'codex' -or $presence.badgeActor.agentThread -ne $env:BIRD_TEST_CODEX_THREAD) {
        throw 'Current-chat active BiRD badge is required.'
    }
}
function Run([string]$Tool, [string[]]$Arguments) {
    & $Tool @Arguments
    if ($LASTEXITCODE) { throw "Opus fixture step failed ($LASTEXITCODE)." }
}

New-Item -ItemType Directory -Path $classes,$dex -Force | Out-Null
$sources = @(
    (Join-Path $PSScriptRoot 'OpusInterop.java'),
    (Join-Path $PSScriptRoot '../src/com/bird/watcher/media/AudioCorrection.java'),
    (Join-Path $PSScriptRoot '../src/com/bird/watcher/media/AudioPlayback.java'),
    (Join-Path $PSScriptRoot '../src/com/bird/watcher/media/AudioPlayout.java'),
    (Join-Path $PSScriptRoot '../src/com/bird/watcher/media/MediaClockRefresh.java'),
    (Join-Path $PSScriptRoot '../src/com/bird/watcher/media/PublicTimeCheck.java')
)
$javaBin = Split-Path $tools.Java -Parent
Run (Join-Path $javaBin 'javac.exe') (@('--release','8','-Xlint:-options','-encoding','UTF-8','-cp',$tools.AndroidJar,'-d',$classes) + $sources)
Run (Join-Path $javaBin 'jar.exe') @('--create','--file',$jar,'-C',$classes,'.')
Run $tools.Java @('-cp',(Join-Path $tools.BuildTools 'lib/d8.jar'),'com.android.tools.r8.D8','--min-api','29','--lib',$tools.AndroidJar,'--output',$dex,$jar)
Run (Join-Path $javaBin 'jar.exe') @('--update','--file',$jar,'-C',$dex,'classes.dex')

Check-Badge
try {
    Run $tools.Adb @('-s',$Serial,'push',$jar,$remoteJar)
    Run $tools.Adb @('-s',$Serial,'push',(Resolve-Path -LiteralPath $Fixture).Path,$remoteAudio)
    Check-Badge
    Run $tools.Adb @('-s',$Serial,'shell','app_process',"-Djava.class.path=$remoteJar",'/system/bin','com.bird.watcher.media.OpusInterop',$remoteAudio)
} finally {
    # Exact owned files only. Cleanup remains available after badge loss.
    & $tools.Adb -s $Serial shell rm -f $remoteJar $remoteAudio
}
