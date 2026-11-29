param([Parameter(Mandatory)][string]$ToolchainFile)
$ErrorActionPreference='Stop'
$project=Split-Path $PSScriptRoot -Parent
$java=(Get-Content -LiteralPath $ToolchainFile -Raw|ConvertFrom-Json).Java
$classes=Join-Path $project 'test-results/host-update-maintenance-classes'
New-Item -ItemType Directory -Path $classes -Force|Out-Null
$sources=@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'host-update-maintenance-tests') -Recurse -Filter '*.java' -File|ForEach-Object FullName)
$sources+=@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'birdseye-projection-tests/org/json') -Filter '*.java' -File|ForEach-Object FullName)
$sources+=@((Join-Path $project 'src/com/bird/watcher/HostUpdateMaintenance.java'),(Join-Path $project 'src/com/bird/watcher/HostUpdatePolicy.java'))
& (Join-Path (Split-Path $java) 'javac.exe') --release 11 -encoding UTF-8 -d $classes @sources
if($LASTEXITCODE){throw 'Maintenance fixture compilation failed'}
& $java -cp $classes com.bird.watcher.HostUpdateMaintenanceCheck
if($LASTEXITCODE){throw 'Maintenance checks failed'}
