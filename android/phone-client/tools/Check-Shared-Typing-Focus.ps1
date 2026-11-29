param([string]$ToolchainFile)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
if(!$ToolchainFile){throw 'Select the existing Android toolchain file explicitly.'}
$tools=Get-Content -LiteralPath $ToolchainFile -Raw|ConvertFrom-Json
$output=Join-Path $root 'test-results/shared-typing-classes'
New-Item -ItemType Directory -Path $output -Force|Out-Null
$sources=@((Join-Path $root 'src/com/bird/watcher/SharedTypingFocus.java'),(Join-Path $root 'src/com/bird/watcher/ManualPreview.java'),(Join-Path $PSScriptRoot 'shared-typing-tests/com/bird/watcher/SharedTypingFocusCheck.java'))
& (Join-Path (Split-Path $tools.Java) 'javac.exe') --release 8 -encoding UTF-8 -d $output @sources
if($LASTEXITCODE){throw 'Shared typing policy compilation failed.'}
& $tools.Java -cp $output com.bird.watcher.SharedTypingFocusCheck | Tee-Object -FilePath (Join-Path $root 'test-results/shared-typing-policy-proof.txt')
if($LASTEXITCODE){throw 'Shared typing policy checks failed.'}
