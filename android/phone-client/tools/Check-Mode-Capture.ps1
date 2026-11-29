param([Parameter(Mandatory=$true)][string]$ToolchainFile)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$tools=Get-Content -LiteralPath $ToolchainFile -Raw|ConvertFrom-Json
$output=Join-Path $root 'test-results/mode-capture-classes'
New-Item -ItemType Directory -Path $output -Force|Out-Null
$sources=@((Join-Path $root 'src/com/bird/watcher/ModeCaptureIntent.java'),(Join-Path $PSScriptRoot 'mode-capture-tests/com/bird/watcher/ModeCaptureCheck.java'))
& (Join-Path (Split-Path $tools.Java) 'javac.exe') --release 8 -encoding UTF-8 -d $output @sources
if($LASTEXITCODE){throw 'Mode capture compilation failed.'}
& $tools.Java -cp $output com.bird.watcher.ModeCaptureCheck | Tee-Object -FilePath (Join-Path $root 'test-results/mode-capture-proof.txt')
if($LASTEXITCODE){throw 'Mode capture checks failed.'}
