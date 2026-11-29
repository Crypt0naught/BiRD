param([Parameter(Mandatory=$true)][string]$Staging, [string]$Cache = (Join-Path ([IO.Path]::GetTempPath()) 'bird-direct-tv-adb'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$dependencies = @(
    @('adb.aar', 'https://jitpack.io/com/github/MuntashirAkon/libadb-android/3.1.1/libadb-android-3.1.1.aar', 'E6FCB495A20A507CA4A125AFC9C554E838A84B3A15FBCC29F7DEAFD0F88BBB58'),
    @('conscrypt.aar', 'https://repo.maven.apache.org/maven2/org/conscrypt/conscrypt-android/2.5.3/conscrypt-android-2.5.3.aar', '551AE4E301C571760D1791E647DB6ED1DCB10D34DCAE7AA12B67F220F2CE98D1'),
    @('bcprov.jar', 'https://repo.maven.apache.org/maven2/org/bouncycastle/bcprov-jdk15to18/1.81/bcprov-jdk15to18-1.81.jar', '0EF9C4D9536719AAA1C92A7C694D87981FA9D4D64DD9479CC322A08AEBBC651E'),
    @('bcpkix.jar', 'https://repo.maven.apache.org/maven2/org/bouncycastle/bcpkix-jdk15to18/1.81/bcpkix-jdk15to18-1.81.jar', 'AA204A0C8B5F5564BF2B1A055E2550534B24217B23F63EA4CB762C908FF811D9'),
    @('bcutil.jar', 'https://repo.maven.apache.org/maven2/org/bouncycastle/bcutil-jdk15to18/1.81/bcutil-jdk15to18-1.81.jar', '82FC2C3BC17C06A6FC4E28B73ADF1601A01B91A97F7B72C0CFBABAF8BF1F3FE7')
)
New-Item -ItemType Directory -Force -Path $Cache,$Staging | Out-Null
$jars = foreach ($dependency in $dependencies) {
    $name, $url, $sha256 = $dependency
    $cached = Join-Path $Cache $name
    if (!(Test-Path -LiteralPath $cached -PathType Leaf)) {
        $pending = "$cached.$([Guid]::NewGuid().ToString('N')).pending"
        try {
            Invoke-WebRequest -Uri $url -OutFile $pending -MaximumRedirection 3 -TimeoutSec 60
            if ((Get-FileHash -LiteralPath $pending).Hash -ne $sha256) { throw "Unexpected checksum for $name." }
            Move-Item -LiteralPath $pending -Destination $cached
        } finally {
            if (Test-Path -LiteralPath $pending -PathType Leaf) { Remove-Item -LiteralPath $pending }
        }
    }
    if ((Get-FileHash -LiteralPath $cached).Hash -ne $sha256) { throw "Unexpected checksum for $name." }
    if ($name.EndsWith('.jar')) { $cached; continue }
    $archive = [IO.Compression.ZipFile]::OpenRead($cached)
    try {
        $jar = Join-Path $Staging ([IO.Path]::ChangeExtension($name, '.jar'))
        [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry('classes.jar'), $jar)
        foreach ($entry in $archive.Entries) {
            if ($entry.FullName -notmatch '^jni/(arm64-v8a|armeabi-v7a|x86|x86_64)/libconscrypt_jni\.so$') { continue }
            $abiFolder = Join-Path (Join-Path $Staging 'lib') $Matches[1]
            New-Item -ItemType Directory -Force -Path $abiFolder | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $abiFolder $entry.Name))
        }
        $jar
    } finally { $archive.Dispose() }
}
[pscustomobject]@{ Jars = @($jars); NativeRoot = $Staging }
