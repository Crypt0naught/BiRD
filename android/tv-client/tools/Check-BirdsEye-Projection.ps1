param([string]$ToolchainFile)
$ErrorActionPreference='Stop'
$project=Split-Path $PSScriptRoot -Parent
if(!$ToolchainFile){$ToolchainFile=Join-Path (Split-Path (Split-Path (Split-Path $project -Parent) -Parent) -Parent) 'BiRD-Watcher-Android/.tools/paths.json'}
$java=(Get-Content -LiteralPath $ToolchainFile -Raw|ConvertFrom-Json).Java
$classes=Join-Path $project 'test-results/birdseye-projection-classes'
New-Item -ItemType Directory -Path $classes -Force|Out-Null
$sources=@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'birdseye-projection-tests') -Recurse -Filter '*.java' -File|ForEach-Object FullName)
& (Join-Path (Split-Path $java) 'javac.exe') --release 8 -encoding UTF-8 -d $classes @sources (Join-Path $project 'src/com/bird/watcher/tv/BirdEyeProjection.java') (Join-Path $project 'src/com/bird/watcher/tv/ConnectionOwnership.java')
if($LASTEXITCODE){throw 'Projection fixture compilation failed'}
& $java -cp $classes com.bird.watcher.tv.BirdEyeProjectionCheck | Tee-Object -FilePath (Join-Path $project 'test-results/birdseye-projection-proof.txt')
if($LASTEXITCODE){throw 'Projection fixture checks failed'}
& $java -cp $classes com.bird.watcher.tv.ConnectionOwnershipCheck | Tee-Object -FilePath (Join-Path $project 'test-results/birdseye-order-proof.txt')
if($LASTEXITCODE){throw 'Connection ownership fixture checks failed'}
