param([Parameter(Mandatory)][string]$ToolchainFile)
$ErrorActionPreference='Stop'
$project=Split-Path $PSScriptRoot -Parent
$java=(Get-Content -LiteralPath $ToolchainFile -Raw|ConvertFrom-Json).Java
$classes=Join-Path $project 'test-results/recovery-classes'
New-Item -ItemType Directory -Path $classes -Force|Out-Null
$sources=@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'recovery-tests') -Filter '*.java' -Recurse -File|ForEach-Object FullName)
$sources+=Join-Path $project 'src/com/bird/watcher/ConnectionRecovery.java'
& (Join-Path (Split-Path $java) 'javac.exe') --release 11 -encoding UTF-8 -d $classes @sources
if($LASTEXITCODE){throw 'Recovery fixture compilation failed'}
& $java -cp $classes com.bird.watcher.ConnectionRecoveryCheck
if($LASTEXITCODE){throw 'Recovery fixture failed'}
