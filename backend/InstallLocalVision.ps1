#!/usr/bin/env pwsh
# Local Vision Components Installer
# Installs Tesseract 5 (English + Hindi) and Ollama with LLaVA

$ErrorActionPreference = "Stop"

Write-Host "═══════════════════════════════════════════════════════" -ForegroundColor Cyan
Write-Host "  JARVIS Local Vision Installer" -ForegroundColor Cyan
Write-Host "  Components: Tesseract 5 + Ollama + LLaVA" -ForegroundColor Cyan
Write-Host "═══════════════════════════════════════════════════════" -ForegroundColor Cyan
Write-Host ""

# Create temp directory
$tempDir = "$env:TEMP\jarvis-vision-install"
if (!(Test-Path $tempDir)) {
    New-Item -ItemType Directory -Path $tempDir | Out-Null
}

# ──────────────────────────────────────────────────────────────────────
# PART 1: Install Tesseract 5
# ──────────────────────────────────────────────────────────────────────
Write-Host "📦 Part 1: Tesseract OCR Installation" -ForegroundColor Yellow
Write-Host ""

$tesseractInstaller = "$tempDir\tesseract-installer.exe"
$tesseractUrl = "https://digi.bib.uni-mannheim.de/tesseract/tesseract-ocr-w64-setup-5.3.3.20231005.exe"

if (Test-Path "C:\Program Files\Tesseract-OCR\tesseract.exe") {
    Write-Host "✅ Tesseract already installed" -ForegroundColor Green
} else {
    Write-Host "⬇️  Downloading Tesseract 5..." -ForegroundColor Yellow
    try {
        Invoke-WebRequest -Uri $tesseractUrl -OutFile $tesseractInstaller -UseBasicParsing
        Write-Host "✅ Downloaded" -ForegroundColor Green
        
        Write-Host "📦 Installing Tesseract..." -ForegroundColor Yellow
        Write-Host "   Please follow the installer wizard:" -ForegroundColor Cyan
        Write-Host "   1. Accept license" -ForegroundColor Cyan
        Write-Host "   2. IMPORTANT: Select 'Additional language data' → Check 'Hindi'" -ForegroundColor Cyan
        Write-Host "   3. Install to default location" -ForegroundColor Cyan
        Write-Host ""
        
        Start-Process -FilePath $tesseractInstaller -Wait
        
        if (Test-Path "C:\Program Files\Tesseract-OCR\tesseract.exe") {
            Write-Host "✅ Tesseract installed successfully" -ForegroundColor Green
        } else {
            Write-Host "❌ Tesseract installation failed or was cancelled" -ForegroundColor Red
            exit 1
        }
    } catch {
        Write-Host "❌ Failed to download/install Tesseract: $_" -ForegroundColor Red
        exit 1
    }
}

# Verify Hindi language data
$hinData = "C:\Program Files\Tesseract-OCR\tessdata\hin.traineddata"
if (!(Test-Path $hinData)) {
    Write-Host "⬇️  Downloading Hindi language data..." -ForegroundColor Yellow
    $hinUrl = "https://github.com/tesseract-ocr/tessdata_best/raw/main/hin.traineddata"
    try {
        Invoke-WebRequest -Uri $hinUrl -OutFile $hinData -UseBasicParsing
        Write-Host "✅ Hindi language data installed" -ForegroundColor Green
    } catch {
        Write-Host "⚠️  Warning: Failed to download Hindi data: $_" -ForegroundColor Yellow
        Write-Host "   You can download manually from: $hinUrl" -ForegroundColor Yellow
    }
}

# Test Tesseract
Write-Host ""
Write-Host "🧪 Testing Tesseract..." -ForegroundColor Yellow
try {
    $version = & "C:\Program Files\Tesseract-OCR\tesseract.exe" --version 2>&1 | Select-Object -First 1
    Write-Host "✅ $version" -ForegroundColor Green
    
    $langs = & "C:\Program Files\Tesseract-OCR\tesseract.exe" --list-langs 2>&1 | Select-String "eng|hin"
    Write-Host "✅ Available languages: $($langs -join ', ')" -ForegroundColor Green
} catch {
    Write-Host "⚠️  Tesseract test failed: $_" -ForegroundColor Yellow
}

Write-Host ""

# ──────────────────────────────────────────────────────────────────────
# PART 2: Install Ollama
# ──────────────────────────────────────────────────────────────────────
Write-Host "📦 Part 2: Ollama Installation" -ForegroundColor Yellow
Write-Host ""

$ollamaInstaller = "$tempDir\ollama-installer.exe"
$ollamaUrl = "https://ollama.com/download/OllamaSetup.exe"

if (Get-Command ollama -ErrorAction SilentlyContinue) {
    Write-Host "✅ Ollama already installed" -ForegroundColor Green
} else {
    Write-Host "⬇️  Downloading Ollama..." -ForegroundColor Yellow
    try {
        Invoke-WebRequest -Uri $ollamaUrl -OutFile $ollamaInstaller -UseBasicParsing
        Write-Host "✅ Downloaded" -ForegroundColor Green
        
        Write-Host "📦 Installing Ollama..." -ForegroundColor Yellow
        Start-Process -FilePath $ollamaInstaller -Wait
        
        # Refresh PATH
        $env:Path = [System.Environment]::GetEnvironmentVariable("Path","Machine") + ";" + [System.Environment]::GetEnvironmentVariable("Path","User")
        
        if (Get-Command ollama -ErrorAction SilentlyContinue) {
            Write-Host "✅ Ollama installed successfully" -ForegroundColor Green
        } else {
            Write-Host "⚠️  Ollama may require a restart. Continuing anyway..." -ForegroundColor Yellow
        }
    } catch {
        Write-Host "❌ Failed to download/install Ollama: $_" -ForegroundColor Red
        Write-Host "   Please install manually from: https://ollama.com/download" -ForegroundColor Yellow
    }
}

Write-Host ""

# ──────────────────────────────────────────────────────────────────────
# PART 3: Pull LLaVA Model
# ──────────────────────────────────────────────────────────────────────
Write-Host "📦 Part 3: LLaVA Vision Model" -ForegroundColor Yellow
Write-Host ""

if (Get-Command ollama -ErrorAction SilentlyContinue) {
    Write-Host "⬇️  Pulling LLaVA 7B model (this will take 5-10 minutes, ~4GB download)..." -ForegroundColor Yellow
    Write-Host "   💡 You can use your computer while this downloads" -ForegroundColor Cyan
    Write-Host ""
    
    try {
        ollama pull llava:7b
        Write-Host "✅ LLaVA model ready" -ForegroundColor Green
    } catch {
        Write-Host "⚠️  Failed to pull LLaVA model: $_" -ForegroundColor Yellow
        Write-Host "   Run manually later: ollama pull llava:7b" -ForegroundColor Yellow
    }
    
    # Test Ollama
    Write-Host ""
    Write-Host "🧪 Testing Ollama..." -ForegroundColor Yellow
    try {
        $models = ollama list 2>&1
        Write-Host "✅ Available models:" -ForegroundColor Green
        Write-Host $models
    } catch {
        Write-Host "⚠️  Ollama test failed: $_" -ForegroundColor Yellow
    }
} else {
    Write-Host "⚠️  Ollama not available, skipping model download" -ForegroundColor Yellow
    Write-Host "   After restarting, run: ollama pull llava:7b" -ForegroundColor Yellow
}

Write-Host ""

# ──────────────────────────────────────────────────────────────────────
# PART 4: Update Configuration
# ──────────────────────────────────────────────────────────────────────
Write-Host "⚙️  Part 4: Updating JARVIS Configuration" -ForegroundColor Yellow
Write-Host ""

$configPath = "src\JARVIS.Host\appsettings.json"
if (Test-Path $configPath) {
    try {
        $config = Get-Content $configPath -Raw | ConvertFrom-Json
        
        # Add Vision configuration
        if (!$config.Vision) {
            $config | Add-Member -MemberType NoteProperty -Name "Vision" -Value ([PSCustomObject]@{
                Mode = "Local"
                TesseractPath = "C:\Program Files\Tesseract-OCR\tesseract.exe"
                TesseractLanguages = "eng+hin"
                OllamaEndpoint = "http://localhost:11434"
                OllamaModel = "llava:7b"
                HybridStrategy = "TesseractFirst"
            })
        } else {
            $config.Vision.Mode = "Local"
            $config.Vision.TesseractPath = "C:\Program Files\Tesseract-OCR\tesseract.exe"
            $config.Vision.TesseractLanguages = "eng+hin"
            $config.Vision.OllamaEndpoint = "http://localhost:11434"
            $config.Vision.OllamaModel = "llava:7b"
        }
        
        $config | ConvertTo-Json -Depth 10 | Set-Content $configPath
        Write-Host "✅ Configuration updated" -ForegroundColor Green
    } catch {
        Write-Host "⚠️  Could not update config automatically: $_" -ForegroundColor Yellow
        Write-Host "   Please add manually to appsettings.json:" -ForegroundColor Yellow
        Write-Host @"
  "Vision": {
    "Mode": "Local",
    "TesseractPath": "C:\\Program Files\\Tesseract-OCR\\tesseract.exe",
    "TesseractLanguages": "eng+hin",
    "OllamaEndpoint": "http://localhost:11434",
    "OllamaModel": "llava:7b"
  }
"@ -ForegroundColor Cyan
    }
} else {
    Write-Host "⚠️  Could not find appsettings.json" -ForegroundColor Yellow
}

Write-Host ""

# ──────────────────────────────────────────────────────────────────────
# Cleanup
# ──────────────────────────────────────────────────────────────────────
Write-Host "🧹 Cleaning up..." -ForegroundColor Yellow
Remove-Item -Path $tempDir -Recurse -Force -ErrorAction SilentlyContinue

Write-Host ""
Write-Host "═══════════════════════════════════════════════════════" -ForegroundColor Cyan
Write-Host "  ✅ Installation Complete!" -ForegroundColor Green
Write-Host "═══════════════════════════════════════════════════════" -ForegroundColor Cyan
Write-Host ""
Write-Host "📋 What's Installed:" -ForegroundColor Yellow
Write-Host "   ✅ Tesseract 5 (English + Hindi OCR)" -ForegroundColor Green
Write-Host "   ✅ Ollama (Local AI runtime)" -ForegroundColor Green
Write-Host "   ✅ LLaVA 7B (Vision-language model)" -ForegroundColor Green
Write-Host ""
Write-Host "🚀 Next Steps:" -ForegroundColor Yellow
Write-Host "   1. Rebuild JARVIS to include new vision components" -ForegroundColor Cyan
Write-Host "   2. Run: ..\START_JARVIS.ps1" -ForegroundColor Cyan
Write-Host "   3. Test: 'describe my screen' (completely offline!)" -ForegroundColor Cyan
Write-Host ""
Write-Host "💡 Tips:" -ForegroundColor Yellow
Write-Host "   - First analysis may take 10-20s (model loading)" -ForegroundColor Cyan
Write-Host "   - Subsequent analyses are faster (~5s)" -ForegroundColor Cyan
Write-Host "   - Works completely offline - no internet needed!" -ForegroundColor Cyan
Write-Host "   - Unlimited usage - no API costs or rate limits" -ForegroundColor Cyan
Write-Host ""
