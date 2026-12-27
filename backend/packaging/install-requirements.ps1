#Requires -Version 5.1
<#
.SYNOPSIS
    Installs what JARVIS needs besides its own program files. Safe to run again.

.DESCRIPTION
    1. Microsoft Visual C++ runtime (Windows asks for permission)
    2. Speech model for "Hey JARVIS" and offline recognition (about 40 MB)
    3. Packages for Google speech recognition, when Python is installed.
       Without Python, JARVIS recognizes speech offline.

.PARAMETER MemoryModel
    Also download the optional model for finding memories by meaning (about 32 MB).
#>
param([switch]$MemoryModel)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # the progress bar makes downloads many times slower
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$problems = @()

function Test-VCRuntime {
    $key = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64' -ErrorAction SilentlyContinue
    return ($key -and $key.Installed -eq 1)
}

function Install-VCRuntime {
    $installer = Join-Path ([IO.Path]::GetTempPath()) "vc_redist-$([guid]::NewGuid().ToString('N')).exe"
    try {
        Invoke-WebRequest 'https://aka.ms/vs/17/release/vc_redist.x64.exe' -OutFile $installer -UseBasicParsing
        $signature = Get-AuthenticodeSignature $installer
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') {
            throw 'The downloaded file is not signed by Microsoft, so it was not run.'
        }
        $code = (Start-Process $installer -ArgumentList '/install', '/passive', '/norestart' -Verb RunAs -Wait -PassThru).ExitCode
        # 1638: a newer version is already there. 3010: installed, finishes after a restart.
        if ($code -notin 0, 1638, 3010) { throw "The Microsoft installer ended with code $code." }
        if ($code -eq 3010) { Write-Host '   Installed. Restart Windows before using voice.' -ForegroundColor Yellow }
    }
    finally { Remove-Item $installer -Force -ErrorAction SilentlyContinue }
}

# The "python" that Windows ships only opens the Store, so it has to prove that it runs.
function Test-Python {
    try { & python -c 'import sys; sys.exit(0 if sys.version_info >= (3, 9) else 1)' 2>$null | Out-Null; return $LASTEXITCODE -eq 0 }
    catch { return $false }
}

function Test-SpeechPackages {
    try { & python -c 'import win32pipe, pyaudiowpatch, speech_recognition' 2>$null | Out-Null; return $LASTEXITCODE -eq 0 }
    catch { return $false }
}

Write-Host ''
Write-Host 'JARVIS requirements' -ForegroundColor Cyan
Write-Host ''

Write-Host '1. Microsoft Visual C++ runtime'
if (Test-VCRuntime) { Write-Host '   Already installed.' -ForegroundColor Green }
else {
    try { Install-VCRuntime; Write-Host '   Installed.' -ForegroundColor Green }
    catch { $problems += "Visual C++ runtime: $($_.Exception.Message)" }
}

Write-Host '2. Speech model'
$model = Join-Path $PSScriptRoot 'models\vosk\vosk-model-small-en-us-0.15'
if (Test-Path (Join-Path $model 'am\final.mdl')) { Write-Host '   Already there.' -ForegroundColor Green }
else {
    # A folder without the model is left over from an interrupted download.
    if (Test-Path $model) { Remove-Item $model -Recurse -Force }
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'download-vosk-model.ps1') | Out-Null
    if (Test-Path (Join-Path $model 'am\final.mdl')) { Write-Host '   Downloaded.' -ForegroundColor Green }
    else { $problems += 'Speech model: the download failed. Check the internet connection and run this again.' }
}

Write-Host '3. Speech recognition'
$ErrorActionPreference = 'Continue'   # Windows PowerShell treats text on a program's error output as a failure
if (Test-Python) {
    if (-not (Test-SpeechPackages)) { & python -m pip install --quiet --disable-pip-version-check pywin32 pyaudiowpatch SpeechRecognition }
    if (Test-SpeechPackages) { Write-Host '   Google speech recognition is ready.' -ForegroundColor Green }
    else { $problems += 'Google speech recognition: the Python packages could not be installed, so JARVIS recognizes speech offline.' }
}
else {
    Write-Host '   Python was not found, so JARVIS recognizes speech offline.' -ForegroundColor Green
    Write-Host '   For the more accurate Google recognition: install Python 3 from python.org with "Add to PATH",'
    Write-Host '   run this again, and restart JARVIS.'
}
$ErrorActionPreference = 'Stop'

if ($MemoryModel) {
    Write-Host '4. Memory model'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'download-bge-model.ps1') | Out-Null
    if ($LASTEXITCODE -eq 0) { Write-Host '   Ready.' -ForegroundColor Green } else { $problems += 'Memory model: the download failed.' }
}

Write-Host ''
if ($problems) {
    Write-Host 'Not everything could be installed:' -ForegroundColor Yellow
    $problems | ForEach-Object { Write-Host " - $_" -ForegroundColor Yellow }
    exit 1
}
Write-Host 'Done. Open JARVIS.exe to start.' -ForegroundColor Green
exit 0
