param([string]$ToolchainFile)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
if(!$ToolchainFile){$ToolchainFile=Join-Path (Split-Path $root -Parent) 'BiRD-Watcher-Android/.tools/paths.json'}
$tools=Get-Content -LiteralPath $ToolchainFile -Raw|ConvertFrom-Json
$output=Join-Path $root 'test-results/manual-model-classes'
New-Item -ItemType Directory -Path $output -Force|Out-Null
$files=@((Join-Path $root 'src/com/bird/watcher/ManualPreview.java'),(Join-Path $root 'src/com/bird/watcher/ManualPreviewPreferences.java'))+@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'manual-model-tests') -Recurse -Filter '*.java' -File|ForEach-Object FullName)
& (Join-Path (Split-Path $tools.Java) 'javac.exe') --release 8 -encoding UTF-8 -d $output @files
if($LASTEXITCODE){throw 'Manual preview model compilation failed.'}
& $tools.Java -cp $output com.bird.watcher.ManualPreviewCheck (Join-Path $root 'test-results/manual-preview-prefs-fixture.json')|Tee-Object -FilePath (Join-Path $root 'test-results/manual-model-proof.txt')
if($LASTEXITCODE){throw 'Manual preview model checks failed.'}
