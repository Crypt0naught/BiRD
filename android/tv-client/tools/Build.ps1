param([string]$ToolchainFile,[string]$SigningKey,[Alias('CastRelay')][string]$DefaultRelay)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
$pathsFile = if ($ToolchainFile) { $ToolchainFile } else { Join-Path $projectRoot '.tools\paths.json' }
if (!(Test-Path -LiteralPath $pathsFile)) { $pathsFile = Join-Path (Split-Path $projectRoot -Parent) 'BiRD-Watcher-Android/.tools/paths.json' }
if (!(Test-Path -LiteralPath $pathsFile)) { throw 'Run tools/Bootstrap.ps1 first.' }
$tools = Get-Content -LiteralPath $pathsFile -Raw | ConvertFrom-Json
$manifest = ([xml](Get-Content -LiteralPath (Join-Path $projectRoot 'AndroidManifest.xml') -Raw)).manifest
$versionName = $manifest.GetAttribute('versionName','http://schemas.android.com/apk/res/android')
$versionCode = $manifest.GetAttribute('versionCode','http://schemas.android.com/apk/res/android')
$configSource = Join-Path $projectRoot 'src/com/bird/watcher/tv/BuildConfig.java'
$versionSource = Get-Content -LiteralPath $configSource -Raw
if (!$versionSource.Contains("VERSION_NAME=`"$versionName`"") -or !$versionSource.Contains("VERSION_CODE=$versionCode;")) { throw 'BuildConfig and manifest version differ.' }
$javaBin = Split-Path $tools.Java
$outputRoot = Join-Path $projectRoot 'build'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
$buildRoot = Join-Path $outputRoot $stamp
$classes = Join-Path $buildRoot 'classes'
$dex = Join-Path $buildRoot 'dex'
New-Item -ItemType Directory -Path $classes,$dex -Force | Out-Null
function Run([string]$Tool,[string[]]$Arguments) { & $Tool @Arguments; if ($LASTEXITCODE) { throw "Build step failed: $([IO.Path]::GetFileName($Tool)) ($LASTEXITCODE)" } }
$aapt2 = Join-Path $tools.BuildTools 'aapt2.exe'
$resourceArchive = Join-Path $buildRoot 'resources.zip'
$unsigned = Join-Path $buildRoot 'unsigned.apk'
$aligned = Join-Path $buildRoot 'aligned.apk'
Run $aapt2 @('compile','--dir',(Join-Path $projectRoot 'res'),'-o',$resourceArchive)
Run $aapt2 @('link','-I',$tools.AndroidJar,'--manifest',(Join-Path $projectRoot 'AndroidManifest.xml'),'-A',(Join-Path $projectRoot 'assets'),'--min-sdk-version','29','--target-sdk-version','35','-o',$unsigned,$resourceArchive)
$sources = @(Get-ChildItem -LiteralPath (Join-Path $projectRoot 'src') -Filter '*.java' -Recurse -File | ForEach-Object FullName)
$sources += @(Get-ChildItem -LiteralPath (Join-Path $projectRoot '../shared/src') -Filter '*.java' -Recurse -File | ForEach-Object FullName)
if ($DefaultRelay) {
    $generated = Join-Path $buildRoot 'BuildConfig.java'
    & (Join-Path $projectRoot '../shared/Write-AndroidRelayConfig.ps1') -Source $configSource -Destination $generated -DefaultRelay $DefaultRelay
    $sources = @($sources | Where-Object { $_ -ine $configSource }) + $generated
}
Run (Join-Path $javaBin 'javac.exe') (@('--release','8','-Xlint:-options','-encoding','UTF-8','-classpath',$tools.AndroidJar,'-d',$classes)+$sources)
$jar = Join-Path $buildRoot 'classes.jar'
Run (Join-Path $javaBin 'jar.exe') @('--create','--file',$jar,'-C',$classes,'.')
Run $tools.Java @('-cp',(Join-Path $tools.BuildTools 'lib\d8.jar'),'com.android.tools.r8.D8','--min-api','29','--lib',$tools.AndroidJar,'--output',$dex,$jar)
Run (Join-Path $javaBin 'jar.exe') @('--update','--file',$unsigned,'-C',$dex,'classes.dex')
Run (Join-Path $tools.BuildTools 'zipalign.exe') @('-f','4',$unsigned,$aligned)
$private = Join-Path $projectRoot 'private'
New-Item -ItemType Directory -Path $private -Force | Out-Null
$keystore = if ($SigningKey) { $SigningKey } else { Join-Path $private 'development.keystore' }
if ($SigningKey -and !(Test-Path -LiteralPath $SigningKey)) { throw 'The selected TV signing key does not exist.' }
if (!(Test-Path -LiteralPath $keystore)) { Run (Join-Path $javaBin 'keytool.exe') @('-genkeypair','-keystore',$keystore,'-storepass','android','-keypass','android','-alias','bird-development','-keyalg','RSA','-keysize','3072','-validity','10000','-dname','CN=BiRD Watcher TV Development,O=BiRD') }
$version = ([xml](Get-Content -LiteralPath (Join-Path $projectRoot 'AndroidManifest.xml') -Raw)).manifest.GetAttribute('versionName','http://schemas.android.com/apk/res/android')
$apk = Join-Path $outputRoot "BiRD-Watcher-TV-$version-sideload.apk"
$ksAlias = if ($env:BIRD_ANDROID_TV_KEY_ALIAS) { $env:BIRD_ANDROID_TV_KEY_ALIAS } else { 'bird-development' }
$hadKsPass = Test-Path Env:BIRD_ANDROID_TV_KS_PASS
$hadKeyPass = Test-Path Env:BIRD_ANDROID_TV_KEY_PASS
if (!$hadKsPass) { $env:BIRD_ANDROID_TV_KS_PASS = 'android' }
if (!$hadKeyPass) { $env:BIRD_ANDROID_TV_KEY_PASS = $env:BIRD_ANDROID_TV_KS_PASS }
try {
    Run $tools.Java @('-jar',(Join-Path $tools.BuildTools 'lib\apksigner.jar'),'sign','--ks',$keystore,'--ks-pass','env:BIRD_ANDROID_TV_KS_PASS','--key-pass','env:BIRD_ANDROID_TV_KEY_PASS','--ks-key-alias',$ksAlias,'--out',$apk,$aligned)
} finally {
    if (!$hadKsPass) { Remove-Item Env:BIRD_ANDROID_TV_KS_PASS -ErrorAction SilentlyContinue }
    if (!$hadKeyPass) { Remove-Item Env:BIRD_ANDROID_TV_KEY_PASS -ErrorAction SilentlyContinue }
}
Run $tools.Java @('-jar',(Join-Path $tools.BuildTools 'lib\apksigner.jar'),'verify',$apk)
& (Join-Path (Split-Path (Split-Path $projectRoot -Parent) -Parent) 'Test-BRDAndroidPackage.ps1') -ApkPath $apk -SourceDirectory $projectRoot -Aapt2Path $aapt2
[pscustomobject]@{Apk=$apk;Length=(Get-Item -LiteralPath $apk).Length;Sha256=(Get-FileHash -LiteralPath $apk).Hash} | ConvertTo-Json | Tee-Object -FilePath (Join-Path $outputRoot 'latest-build.json')

