# pack_server.ps1 — v3.6.4
# Reproducibly packs a local UnifiedServer folder into build/server.zip and
# build/server.manifest.json (used by the embedded server installer).
# Includes appsettings.json; excludes *.log and the private key.pem (UseSsl=false).
# Usage: powershell -File tools/pack_server.ps1 -ServerDir "C:\path\to\server" -OutDir "build"
param(
    [Parameter(Mandatory = $true)][string]$ServerDir,
    [string]$OutDir = "build"
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (-not (Test-Path -LiteralPath $ServerDir)) { throw "ServerDir not found: $ServerDir" }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$zipPath = Join-Path $OutDir "server.zip"
$manifestPath = Join-Path $OutDir "server.manifest.json"
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }

# top-level files only, excluding logs and the private key (UseSsl=false; key.pem is not shipped)
$files = Get-ChildItem -LiteralPath $ServerDir -File |
    Where-Object { $_.Name -notlike '*.log' -and $_.Name -ine 'key.pem' } |
    Sort-Object Name
if ($files.Count -eq 0) { throw "No files to pack in $ServerDir" }

$zip = [System.IO.Compression.ZipFile]::Open($zipPath, "Create")
try {
    foreach ($f in $files) {
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $f.FullName, $f.Name, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
} finally { $zip.Dispose() }

$manifest = [ordered]@{ version = "1.0.0"; files = [ordered]@{} }
foreach ($f in $files) {
    $sha = (Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $manifest.files[$f.Name] = [ordered]@{ size = $f.Length; sha256 = $sha }
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
Write-Host "Packed $($files.Count) files -> $zipPath ($((Get-Item -LiteralPath $zipPath).Length) bytes)"
Write-Host "Manifest -> $manifestPath"
