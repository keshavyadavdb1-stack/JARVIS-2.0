# ============================================================
# JARVIS API Key Setup
# Run: powershell -ExecutionPolicy Bypass -File SetupApiKeys.ps1
# ============================================================

Add-Type -AssemblyName System.Security

$vaultDir = Join-Path $env:APPDATA "JARVIS\vault\secrets"
New-Item -ItemType Directory -Path $vaultDir -Force | Out-Null

function Save-Key {
    param([string]$keyName, [string]$value)
    # Store as JSON payload encrypted with DPAPI — matches WindowsSecretsAdapter format
    $now  = [System.DateTimeOffset]::UtcNow.ToString("O")
    $json = '{"Value":"' + $value + '","Owner":"JARVIS.AIGateway","CreatedAt":"' + $now + '","UpdatedAt":"' + $now + '"}'
    $bytes     = [System.Text.Encoding]::UTF8.GetBytes($json)
    $encrypted = [System.Security.Cryptography.ProtectedData]::Protect(
        $bytes, $null,
        [System.Security.Cryptography.DataProtectionScope]::CurrentUser)
    $path = Join-Path $vaultDir "$keyName.secret"
    [System.IO.File]::WriteAllBytes($path, $encrypted)
}

function Key-Exists {
    param([string]$keyName)
    return Test-Path (Join-Path $vaultDir "$keyName.secret")
}

function Read-ApiKey {
    param([string]$prompt)
    $secret = Read-Host $prompt -AsSecureString
    if ($null -eq $secret) { return '' }
    $buffer = [IntPtr]::Zero
    try {
        $buffer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secret)
        return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($buffer).Trim()
    }
    finally {
        if ($buffer -ne [IntPtr]::Zero) { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($buffer) }
        $secret.Dispose()
    }
}

Clear-Host
Write-Host ""
Write-Host "  ============================================" -ForegroundColor Cyan
Write-Host "         JARVIS API Key Setup               " -ForegroundColor Cyan
Write-Host "  Keys encrypted with Windows DPAPI.        " -ForegroundColor Cyan
Write-Host "  Stored locally, never sent anywhere.      " -ForegroundColor Cyan
Write-Host "  ============================================" -ForegroundColor Cyan
Write-Host ""
Write-Host "  Press Enter to skip any key you don't have." -ForegroundColor DarkGray
Write-Host ""

# ── GROQ ──────────────────────────────────────────────────────────────────────
Write-Host "  [1] Groq (free, fastest)" -ForegroundColor Yellow
Write-Host "      Get key: https://console.groq.com/keys" -ForegroundColor DarkGray
if (Key-Exists "AI_GroqApiKey") {
    Write-Host "      Status: ALREADY SET" -ForegroundColor Green
}
$groq = Read-ApiKey "      Enter Groq API key (or press Enter to skip)"
Write-Host ""

if ($groq.Trim() -ne "") {
    Save-Key "AI_GroqApiKey" $groq.Trim()
    Write-Host "      Groq key saved." -ForegroundColor Green
} elseif (Key-Exists "AI_GroqApiKey") {
    Write-Host "      Groq key unchanged." -ForegroundColor DarkGray
} else {
    Write-Host "      Groq skipped." -ForegroundColor DarkGray
}
Write-Host ""

# ── GEMINI ────────────────────────────────────────────────────────────────────
Write-Host "  [2] Gemini (free tier)" -ForegroundColor Yellow
Write-Host "      Get key: https://aistudio.google.com/app/apikey" -ForegroundColor DarkGray
if (Key-Exists "AI_GeminiApiKey") {
    Write-Host "      Status: ALREADY SET" -ForegroundColor Green
}
$gemini = Read-ApiKey "      Enter Gemini API key (or press Enter to skip)"
Write-Host ""

if ($gemini.Trim() -ne "") {
    Save-Key "AI_GeminiApiKey" $gemini.Trim()
    Write-Host "      Gemini key saved." -ForegroundColor Green
} elseif (Key-Exists "AI_GeminiApiKey") {
    Write-Host "      Gemini key unchanged." -ForegroundColor DarkGray
} else {
    Write-Host "      Gemini skipped." -ForegroundColor DarkGray
}
Write-Host ""

# ── OPENROUTER ────────────────────────────────────────────────────────────────
Write-Host "  [3] OpenRouter" -ForegroundColor Yellow
Write-Host "      Get key: https://openrouter.ai/settings/keys" -ForegroundColor DarkGray
if (Key-Exists "AI_OpenRouterApiKey") {
    Write-Host "      Status: ALREADY SET" -ForegroundColor Green
}
$or = Read-ApiKey "      Enter OpenRouter API key (or press Enter to skip)"
Write-Host ""

if ($or.Trim() -ne "") {
    Save-Key "AI_OpenRouterApiKey" $or.Trim()
    Write-Host "      OpenRouter key saved." -ForegroundColor Green
} elseif (Key-Exists "AI_OpenRouterApiKey") {
    Write-Host "      OpenRouter key unchanged." -ForegroundColor DarkGray
} else {
    Write-Host "      OpenRouter skipped." -ForegroundColor DarkGray
}
Write-Host ""

# ── Summary ───────────────────────────────────────────────────────────────────
Write-Host "  -------- Key Status --------" -ForegroundColor Cyan

$g  = if (Key-Exists "AI_GroqApiKey")       { "SET" } else { "not set" }
$gm = if (Key-Exists "AI_GeminiApiKey")     { "SET" } else { "not set" }
$or2= if (Key-Exists "AI_OpenRouterApiKey") { "SET" } else { "not set" }

Write-Host "    Groq        : $g"
Write-Host "    Gemini      : $gm"
Write-Host "    OpenRouter  : $or2"
Write-Host ""

$anySet = ((Key-Exists "AI_GroqApiKey") -or (Key-Exists "AI_GeminiApiKey") -or (Key-Exists "AI_OpenRouterApiKey"))
if ($anySet) {
    Write-Host "  Done! Launch JARVIS and press Win+J to use AI." -ForegroundColor Cyan
} else {
    Write-Host "  No keys set. JARVIS works for local commands only." -ForegroundColor Yellow
}

Write-Host ""
Read-Host "  Press Enter to close"

