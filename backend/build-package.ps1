#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the JARVIS installer, and a ZIP for those who don't want to install, in dist.
    Both work on a PC without .NET or the source code.

.DESCRIPTION
    The version comes from JARVIS.Host.csproj. Raise it there before building an update.
#>
$ErrorActionPreference = 'Stop'
$package = Join-Path $PSScriptRoot 'dist\JARVIS'
$app = Join-Path $package 'app'
$packaging = Join-Path $PSScriptRoot 'packaging'
$version = (([xml](Get-Content (Join-Path $PSScriptRoot 'src\JARVIS.Host\JARVIS.Host.csproj'))).SelectSingleNode('/Project/PropertyGroup/Version').InnerText).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "JARVIS.Host.csproj has no usable version: '$version'" }

$dist = Join-Path $PSScriptRoot 'dist'
if (Test-Path $package) { Remove-Item $package -Recurse -Force }
Get-ChildItem $dist -Filter 'JARVIS-*-Setup.exe' -ErrorAction SilentlyContinue | Remove-Item -Force
Get-ChildItem $dist -Filter 'JARVIS-*-win-x64.zip' -ErrorAction SilentlyContinue | Remove-Item -Force

dotnet publish (Join-Path $PSScriptRoot 'src\JARVIS.Host') -c Release -p:JarvisProductionPackage=true -r win-x64 --self-contained -o $app -v quiet -nologo
if ($LASTEXITCODE -ne 0) { throw 'Building JARVIS failed.' }
# A local development override must not ship in the installer or ZIP.
$settingsFile = Join-Path $app 'appsettings.json'
$settings = Get-Content -LiteralPath $settingsFile -Raw | ConvertFrom-Json
$settings.Testing.HttpApiEnabled = $false
$settings | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath $settingsFile -Encoding UTF8
dotnet build (Join-Path $packaging 'Launcher') -c Release -p:Version=$version -o (Join-Path $packaging 'Launcher\bin\package') -v quiet -nologo
if ($LASTEXITCODE -ne 0) { throw 'Building JARVIS.exe failed.' }

Copy-Item (Join-Path $packaging 'Launcher\bin\package\JARVIS.exe') $package
Copy-Item (Join-Path $packaging 'Install Requirements.cmd'), (Join-Path $PSScriptRoot '..\LICENSE') $package
(Get-Content (Join-Path $packaging 'README.txt')) -replace '\{VERSION\}', $version | Set-Content (Join-Path $package 'README.txt')
Copy-Item (Join-Path $packaging 'install-requirements.ps1'), (Join-Path $PSScriptRoot 'download-vosk-model.ps1'), (Join-Path $PSScriptRoot 'download-bge-model.ps1') $app
New-Item -ItemType Directory (Join-Path $app 'python_voice') | Out-Null
Copy-Item (Join-Path $PSScriptRoot 'python_voice\google_stt_service.py') (Join-Path $app 'python_voice')
Copy-Item (Join-Path $PSScriptRoot 'browser-extension') $package -Recurse
Remove-Item (Join-Path $package 'browser-extension\tests') -Recurse -Force
Get-ChildItem $app -Filter *.pdb -Recurse | Remove-Item -Force   # they contain paths from this PC

$zip = Join-Path $PSScriptRoot "dist\JARVIS-$version-win-x64.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive $package $zip

$packages = (dotnet nuget locals global-packages --list) -replace '^global-packages:\s*', ''
$inno = Join-Path $packages 'tools.innosetup\6.7.3\tools\ISCC.exe'
& $inno /Qp "/DVersion=$version" "/DPackage=$package" "/O$(Join-Path $PSScriptRoot 'dist')" (Join-Path $packaging 'JARVIS.iss')
if ($LASTEXITCODE -ne 0) { throw 'Building the installer failed.' }

Write-Host "Installer: $(Join-Path $PSScriptRoot "dist\JARVIS-$version-Setup.exe")"
Write-Host "ZIP:       $zip"
