param([Parameter(Mandatory=$true)][string]$ToolchainFile)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$tools=Get-Content -LiteralPath $ToolchainFile -Raw|ConvertFrom-Json
$output=Join-Path $root 'test-results/text-focus-classes'
New-Item -ItemType Directory -Path $output -Force|Out-Null
$sources=@((Join-Path $root 'src/com/bird/watcher/ManualPreview.java'),(Join-Path $root 'src/com/bird/watcher/AutomaticTextFocus.java'),(Join-Path $root 'src/com/bird/watcher/TextFocusMetadata.java'))
$sources+=@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'text-focus-tests') -Recurse -Filter '*.java' -File|ForEach-Object FullName)
$sources+=@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'birdseye-projection-tests/org/json') -Filter '*.java' -File|ForEach-Object FullName)
& (Join-Path (Split-Path $tools.Java) 'javac.exe') --release 8 -encoding UTF-8 -d $output @sources
if($LASTEXITCODE){throw 'Automatic text focus compilation failed.'}
& $tools.Java -cp $output com.bird.watcher.AutomaticTextFocusCheck | Tee-Object -FilePath (Join-Path $root 'test-results/text-focus-policy-proof.txt')
if($LASTEXITCODE){throw 'Automatic text focus checks failed.'}
& $tools.Java -cp $output com.bird.watcher.TextFocusMetadataCheck | Tee-Object -FilePath (Join-Path $root 'test-results/text-focus-metadata-proof.txt')
if($LASTEXITCODE){throw 'Text focus metadata checks failed.'}
