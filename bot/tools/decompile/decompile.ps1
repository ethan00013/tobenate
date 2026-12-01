<#
  downloads a minecraft version from mojang and decompiles client + server with vineflower into
  <repo>/work/mc<version>/src/{client,server}. since 26.1 the jars are unobfuscated, so the output uses the
  real class and method names and is the reference for packet layouts (see docs/reference.md).

  usage:  powershell -File tools/decompile/decompile.ps1 [-Version 26.3]
#>
param(
    [string]$Version = "26.3",
    [string]$WorkRoot = (Join-Path $PSScriptRoot "..\..\..\work")
)

$ErrorActionPreference = "Stop"
$out = Join-Path $WorkRoot "mc$Version"
New-Item -ItemType Directory -Force "$out\src\client", "$out\src\server", "$out\tmp" | Out-Null

Write-Host "resolving $Version from the mojang version manifest"
$manifest = Invoke-RestMethod "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json"
$entry = $manifest.versions | Where-Object id -eq $Version
if (-not $entry) { throw "version $Version not found in the manifest" }
$meta = Invoke-RestMethod $entry.url

Write-Host "downloading client.jar and server.jar"
Invoke-WebRequest $meta.downloads.client.url -OutFile "$out\client.jar"
Invoke-WebRequest $meta.downloads.server.url -OutFile "$out\tmp\server-bundler.jar"

# the server download is a "bundler": the real server jar is inside META-INF/versions
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead("$out\tmp\server-bundler.jar")
try {
    $inner = $zip.Entries | Where-Object { $_.FullName -like "META-INF/versions/*/server-*.jar" } | Select-Object -First 1
    [IO.Compression.ZipFileExtensions]::ExtractToFile($inner, "$out\server-$Version.jar", $true)
} finally { $zip.Dispose() }

if (-not (Test-Path "$out\vineflower.jar")) {
    Write-Host "downloading vineflower"
    $rel = Invoke-RestMethod "https://api.github.com/repos/Vineflower/vineflower/releases/latest"
    $asset = $rel.assets | Where-Object { $_.name -like "vineflower-*.jar" -and $_.name -notlike "*sources*" -and $_.name -notlike "*slim*" } | Select-Object -First 1
    Invoke-WebRequest $asset.browser_download_url -OutFile "$out\vineflower.jar"
}

Write-Host "decompiling client (about 2 minutes)"
java -jar "$out\vineflower.jar" -dgs=1 -mpm=60 "$out\client.jar" "$out\src\client"
Write-Host "decompiling server"
java -jar "$out\vineflower.jar" -dgs=1 -mpm=60 "$out\server-$Version.jar" "$out\src\server"

Write-Host "done: $out\src"
