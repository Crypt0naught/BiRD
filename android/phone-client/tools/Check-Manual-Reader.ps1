#Requires -Version 7.0
param([string]$ToolchainFile)
$ErrorActionPreference='Stop'
$project=Split-Path $PSScriptRoot -Parent
if(!$ToolchainFile){$ToolchainFile=Join-Path (Split-Path $project -Parent) 'BiRD-Watcher-Android/.tools/paths.json'}
$java=(Get-Content -LiteralPath $ToolchainFile -Raw|ConvertFrom-Json).Java
$javac=Join-Path (Split-Path $java) 'javac.exe'
if(!(Test-Path -LiteralPath $java) -or !(Test-Path -LiteralPath $javac)){throw 'Select the existing Java toolchain metadata.'}
$root=Join-Path $project 'test-results/manual-reader'
$classes=Join-Path $root ('classes-'+[DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds())
New-Item -ItemType Directory -Path $classes -Force|Out-Null
$sources=@(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'manual-reader-tests') -Recurse -File -Filter '*.java'|ForEach-Object FullName)
$production=@((Join-Path $project 'src/com/bird/watcher/ManualPreviewVideo.java'),(Join-Path $project 'src/com/bird/watcher/ManualPreview.java'))
& $javac --release 8 -encoding UTF-8 -d $classes @sources @production
if($LASTEXITCODE){throw 'Manual reader fixture compilation failed.'}
$output=& $java '-Djava.awt.headless=true' -cp $classes com.bird.watcher.ManualReaderCheck
if($LASTEXITCODE){throw 'Manual reader fixture checks failed.'}
$output|Write-Output
$record=$output|Where-Object {$_ -like '{*'}|Select-Object -Last 1|ConvertFrom-Json
if(!$record -or $record.manualReaderChecks -lt 1){throw 'Manual reader proof record missing.'}
$proof=[ordered]@{schema=1;productionReaderSha256=(Get-FileHash -LiteralPath $production[0] -Algorithm SHA256).Hash;productionGeometrySha256=(Get-FileHash -LiteralPath $production[1] -Algorithm SHA256).Hash;runnerSha256=(Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash;result=$record;limitation='Android BitmapFactory is represented by ImageIO-backed interfaces; actual Android decoder acceptance requires the selected device test.'}
$proof|ConvertTo-Json -Depth 6|Set-Content -LiteralPath (Join-Path $root 'proof.json') -Encoding utf8
