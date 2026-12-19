# Builds the portable release: dist\PCTemps-<version>-win-x64.zip and its SHA-256 checksum.
# .NET and all libraries are included. The app itself offers to install the PawnIO driver if it's missing.
#
#   .\package.ps1 -Version 1.0.0
param([string]$Version = '1.1.1')

$ErrorActionPreference = 'Stop'
$dist = Join-Path $PSScriptRoot 'dist'
$out  = Join-Path $dist 'PCTemps'
$zip  = Join-Path $dist "PCTemps-$Version-win-x64.zip"
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }

dotnet publish (Join-Path $PSScriptRoot 'server') -c Release -r win-x64 --self-contained true `
    -p:Portable=true -p:Version=$Version -p:DebugType=none -o $out --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

# Never ship personal settings.
if (Test-Path (Join-Path $out 'appsettings.json')) { throw 'appsettings.json ended up in the package; aborting.' }

# List every bundled library with its licence, read from the NuGet packages themselves.
$cache = ((dotnet nuget locals global-packages --list) -replace '^global-packages:\s*', '').Trim()
$deps  = Get-Content (Join-Path $out 'PCTemps.deps.json') -Raw | ConvertFrom-Json -AsHashtable
$notice = @('Third-party software included in PC Temps', ('=' * 41), '')
$notice += '.NET runtime, ASP.NET Core and Windows Forms - MIT - https://github.com/dotnet', ''
foreach ($lib in $deps.libraries.Keys | Sort-Object) {
    if ($deps.libraries[$lib].type -ne 'package') { continue }
    $name, $ver = $lib.Split('/')
    $dir = Join-Path $cache "$($name.ToLower())/$ver"
    $spec = Get-ChildItem $dir -Filter *.nuspec -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $spec) { throw "No package metadata found for $lib" }
    $m = ([xml](Get-Content $spec.FullName -Raw)).package.metadata
    $licence = if ($m.license.'#text') { $m.license.'#text' } else { $m.licenseUrl }
    $url = if ($m.repository.url) { $m.repository.url } else { $m.projectUrl }
    $notice += "$name $ver - $licence - $url"
    $file = Get-ChildItem $dir -File | Where-Object Name -match '^(licen[sc]e|notice|third-?party)' | Select-Object -First 1
    if ($file) { $notice += '', (Get-Content $file.FullName -Raw).Trim(), '' }
}
$notice | Set-Content (Join-Path $out 'THIRD-PARTY-NOTICES.txt')
Copy-Item (Join-Path $PSScriptRoot 'PORTABLE.txt') (Join-Path $out 'README.txt')
$licenseFile = Join-Path $PSScriptRoot 'LICENSE'
if (Test-Path $licenseFile) { Copy-Item $licenseFile (Join-Path $out 'LICENSE.txt') }

Compress-Archive $out $zip
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
"$hash  $(Split-Path $zip -Leaf)" | Set-Content "$zip.sha256"
"Created $zip ($([Math]::Round((Get-Item $zip).Length / 1MB)) MB)"
"SHA-256: $hash"
