#!/usr/bin/env pwsh
# JARVIS Startup Script - Correct Method
# This script starts JARVIS properly with the backend connected

param(
    [switch]$Setup,
    [switch]$Debug
)

$ErrorActionPreference = "Stop"

Write-Host "======================================" -ForegroundColor Cyan
Write-Host "JARVIS Startup Script" -ForegroundColor Cyan
Write-Host "======================================" -ForegroundColor Cyan
Write-Host ""

# Define paths relative to this script; use the most recently built of Release / Debug
$hostBin = Join-Path $PSScriptRoot "backend\src\JARVIS.Host\bin"
$releaseExePath = Join-Path $hostBin "Release\net10.0-windows"
$debugExePath = Join-Path $hostBin "Debug\net10.0-windows"

$releaseExeFile = Join-Path $releaseExePath "JARVIS.Host.exe"
$debugExeFile = Join-Path $debugExePath "JARVIS.Host.exe"

function Get-BuildTime([string]$dir) {
    (Get-ChildItem $dir -Filter "JARVIS.*.dll" | Measure-Object LastWriteTime -Maximum).Maximum
}

# Prefer Release unless the Debug build is newer (a stale Release would run old code)
$releaseIsCurrent = (Test-Path $releaseExeFile) -and
    (-not (Test-Path $debugExeFile) -or (Get-BuildTime $releaseExePath) -ge (Get-BuildTime $debugExePath))
if ($releaseIsCurrent) {
    $exePath = $releaseExePath
    $exeFile = $releaseExeFile
    Write-Host "[OK] Using Release build" -ForegroundColor Green
} elseif (Test-Path $debugExeFile) {
    $exePath = $debugExePath
    $exeFile = $debugExeFile
    Write-Host "[OK] Using Debug build" -ForegroundColor Yellow
} else {
    Write-Host "[ERROR] JARVIS.Host.exe not found in either:" -ForegroundColor Red
    Write-Host "  $releaseExeFile" -ForegroundColor Gray
    Write-Host "  $debugExeFile" -ForegroundColor Gray
    Write-Host ""
    Write-Host "Please build the project first:" -ForegroundColor Yellow
    Write-Host "  cd backend" -ForegroundColor Gray
    Write-Host "  dotnet build --configuration Release" -ForegroundColor Gray
    exit 1
}

Write-Host "[OK] Found JARVIS.Host.exe" -ForegroundColor Green
Write-Host ""

# Reuse the running instance from this checkout. A separate checkout
# may be using the same profile, so report it rather than stopping it.
if (-not $Setup) {
    $localHosts = @($releaseExeFile, $debugExeFile)
    $existing = @(Get-Process -Name 'JARVIS.Host' -ErrorAction SilentlyContinue |
        Where-Object { $_.SessionId -eq (Get-Process -Id $PID).SessionId })
    if ($existing.Count -gt 0) {
        $local = $existing | Where-Object { $_.Path -in $localHosts } | Select-Object -First 1
        if ($local) {
            Write-Host "JARVIS is already running (PID $($local.Id)). Use Win+J to open it."
            Write-Host "To load another build, choose Exit from the JARVIS tray menu and launch again."
            exit 0
        }
        Write-Error "JARVIS is running from another location in this Windows session. Exit it from the tray before launching this checkout."
    }
}

# Architecture reminder
Write-Host "ARCHITECTURE:" -ForegroundColor Cyan
Write-Host "  JARVIS.Host.exe = Backend + UI (single process)" -ForegroundColor Gray
Write-Host "  - Host builds DI container with all services" -ForegroundColor Gray
Write-Host "  - Host launches WPF Shell on same STA thread" -ForegroundColor Gray
Write-Host "  - Shell receives service provider (FULL backend access)" -ForegroundColor Gray
Write-Host ""
Write-Host "DO NOT run JARVIS.Shell.exe separately!" -ForegroundColor Yellow
Write-Host "  (It will start in demo mode without backend)" -ForegroundColor Gray
Write-Host ""

# Start JARVIS
if ($Setup) {
    Write-Host "Starting JARVIS in SETUP mode..." -ForegroundColor Yellow
    Write-Host "  (Configure API keys)" -ForegroundColor Gray
    Write-Host ""
    # JARVIS has no console of its own: it opens one for the keys, and PowerShell must wait for it.
    exit (Start-Process -FilePath $exeFile -ArgumentList '--setup' -WorkingDirectory $exePath -Wait -PassThru).ExitCode
}

if ($Debug) {
    Write-Host "Starting JARVIS in DEBUG mode (console attached)..." -ForegroundColor Yellow
    Write-Host "  (Console output visible, window may appear)" -ForegroundColor Gray
    Write-Host ""
    
    # Start with console output
    $process = Start-Process -FilePath $exeFile -ArgumentList '--console' -WorkingDirectory $exePath -PassThru
    
    Write-Host "[OK] JARVIS started - PID $($process.Id)" -ForegroundColor Green
    Write-Host ""
    Write-Host "Waiting 5 seconds for initialization..." -ForegroundColor Yellow
    Start-Sleep -Seconds 5
    
    # Check if it's still running
    if (-not $process.HasExited) {
        $proc = Get-Process -Id $process.Id -ErrorAction SilentlyContinue
        if ($proc) {
            $memMB = [math]::Round($proc.WorkingSet64/1MB, 2)
            Write-Host "[OK] JARVIS is running:" -ForegroundColor Green
            Write-Host "  PID: $($proc.Id)" -ForegroundColor Gray
            Write-Host "  Memory: $memMB MB" -ForegroundColor Gray
            Write-Host "  Threads: $($proc.Threads.Count)" -ForegroundColor Gray
            Write-Host "  Main Window Handle: $($proc.MainWindowHandle)" -ForegroundColor Gray
            
            if ($proc.MainWindowHandle -eq 0) {
                Write-Host ""
                Write-Host "[WARNING] No main window detected!" -ForegroundColor Yellow
                Write-Host "  Window may be hidden or WPF initialization failed" -ForegroundColor Gray
                Write-Host "  Check Windows Event Viewer for errors" -ForegroundColor Gray
            } else {
                Write-Host ""
                Write-Host "[SUCCESS] JARVIS orb window should be visible!" -ForegroundColor Green
                Write-Host "  Press Win+J to activate" -ForegroundColor Cyan
            }
        }
    } else {
        Write-Host "[ERROR] JARVIS exited immediately!" -ForegroundColor Red
        Write-Host "  Exit code: $($process.ExitCode)" -ForegroundColor Gray
        Write-Host "  Check Windows Event Viewer for details" -ForegroundColor Gray
        exit $process.ExitCode
    }
} else {
    Write-Host "Starting JARVIS in NORMAL mode..." -ForegroundColor Green
    Write-Host "  (Background process, orb window should appear)" -ForegroundColor Gray
    Write-Host ""
    
    # Start detached
    $process = Start-Process -FilePath $exeFile -WorkingDirectory $exePath -PassThru
    
    Write-Host "[OK] JARVIS started - PID $($process.Id)" -ForegroundColor Green
    Write-Host ""
    Write-Host "Waiting 5 seconds for initialization..." -ForegroundColor Yellow
    Start-Sleep -Seconds 5
    
    # Verify it's running
    $proc = Get-Process -Id $process.Id -ErrorAction SilentlyContinue
    if ($proc -and -not $proc.HasExited) {
        $memMB = [math]::Round($proc.WorkingSet64/1MB, 2)
        Write-Host "[OK] JARVIS is running:" -ForegroundColor Green
        Write-Host "  PID: $($proc.Id)" -ForegroundColor Gray
        Write-Host "  Memory: $memMB MB" -ForegroundColor Gray
        Write-Host "  Threads: $($proc.Threads.Count)" -ForegroundColor Gray
        
        Write-Host ""
        Write-Host "[SUCCESS] JARVIS should be operational!" -ForegroundColor Green
        Write-Host ""
        Write-Host "Next steps:" -ForegroundColor Cyan
        Write-Host "  1. Look for the JARVIS orb window on your screen" -ForegroundColor Gray
        Write-Host "  2. Press Win+J to activate/focus it" -ForegroundColor Gray
        Write-Host "  3. Type a command and press Enter" -ForegroundColor Gray
        Write-Host ""
        Write-Host "If you don't see the window:" -ForegroundColor Yellow
        Write-Host "  - Check Windows taskbar (may be minimized)" -ForegroundColor Gray
        Write-Host "  - Check system tray for JARVIS icon" -ForegroundColor Gray
        Write-Host "  - Run: .\START_JARVIS.ps1 -Debug (for diagnostic output)" -ForegroundColor Gray
    } else {
        Write-Host "[ERROR] JARVIS process died!" -ForegroundColor Red
        Write-Host "  Run with -Debug flag for details" -ForegroundColor Gray
        exit 1
    }
}

Write-Host ""
Write-Host "======================================" -ForegroundColor Cyan
