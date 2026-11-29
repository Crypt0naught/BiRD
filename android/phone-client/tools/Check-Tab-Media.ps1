param([Parameter(Mandatory)][string]$ToolchainFile)
$ErrorActionPreference='Stop'
$project=Split-Path $PSScriptRoot -Parent
$java=(Get-Content -LiteralPath $ToolchainFile -Raw|ConvertFrom-Json).Java
$classes=Join-Path $project 'test-results/media-classes'
New-Item -ItemType Directory -Path $classes -Force|Out-Null
$sources=@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'media-tests') -Filter '*.java' -Recurse -File|ForEach-Object FullName)
$sources+=Join-Path $project 'src/com/bird/watcher/TabMediaPolicy.java'
& (Join-Path (Split-Path $java) 'javac.exe') --release 8 -encoding UTF-8 -d $classes @sources
if($LASTEXITCODE){throw 'Tab media policy compilation failed'}
& $java -cp $classes com.bird.watcher.TabMediaPolicyCheck
if($LASTEXITCODE){throw 'Tab media policy checks failed'}
