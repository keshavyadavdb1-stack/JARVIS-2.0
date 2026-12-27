#!/usr/bin/env pwsh
# Downloads Vosk speech recognition model for wake word detection
# Model: vosk-model-small-en-us-0.15 (~40 MB, Apache 2.0 license, 100% FREE)

$ErrorActionPreference = "Stop"

# Configuration
$modelName = "vosk-model-small-en-us-0.15"
$modelUrl = "https://alphacephei.com/vosk/models/$modelName.zip"
# F4: relative to this script (backend/), where the host looks - not the caller's folder.
$modelsDir = Join-Path $PSScriptRoot "models/vosk"
$zipPath = "$modelsDir/$modelName.zip"
$extractPath = "$modelsDir/$modelName"

Write-Host "Vosk Model Downloader for JARVIS Wake Word" -ForegroundColor Cyan
Write-Host ""

# Check if model already exists
if (Test-Path $extractPath) {
    Write-Host "Vosk model already exists at: $extractPath" -ForegroundColor Green
    Write-Host ""
    Write-Host "To re-download, delete the directory first:" -ForegroundColor Yellow
    Write-Host "  Remove-Item -Recurse -Force $extractPath" -ForegroundColor Yellow
    exit 0
}

# Create models directory
Write-Host "[1/4] Creating models directory..." -ForegroundColor White
New-Item -ItemType Directory -Force -Path $modelsDir | Out-Null
Write-Host "      Created: $modelsDir" -ForegroundColor Green
Write-Host ""

# Download model
Write-Host "[2/4] Downloading Vosk model (~40 MB)..." -ForegroundColor White
Write-Host "      URL: $modelUrl" -ForegroundColor Gray
Write-Host "      This may take a few minutes..." -ForegroundColor Gray

try {
    Invoke-WebRequest -Uri $modelUrl -OutFile $zipPath
    Write-Host "      Downloaded: $zipPath" -ForegroundColor Green
}
catch {
    Write-Host "      Download failed: $_" -ForegroundColor Red
    Write-Host ""
    Write-Host "Troubleshooting:" -ForegroundColor Yellow
    Write-Host "  1. Check your internet connection" -ForegroundColor Yellow
    Write-Host "  2. Try downloading manually:" -ForegroundColor Yellow
    Write-Host "     $modelUrl" -ForegroundColor Yellow
    exit 1
}

Write-Host ""

# Extract model
Write-Host "[3/4] Extracting model archive..." -ForegroundColor White

try {
    Expand-Archive -Path $zipPath -DestinationPath $modelsDir -Force
    Write-Host "      Extracted to: $modelsDir" -ForegroundColor Green
}
catch {
    Write-Host "      Extraction failed: $_" -ForegroundColor Red
    exit 1
}

Write-Host ""

# Cleanup zip file
Write-Host "[4/4] Cleaning up..." -ForegroundColor White
Remove-Item $zipPath -Force
Write-Host "      Removed temporary zip file" -ForegroundColor Green
Write-Host ""

# Verify extraction
if (Test-Path "$extractPath/am/final.mdl") {
    Write-Host "Vosk Model Installation Complete!" -ForegroundColor Green
    Write-Host ""
    Write-Host "Model Location: $extractPath" -ForegroundColor White
    $modelSize = (Get-ChildItem $extractPath -Recurse | Measure-Object -Property Length -Sum).Sum / 1MB
    Write-Host "Model Size:     $([math]::Round($modelSize, 2)) MB" -ForegroundColor White
    Write-Host ""
    Write-Host "Next Steps:" -ForegroundColor Cyan
    Write-Host "  1. Build JARVIS: dotnet build JARVIS.slnx" -ForegroundColor White
    Write-Host "  2. Run JARVIS and test wake word" -ForegroundColor White
    Write-Host ""
    Write-Host "Wake phrases supported:" -ForegroundColor Cyan
    Write-Host "  - hey jarvis" -ForegroundColor White
    Write-Host "  - okay jarvis" -ForegroundColor White
    Write-Host "  - hi jarvis" -ForegroundColor White
    Write-Host "  - yo jarvis" -ForegroundColor White
    Write-Host "  - jarvis" -ForegroundColor White
    Write-Host ""
}
else {
    Write-Host "Warning: Model extracted but structure may be unexpected" -ForegroundColor Yellow
    Write-Host "Expected file not found: $extractPath/am/final.mdl" -ForegroundColor Yellow
    Write-Host ""
}
