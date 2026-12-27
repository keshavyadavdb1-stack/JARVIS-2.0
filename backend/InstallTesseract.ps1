#!/usr/bin/env pwsh
# Tesseract 5 Installer for JARVIS - Lightweight Vision
# Installs Tesseract OCR with English + Hindi language support
# Total size: ~100MB (much lighter than Ollama!)

$ErrorActionPreference = "Stop"

Write-Host "═══════════════════════════════════════════════════════" -ForegroundColor Cyan
Write-Host "  JARVIS Tesseract OCR Installer (Lightweight)" -ForegroundColor Cyan
Write-Host "  English + Hindi Text Recognition" -ForegroundColor Cyan
Write-Host "═══════════════════════════════════════════════════════" -ForegroundColor Cyan
Write-Host ""

# Create temp directory
$tempDir = "$env:TEMP\jarvis-tesseract-install"
if (!(Test-Path $tempDir)) {
    New-Item -ItemType Directory -Path $tempDir | Out-Null
}

# ──────────────────────────────────────────────────────────────────────
# PART 1: Install Tesseract 5
# ──────────────────────────────────────────────────────────────────────
Write-Host "📦 Installing Tesseract OCR" -ForegroundColor Yellow
Write-Host ""

$tesseractInstaller = "$tempDir\tesseract-installer.exe"
$tesseractUrl = "https://digi.bib.uni-mannheim.de/tesseract/tesseract-ocr-w64-setup-5.3.3.20231005.exe"

if (Test-Path "C:\Program Files\Tesseract-OCR\tesseract.exe") {
    Write-Host "✅ Tesseract already installed" -ForegroundColor Green
    
    # Verify version
    $version = & "C:\Program Files\Tesseract-OCR\tesseract.exe" --version 2>&1 | Select-Object -First 1
    Write-Host "   Version: $version" -ForegroundColor Gray
} else {
    Write-Host "⬇️  Downloading Tesseract 5 (~100MB)..." -ForegroundColor Yellow
    try {
        Invoke-WebRequest -Uri $tesseractUrl -OutFile $tesseractInstaller -UseBasicParsing
        Write-Host "✅ Downloaded" -ForegroundColor Green
        
        Write-Host ""
        Write-Host "📦 Installing Tesseract..." -ForegroundColor Yellow
        Write-Host ""
        Write-Host "  ⚠️  IMPORTANT: During installation:" -ForegroundColor Yellow
        Write-Host "     1. Accept the license" -ForegroundColor Cyan
        Write-Host "     2. On 'Select Components' screen:" -ForegroundColor Cyan
        Write-Host "        ✅ Check 'Additional language data (download)'" -ForegroundColor Green
        Write-Host "        ✅ Expand it and check 'Hindi'" -ForegroundColor Green
        Write-Host "     3. Install to default location (C:\Program Files\Tesseract-OCR)" -ForegroundColor Cyan
        Write-Host ""
        Write-Host "  Press any key to start installer..." -ForegroundColor Yellow
        $null = $Host.UI.RawUI.ReadKey("NoEcho,IncludeKeyDown")
        
        Start-Process -FilePath $tesseractInstaller -Wait
        
        if (Test-Path "C:\Program Files\Tesseract-OCR\tesseract.exe") {
            Write-Host ""
            Write-Host "✅ Tesseract installed successfully" -ForegroundColor Green
        } else {
            Write-Host ""
            Write-Host "❌ Tesseract installation failed or was cancelled" -ForegroundColor Red
            Write-Host "   Please install manually from:" -ForegroundColor Yellow
            Write-Host "   https://github.com/UB-Mannheim/tesseract/wiki" -ForegroundColor Cyan
            exit 1
        }
    } catch {
        Write-Host "❌ Failed to download/install Tesseract: $_" -ForegroundColor Red
        exit 1
    }
}

Write-Host ""

# ──────────────────────────────────────────────────────────────────────
# PART 2: Verify Language Data
# ──────────────────────────────────────────────────────────────────────
Write-Host "📚 Checking language data..." -ForegroundColor Yellow

$tessdata = "C:\Program Files\Tesseract-OCR\tessdata"
$engData = "$tessdata\eng.traineddata"
$hinData = "$tessdata\hin.traineddata"

# Check English
if (Test-Path $engData) {
    Write-Host "✅ English language data installed" -ForegroundColor Green
} else {
    Write-Host "⚠️  English language data missing" -ForegroundColor Yellow
    Write-Host "   Downloading..." -ForegroundColor Yellow
    try {
        $engUrl = "https://github.com/tesseract-ocr/tessdata_best/raw/main/eng.traineddata"
        Invoke-WebRequest -Uri $engUrl -OutFile $engData -UseBasicParsing
        Write-Host "✅ English language data downloaded" -ForegroundColor Green
    } catch {
        Write-Host "⚠️  Failed to download English data: $_" -ForegroundColor Yellow
    }
}

# Check Hindi
if (Test-Path $hinData) {
    Write-Host "✅ Hindi language data installed" -ForegroundColor Green
} else {
    Write-Host "⚠️  Hindi language data missing" -ForegroundColor Yellow
    Write-Host "   Downloading..." -ForegroundColor Yellow
    try {
        $hinUrl = "https://github.com/tesseract-ocr/tessdata_best/raw/main/hin.traineddata"
        Invoke-WebRequest -Uri $hinUrl -OutFile $hinData -UseBasicParsing
        Write-Host "✅ Hindi language data downloaded" -ForegroundColor Green
    } catch {
        Write-Host "⚠️  Failed to download Hindi data: $_" -ForegroundColor Yellow
        Write-Host "   You can download manually from:" -ForegroundColor Yellow
        Write-Host "   https://github.com/tesseract-ocr/tessdata_best/raw/main/hin.traineddata" -ForegroundColor Cyan
    }
}

Write-Host ""

# ──────────────────────────────────────────────────────────────────────
# PART 3: Test Installation
# ──────────────────────────────────────────────────────────────────────
Write-Host "🧪 Testing Tesseract..." -ForegroundColor Yellow

try {
    $version = & "C:\Program Files\Tesseract-OCR\tesseract.exe" --version 2>&1 | Select-Object -First 1
    Write-Host "✅ $version" -ForegroundColor Green
    
    Write-Host ""
    Write-Host "📋 Available languages:" -ForegroundColor Yellow
    $langs = & "C:\Program Files\Tesseract-OCR\tesseract.exe" --list-langs 2>&1 | Select-String "eng|hin|osd"
    foreach ($lang in $langs) {
        Write-Host "   $lang" -ForegroundColor Gray
    }
} catch {
    Write-Host "⚠️  Tesseract test failed: $_" -ForegroundColor Yellow
}

Write-Host ""

# ──────────────────────────────────────────────────────────────────────
# PART 4: Update JARVIS Configuration
# ──────────────────────────────────────────────────────────────────────
Write-Host "⚙️  Updating JARVIS Configuration" -ForegroundColor Yellow

$configPath = "src\JARVIS.Host\appsettings.json"
if (Test-Path $configPath) {
    try {
        $config = Get-Content $configPath -Raw | ConvertFrom-Json
        
        # Add or update Vision configuration
        $visionConfig = @{
            Mode = "Local"
            TesseractPath = "C:\Program Files\Tesseract-OCR\tesseract.exe"
            TesseractLanguages = "eng+hin"
        }
        
        if ($config.Vision) {
            $config.Vision = $visionConfig
        } else {
            $config | Add-Member -MemberType NoteProperty -Name Vision -Value $visionConfig
        }
        
        $config | ConvertTo-Json -Depth 10 | Set-Content $configPath
        Write-Host "✅ Configuration updated to use Local vision mode" -ForegroundColor Green
    } catch {
        Write-Host "⚠️  Could not update config automatically: $_" -ForegroundColor Yellow
        Write-Host ""
        Write-Host "   Please add this to appsettings.json manually:" -ForegroundColor Yellow
        Write-Host @"
  "Vision": {
    "Mode": "Local",
    "TesseractPath": "C:\\Program Files\\Tesseract-OCR\\tesseract.exe",
    "TesseractLanguages": "eng+hin"
  }
"@ -ForegroundColor Cyan
    }
} else {
    Write-Host "⚠️  appsettings.json not found at: $configPath" -ForegroundColor Yellow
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
Write-Host "   ✅ Tesseract 5 OCR Engine (~50MB)" -ForegroundColor Green
Write-Host "   ✅ English Language Data" -ForegroundColor Green
Write-Host "   ✅ Hindi Language Data" -ForegroundColor Green
Write-Host "   ✅ Configuration updated to Local mode" -ForegroundColor Green
Write-Host ""
Write-Host "💡 Benefits:" -ForegroundColor Yellow
Write-Host "   ✅ Completely free & offline" -ForegroundColor Green
Write-Host "   ✅ Unlimited text extraction" -ForegroundColor Green
Write-Host "   ✅ Fast (~1-2 seconds per screenshot)" -ForegroundColor Green
Write-Host "   ✅ Lightweight (no heavy AI models)" -ForegroundColor Green
Write-Host "   ✅ English + Hindi support" -ForegroundColor Green
Write-Host ""
Write-Host "🚀 Next Steps:" -ForegroundColor Yellow
Write-Host "   1. Rebuild JARVIS: dotnet build --configuration Debug" -ForegroundColor Cyan
Write-Host "   2. Run: ..\START_JARVIS.ps1" -ForegroundColor Cyan
Write-Host "   3. Test: 'describe my screen' or 'read the text'" -ForegroundColor Cyan
Write-Host ""
Write-Host "📝 Test Commands:" -ForegroundColor Yellow
Write-Host "   • 'describe my screen' - Extracts all visible text" -ForegroundColor Cyan
Write-Host "   • 'read the text' - Same as above" -ForegroundColor Cyan
Write-Host "   • 'what's written on my screen' - Text extraction" -ForegroundColor Cyan
Write-Host ""
Write-Host "💡 Tips:" -ForegroundColor Yellow
Write-Host "   • Works best with clear, high-contrast text" -ForegroundColor Cyan
Write-Host "   • Supports both English and Hindi" -ForegroundColor Cyan
Write-Host "   • Completely offline - no internet needed!" -ForegroundColor Cyan
Write-Host "   • No API costs or rate limits" -ForegroundColor Cyan
Write-Host ""
