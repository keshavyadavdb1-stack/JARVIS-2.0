#Requires -Version 5.1
<#
.SYNOPSIS
    Downloads BAAI/bge-small-en-v1.5 ONNX model for JARVIS semantic memory.

.DESCRIPTION
    Downloads the quantized INT8 ONNX model (~32MB) from HuggingFace.
    This model provides real semantic embeddings for memory retrieval.
    Falls back to SimpleEmbeddingProvider if download fails.

.EXAMPLE
    .\download-bge-model.ps1
#>

$ErrorActionPreference = 'Stop'

# Model configuration
$ModelRepo = "Xenova/bge-small-en-v1.5"
$ModelFiles = @(
    "onnx/model_quantized.onnx",
    "tokenizer.json",
    "tokenizer_config.json"
)
$TargetDir = Join-Path $PSScriptRoot "models\bge-small-en-v1.5"
$BaseUrl = "https://huggingface.co/$ModelRepo/resolve/main"

Write-Host "===================================================" -ForegroundColor Cyan
Write-Host "  JARVIS Semantic Embedding Model Downloader" -ForegroundColor Cyan
Write-Host "===================================================" -ForegroundColor Cyan
Write-Host ""
Write-Host "Model: BAAI/bge-small-en-v1.5 (INT8 quantized)" -ForegroundColor Yellow
Write-Host "Size: ~32MB total" -ForegroundColor Yellow
Write-Host "Purpose: Real semantic embeddings for memory retrieval" -ForegroundColor Yellow
Write-Host ""

# Create target directory
if (-not (Test-Path $TargetDir)) {
    Write-Host "Creating model directory: $TargetDir" -ForegroundColor Gray
    New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null
}

# Download each file
$success = $true
foreach ($file in $ModelFiles) {
    $fileName = Split-Path $file -Leaf
    $targetPath = Join-Path $TargetDir $fileName
    $url = "$BaseUrl/$file"

    if (Test-Path $targetPath) {
        Write-Host "[OK] Already exists: $fileName" -ForegroundColor Green
        continue
    }

    Write-Host "Downloading: $fileName..." -ForegroundColor Cyan -NoNewline
    
    try {
        # Use WebClient (Invoke-WebRequest is slow for large files)
        $webClient = New-Object System.Net.WebClient
        $webClient.DownloadFile($url, $targetPath)
        $webClient.Dispose()

        $sizeKB = [math]::Round((Get-Item $targetPath).Length / 1KB, 1)
        Write-Host " [OK] ($sizeKB KB)" -ForegroundColor Green
    }
    catch {
        Write-Host " [FAILED]" -ForegroundColor Red
        Write-Warning "Could not download ${fileName}: $_"
        $success = $false
        break
    }
}

Write-Host ""
if ($success) {
    Write-Host "===================================================" -ForegroundColor Green
    Write-Host "  Model downloaded successfully!" -ForegroundColor Green
    Write-Host "===================================================" -ForegroundColor Green
    Write-Host ""
    Write-Host "Location: $TargetDir" -ForegroundColor Gray
    Write-Host ""
    Write-Host "The model will be automatically used by JARVIS." -ForegroundColor Yellow
    Write-Host "If the model is not found, JARVIS falls back to" -ForegroundColor Yellow
    Write-Host "SimpleEmbeddingProvider (hash-based embeddings)." -ForegroundColor Yellow
    exit 0
}
else {
    Write-Host "===================================================" -ForegroundColor Red
    Write-Host "  Download failed - using fallback embeddings" -ForegroundColor Red
    Write-Host "===================================================" -ForegroundColor Red
    Write-Host ""
    Write-Host "JARVIS will use SimpleEmbeddingProvider instead." -ForegroundColor Yellow
    Write-Host "Semantic search quality will be limited." -ForegroundColor Yellow
    Write-Host ""
    Write-Host "To retry: .\download-bge-model.ps1" -ForegroundColor Gray
    exit 1
}
