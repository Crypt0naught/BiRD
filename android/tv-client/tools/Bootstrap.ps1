$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
$toolRoot = Join-Path $projectRoot '.tools'
$downloads = Join-Path $toolRoot 'downloads'
New-Item -ItemType Directory -Path $downloads -Force | Out-Null
$ProgressPreference = 'SilentlyContinue'
function Get-VerifiedArchive([string]$Url,[string]$File,[string]$Expected,[string]$Algorithm) {
    if (!(Test-Path -LiteralPath $File)) { Invoke-WebRequest -Uri $Url -OutFile $File -UseBasicParsing -TimeoutSec 600 }
    if ($Expected -and (Get-FileHash -LiteralPath $File -Algorithm $Algorithm).Hash -ne $Expected) { throw "Archive checksum mismatch: $([IO.Path]::GetFileName($File))" }
}
$catalogPath = Join-Path $downloads 'repository2-1.xml'
Invoke-WebRequest -Uri 'https://dl.google.com/android/repository/repository2-1.xml' -OutFile $catalogPath -UseBasicParsing -TimeoutSec 60
[xml]$catalog = Get-Content -LiteralPath $catalogPath -Raw
$resolved = [ordered]@{}
foreach ($package in @('platform-tools','build-tools;35.0.0','platforms;android-35')) {
    $node = $catalog.SelectSingleNode("//*[local-name()='remotePackage' and @path='$package']")
    if (!$node) { throw "SDK package not found: $package" }
    $archives = $node.SelectNodes("*[local-name()='archives']/*[local-name()='archive']")
    $archive = @($archives | Where-Object { !$_.SelectSingleNode("*[local-name()='host-os']") -or $_.SelectSingleNode("*[local-name()='host-os']").InnerText -eq 'windows' })[0]
    $complete = $archive.SelectSingleNode("*[local-name()='complete']")
    $relativeUrl = $complete.SelectSingleNode("*[local-name()='url']").InnerText
    $checksum = $complete.SelectSingleNode("*[local-name()='checksum']").InnerText
    $filename = Join-Path $downloads ([IO.Path]::GetFileName($relativeUrl))
    Write-Output "Downloading $package"
    Get-VerifiedArchive "https://dl.google.com/android/repository/$relativeUrl" $filename $checksum 'SHA1'
    $folder = Join-Path $toolRoot ($package.Replace(';','-'))
    if (!(Test-Path -LiteralPath $folder)) { Expand-Archive -LiteralPath $filename -DestinationPath $folder }
    $resolved[$package] = $folder
}
$javaArchive = Join-Path $downloads 'microsoft-jdk-21-windows-x64.zip'
$javaChecksum = (Invoke-WebRequest -Uri 'https://aka.ms/download-jdk/microsoft-jdk-21-windows-x64.zip.sha256sum.txt' -UseBasicParsing -TimeoutSec 60).Content
$javaChecksumText = if ($javaChecksum -is [byte[]]) { [Text.Encoding]::UTF8.GetString($javaChecksum) } else { [string]$javaChecksum }
$javaHash = [regex]::Match($javaChecksumText,'(?m)^([a-fA-F0-9]{64})(?:\s|$)').Groups[1].Value
if (!$javaHash) { throw 'Microsoft JDK checksum was unavailable.' }
Write-Output 'Downloading Microsoft OpenJDK 21'
Get-VerifiedArchive 'https://aka.ms/download-jdk/microsoft-jdk-21-windows-x64.zip' $javaArchive $javaHash 'SHA256'
$javaFolder = Join-Path $toolRoot 'jdk'
if (!(Test-Path -LiteralPath $javaFolder)) { Expand-Archive -LiteralPath $javaArchive -DestinationPath $javaFolder }
$resolved.Java = (Get-ChildItem -LiteralPath $javaFolder -Filter java.exe -File -Recurse | Select-Object -First 1).FullName
$resolved.Adb = (Get-ChildItem -LiteralPath $resolved['platform-tools'] -Filter adb.exe -File -Recurse | Select-Object -First 1).FullName
$resolved.BuildTools = (Get-ChildItem -LiteralPath $resolved['build-tools;35.0.0'] -Filter aapt2.exe -File -Recurse | Select-Object -First 1).DirectoryName
$resolved.AndroidJar = (Get-ChildItem -LiteralPath $resolved['platforms;android-35'] -Filter android.jar -File -Recurse | Select-Object -First 1).FullName
$resolved | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $toolRoot 'paths.json') -Encoding utf8
Write-Output 'Toolchain ready.'
