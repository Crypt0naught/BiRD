param([Parameter(Mandatory)][string]$ToolchainFile)
$ErrorActionPreference='Stop'
$project=Split-Path $PSScriptRoot -Parent
$java=(Get-Content -LiteralPath $ToolchainFile -Raw|ConvertFrom-Json).Java
$classes=Join-Path $project 'test-results/management-classes'
New-Item -ItemType Directory -Path $classes -Force|Out-Null
$sources=@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'management-tests') -Recurse -Filter '*.java' -File|ForEach-Object FullName)
$sources+=@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'birdseye-projection-tests/org/json') -Filter '*.java' -File|ForEach-Object FullName)
$sources+=@((Join-Path $project 'src/com/bird/watcher/MachineManagement.java'),(Join-Path $project 'src/com/bird/watcher/WorkspaceFeedPolicy.java'),(Join-Path $project 'src/com/bird/watcher/TabMediaPolicy.java'))
& (Join-Path (Split-Path $java) 'javac.exe') --release 8 -encoding UTF-8 -d $classes @sources
if($LASTEXITCODE){throw 'Machine management fixture compilation failed'}
& $java -cp $classes com.bird.watcher.MachineManagementCheck | Tee-Object -FilePath (Join-Path $project 'test-results/machine-management-proof.txt')
if($LASTEXITCODE){throw 'Machine management checks failed'}
