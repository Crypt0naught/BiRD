param([Parameter(Mandatory)][string]$ToolchainFile)
$ErrorActionPreference='Stop'
$project=Split-Path $PSScriptRoot -Parent
$java=(Get-Content -LiteralPath $ToolchainFile -Raw|ConvertFrom-Json).Java
$classes=Join-Path $project 'test-results/workspace-classes'
New-Item -ItemType Directory -Path $classes -Force|Out-Null
$sources=@((Join-Path $PSScriptRoot 'workspace-tests/WorkspaceFeedPolicyCheck.java'),(Join-Path $project 'src/com/bird/watcher/WorkspaceFeedPolicy.java'))
& (Join-Path (Split-Path $java) 'javac.exe') --release 8 -encoding UTF-8 -d $classes @sources
if($LASTEXITCODE){throw 'Workspace policy compilation failed'}
& $java -cp $classes com.bird.watcher.WorkspaceFeedPolicyCheck
if($LASTEXITCODE){throw 'Workspace policy checks failed'}
