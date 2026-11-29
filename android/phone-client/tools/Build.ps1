param([string]$ToolchainFile,[Parameter(Mandatory=$true)][string]$SigningKey,[string]$DefaultRelay,[switch]$DebugBuild)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
$pathsFile = if($ToolchainFile){$ToolchainFile}else{Join-Path (Split-Path $projectRoot -Parent) 'BiRD-Watcher-Android/.tools/paths.json'}
if (!(Test-Path -LiteralPath $pathsFile)) { throw 'Run tools/Bootstrap.ps1 first.' }
$tools = Get-Content -LiteralPath $pathsFile -Raw | ConvertFrom-Json
$manifestPath = Join-Path $projectRoot 'AndroidManifest.xml'
$manifest = ([xml](Get-Content -LiteralPath $manifestPath -Raw)).manifest
$versionName = $manifest.GetAttribute('versionName','http://schemas.android.com/apk/res/android')
$versionCode = $manifest.GetAttribute('versionCode','http://schemas.android.com/apk/res/android')
$configSource = Join-Path $projectRoot 'src/com/bird/watcher/BuildConfig.java'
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
$linkManifest = $manifestPath
if ($DebugBuild) {
    $linkManifest = Join-Path $buildRoot 'AndroidManifest.debug.xml'
    $rawManifest = Get-Content -LiteralPath $manifestPath -Raw
    if ($rawManifest.Contains('android:debuggable="false"')) {
        $rawManifest = $rawManifest.Replace('android:debuggable="false"', 'android:debuggable="true"')
    } elseif (!$rawManifest.Contains('android:debuggable="true"')) {
        $rawManifest = $rawManifest.Replace('<application ', '<application android:debuggable="true" ')
    }
    [IO.File]::WriteAllText($linkManifest, $rawManifest)
}
$aapt2 = Join-Path $tools.BuildTools 'aapt2.exe'
$resourceArchive = Join-Path $buildRoot 'resources.zip'
$unsigned = Join-Path $buildRoot 'unsigned.apk'
$aligned = Join-Path $buildRoot 'aligned.apk'
Run $aapt2 @('compile','--dir',(Join-Path $projectRoot 'res'),'-o',$resourceArchive)
Run $aapt2 @('link','-I',$tools.AndroidJar,'--manifest',$linkManifest,'-A',(Join-Path $projectRoot 'assets'),'--min-sdk-version','29','--target-sdk-version','35','-o',$unsigned,$resourceArchive)
$sources = @(Get-ChildItem -LiteralPath (Join-Path $projectRoot 'src') -Filter '*.java' -Recurse -File | ForEach-Object FullName)
$sources += @(Get-ChildItem -LiteralPath (Join-Path $projectRoot '../shared/src') -Filter '*.java' -Recurse -File | ForEach-Object FullName)
if ($DefaultRelay) {
    $generated = Join-Path $buildRoot 'BuildConfig.java'
    & (Join-Path $projectRoot '../shared/Write-AndroidRelayConfig.ps1') -Source $configSource -Destination $generated -DefaultRelay $DefaultRelay
    $sources = @($sources | Where-Object { $_ -ine $configSource }) + $generated
}
$adb = & (Join-Path $PSScriptRoot 'Get-AdbDependencies.ps1') -Staging (Join-Path $buildRoot 'adb')
$classpath = (@($tools.AndroidJar) + $adb.Jars) -join [IO.Path]::PathSeparator
Run (Join-Path $javaBin 'javac.exe') (@('--release','8','-encoding','UTF-8','-classpath',$classpath,'-d',$classes)+$sources)
$jar = Join-Path $buildRoot 'classes.jar'
Run (Join-Path $javaBin 'jar.exe') @('--create','--file',$jar,'-C',$classes,'.')
Run $tools.Java (@('-cp',(Join-Path $tools.BuildTools 'lib\d8.jar'),'com.android.tools.r8.D8','--min-api','29','--lib',$tools.AndroidJar,'--output',$dex,$jar)+$adb.Jars)
$entries = @(Get-ChildItem -LiteralPath $dex -Filter 'classes*.dex' -File | ForEach-Object { '-C'; $dex; $_.Name })
Run (Join-Path $javaBin 'jar.exe') (@('--update','--file',$unsigned)+$entries+@('-C',$adb.NativeRoot,'lib'))
Run (Join-Path $tools.BuildTools 'zipalign.exe') @('-f','4',$unsigned,$aligned)
$keystore = $SigningKey
if (!(Test-Path -LiteralPath $keystore)) { throw 'Select the existing phone signing key; this build never generates or copies keys.' }
$version = $versionName
$apk = Join-Path $outputRoot ($(if ($DebugBuild) { "BiRD-Watcher-$version-debug.apk" } else { "BiRD-Watcher-$version.apk" }))
$ksAlias = if ($env:BIRD_ANDROID_KEY_ALIAS) { $env:BIRD_ANDROID_KEY_ALIAS } else { 'bird-development' }
$hadKsPass = Test-Path Env:BIRD_ANDROID_KS_PASS
$hadKeyPass = Test-Path Env:BIRD_ANDROID_KEY_PASS
if (!$hadKsPass) { $env:BIRD_ANDROID_KS_PASS = 'android' }
if (!$hadKeyPass) { $env:BIRD_ANDROID_KEY_PASS = $env:BIRD_ANDROID_KS_PASS }
try {
    Run $tools.Java @('-jar',(Join-Path $tools.BuildTools 'lib\apksigner.jar'),'sign','--ks',$keystore,'--ks-pass','env:BIRD_ANDROID_KS_PASS','--key-pass','env:BIRD_ANDROID_KEY_PASS','--ks-key-alias',$ksAlias,'--out',$apk,$aligned)
} finally {
    if (!$hadKsPass) { Remove-Item Env:BIRD_ANDROID_KS_PASS -ErrorAction SilentlyContinue }
    if (!$hadKeyPass) { Remove-Item Env:BIRD_ANDROID_KEY_PASS -ErrorAction SilentlyContinue }
}
Run $tools.Java @('-jar',(Join-Path $tools.BuildTools 'lib\apksigner.jar'),'verify',$apk)
& (Join-Path (Split-Path (Split-Path $projectRoot -Parent) -Parent) 'Test-BRDAndroidPackage.ps1') -ApkPath $apk -SourceDirectory $projectRoot -Aapt2Path $aapt2 -AllowDebuggable:$DebugBuild
[pscustomobject]@{Apk=$apk;Length=(Get-Item -LiteralPath $apk).Length;Sha256=(Get-FileHash -LiteralPath $apk).Hash} | ConvertTo-Json | Tee-Object -FilePath (Join-Path $outputRoot 'latest-build.json')
