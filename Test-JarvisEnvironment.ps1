<#
.SYNOPSIS
    Read-only environment diagnostic for JARVIS (backend\JARVIS.slnx, net10.0-windows).

.DESCRIPTION
    Detects missing BUILD and RUN prerequisites on a Windows machine.
    Makes NO system changes: installs nothing, writes no files, sets no variables.
    Secret values are never printed. Vault entries are only test-decrypted in memory
    to confirm they belong to this Windows user (DPAPI CurrentUser).

    Exit code: 0 = no FAIL in the selected scope, 1 = at least one FAIL.

.PARAMETER Scope
    Build | Run | All (default All)

.PARAMETER SkipNetwork
    Skip HTTPS reachability checks (nuget.org, AI providers, weather, search).

.PARAMETER ProjectRoot
    Path to the JARVIS-2.0 folder. Defaults to this script's folder.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Test-JarvisEnvironment.ps1
    powershell -ExecutionPolicy Bypass -File .\Test-JarvisEnvironment.ps1 -Scope Build -SkipNetwork
#>
[CmdletBinding()]
param(
    [ValidateSet('Build','Run','All')] [string]$Scope = 'All',
    [switch]$SkipNetwork,
    [string]$ProjectRoot
)
# PS 5.1: $PSScriptRoot is not populated inside param() defaults
if (-not $ProjectRoot) { $ProjectRoot = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path } }

$ErrorActionPreference = 'Continue'
$script:Results = New-Object System.Collections.Generic.List[object]

function Add-Result {
    param([string]$Area, [string]$Check, [ValidateSet('PASS','WARN','FAIL','INFO')] [string]$Status, [string]$Detail, [string]$Fix = '')
    $script:Results.Add([pscustomobject]@{ Area=$Area; Check=$Check; Status=$Status; Detail=$Detail; Fix=$Fix })
    $color = @{ PASS='Green'; WARN='Yellow'; FAIL='Red'; INFO='Gray' }[$Status]
    Write-Host ("  [{0}] {1,-38} {2}" -f $Status, $Check, $Detail) -ForegroundColor $color
    if ($Fix -and $Status -ne 'PASS') { Write-Host ("         -> {0}" -f $Fix) -ForegroundColor DarkGray }
}
function Section([string]$t) { Write-Host ""; Write-Host "== $t" -ForegroundColor Cyan }
$doBuild = $Scope -in 'Build','All'
$doRun   = $Scope -in 'Run','All'

$backend = Join-Path $ProjectRoot 'backend'
$hostDir = Join-Path $backend 'src\JARVIS.Host'

# --------------------------------------------------------------------------
Section "Operating system"
$os = Get-CimInstance Win32_OperatingSystem
if ([Environment]::Is64BitOperatingSystem -and [Environment]::OSVersion.Version.Major -ge 10) {
    Add-Result OS 'Windows 10/11 x64' PASS "$($os.Caption) build $($os.BuildNumber)"
} else {
    Add-Result OS 'Windows 10/11 x64' FAIL "$($os.Caption) $env:PROCESSOR_ARCHITECTURE" 'JARVIS targets net10.0-windows x64 only.'
}
$lp = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\FileSystem' -EA SilentlyContinue).LongPathsEnabled
Add-Result OS 'Long paths enabled' $(if ($lp -eq 1) {'PASS'} else {'WARN'}) "LongPathsEnabled=$lp" 'Optional; deep obj\ paths may exceed 260 chars if the project is moved to a deeper folder.'

# --------------------------------------------------------------------------
Section ".NET"
$dotnet = Get-Command dotnet -EA SilentlyContinue
if (-not $dotnet) {
    Add-Result .NET 'dotnet host on PATH' FAIL 'dotnet.exe not found' 'Install .NET 10 SDK (build) or .NET 10 Desktop Runtime x64 (run only).'
} else {
    Add-Result .NET 'dotnet host on PATH' PASS $dotnet.Source
    $sdks = @(& dotnet --list-sdks 2>$null | Where-Object { $_ -match '^\d' })
    $sdk10 = $sdks | Where-Object { $_ -match '^10\.' }
    if ($doBuild) {
        if ($sdk10) { Add-Result .NET '.NET SDK 10.0.x' PASS (($sdk10 | ForEach-Object { ($_ -split ' ')[0] }) -join ', ') }
        else { Add-Result .NET '.NET SDK 10.0.x' FAIL $(if ($sdks) { 'Only: ' + (($sdks | % { ($_ -split ' ')[0] }) -join ', ') } else { 'No SDK installed' }) 'winget install Microsoft.DotNet.SDK.10   (original machine used feature band 10.0.300)' }
    }
    $rts = @(& dotnet --list-runtimes 2>$null)
    $core10 = $rts | Where-Object { $_ -match '^Microsoft\.NETCore\.App 10\.' }
    $desk10 = $rts | Where-Object { $_ -match '^Microsoft\.WindowsDesktop\.App 10\.' }
    if ($doRun) {
        Add-Result .NET 'Microsoft.NETCore.App 10.x' $(if ($core10) {'PASS'} else {'FAIL'}) $(if ($core10) { ($core10 | % { ($_ -split ' ')[1] }) -join ', ' } else { 'missing' }) 'Included in .NET 10 SDK, or install .NET 10 Desktop Runtime x64.'
        Add-Result .NET 'Microsoft.WindowsDesktop.App 10.x' $(if ($desk10) {'PASS'} else {'FAIL'}) $(if ($desk10) { ($desk10 | % { ($_ -split ' ')[1] }) -join ', ' } else { 'missing (needed for WPF/WinForms shell)' }) 'winget install Microsoft.DotNet.DesktopRuntime.10   (SDK includes it)'
    }
}

# --------------------------------------------------------------------------
Section "Native runtime libraries"
$vc = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64' -EA SilentlyContinue
if (-not $vc) { $vc = Get-ItemProperty 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\x64' -EA SilentlyContinue }
if ($vc -and $vc.Installed -eq 1) { Add-Result Native 'VC++ 2015-2022 Redist x64' PASS $vc.Version }
else { Add-Result Native 'VC++ 2015-2022 Redist x64' $(if ($doRun) {'FAIL'} else {'WARN'}) 'not installed' 'winget install Microsoft.VCRedist.2015+.x64   (needed by ONNX Runtime, Tesseract, Vosk native DLLs)' }

# --------------------------------------------------------------------------
Section "Project files"
$req = @(
    @{ P='backend\JARVIS.slnx';                       W='solution' },
    @{ P='backend\src\JARVIS.Host\JARVIS.Host.csproj'; W='host project' },
    @{ P='backend\src\JARVIS.Host\appsettings.json';   W='host config' }
)
foreach ($r in $req) {
    $full = Join-Path $ProjectRoot $r.P
    Add-Result Project $r.P $(if (Test-Path $full) {'PASS'} else {'FAIL'}) $r.W 'Project copy is incomplete.'
}
if ($doBuild -and (Test-Path (Join-Path $backend 'global.json'))) { Add-Result Project 'global.json' INFO 'present - pins SDK version' }

# Stale restore output from another machine
$assets = Join-Path $hostDir 'obj\JARVIS.Host.csproj.nuget.g.props'
if (Test-Path $assets) {
    $line = Select-String -Path $assets -Pattern '<NuGetPackageFolders[^>]*>([^<]+)<' | Select-Object -First 1
    if ($line) {
        $folder = $line.Matches[0].Groups[1].Value.Split(';')[0]
        if ($folder -and -not (Test-Path $folder)) {
            Add-Result Project 'obj\ restore state' WARN "restored on another machine ($folder)" 'Run: dotnet restore backend\JARVIS.slnx  (regenerates obj; no need to delete anything)'
        } else { Add-Result Project 'obj\ restore state' PASS 'matches local NuGet cache' }
    }
} else { Add-Result Project 'obj\ restore state' INFO 'not restored yet (dotnet restore will create it)' }

# --------------------------------------------------------------------------
Section "Models and assets (git-ignored: must be copied, not cloned)"
$assetsList = @(
    @{ P='backend\models\vosk\vosk-model-small-en-us-0.15\am\final.mdl';   Need='RUN';  W='Vosk wake-word model' },
    @{ P='backend\models\vosk\vosk-model-small-en-us-0.15\graph\HCLr.fst'; Need='RUN';  W='Vosk graph' },
    @{ P='backend\models\bge-small-en-v1.5\model_quantized.onnx';           Need='OPT';  W='BGE embedding model' },
    @{ P='backend\models\bge-small-en-v1.5\tokenizer.json';                 Need='OPT';  W='BGE tokenizer' },
    @{ P='backend\resources\calendars\us-holidays.json';                    Need='OPT';  W='holiday calendar' }
)
foreach ($a in $assetsList) {
    $full = Join-Path $ProjectRoot $a.P
    if (Test-Path $full) { Add-Result Assets $a.W PASS ("{0:N1} MB" -f ((Get-Item $full).Length/1MB)) }
    else { Add-Result Assets $a.W $(if ($a.Need -eq 'RUN') {'FAIL'} else {'WARN'}) "missing: $($a.P)" 'Copy backend\models from the source machine, or run backend\download-vosk-model.ps1 / download-bge-model.ps1.' }
}
# Known path quirk: MemoryAndKnowledgeModule looks 4 levels up (backend\src\models) then %APPDATA%\JARVIS\models
$bgeDev = Join-Path $backend 'src\models\bge-small-en-v1.5\model_quantized.onnx'
$bgeApp = Join-Path $env:APPDATA 'JARVIS\models\bge-small-en-v1.5\model_quantized.onnx'
if ((Test-Path $bgeDev) -or (Test-Path $bgeApp)) { Add-Result Assets 'BGE visible to app at runtime' PASS 'ONNX embeddings will load' }
else { Add-Result Assets 'BGE visible to app at runtime' WARN 'app will use hash-based fallback embeddings' 'Code looks in backend\src\models\ or %APPDATA%\JARVIS\models\, not backend\models\ (path bug).' }

# --------------------------------------------------------------------------
if ($doRun) {
    Section "Build output"
    foreach ($cfg in 'Debug','Release') {
        $exe = Join-Path $hostDir "bin\$cfg\net10.0-windows\JARVIS.Host.exe"
        if (Test-Path $exe) { Add-Result Build "JARVIS.Host.exe ($cfg)" PASS ((Get-Item $exe).LastWriteTime.ToString('yyyy-MM-dd HH:mm')) }
        else { Add-Result Build "JARVIS.Host.exe ($cfg)" INFO 'not built' }
    }
    Add-Result Build 'Launch location' INFO 'Must run from bin\<Config>\net10.0-windows (models resolved 5 levels up)'

    # ----------------------------------------------------------------------
    Section "Secrets vault (DPAPI, CurrentUser - not transferable between users/machines)"
    $vault = Join-Path $env:APPDATA 'JARVIS\vault\secrets'
    $keys = 'AI_GroqApiKey','AI_GeminiApiKey','AI_OpenRouterApiKey'
    Add-Type -AssemblyName System.Security
    $usable = 0
    foreach ($k in $keys) {
        $f = Join-Path $vault "$k.secret"
        if (-not (Test-Path $f)) { Add-Result Secrets $k INFO 'not set'; continue }
        try {
            $plain = [System.Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($f), $null, 'CurrentUser')
            [Array]::Clear($plain, 0, $plain.Length)
            Add-Result Secrets $k PASS 'present and decryptable by this user'
            $usable++
        } catch {
            Add-Result Secrets $k FAIL 'present but NOT decryptable (copied from another user/machine?)' 'Re-enter with: JARVIS.Host.exe --setup  (or backend\SetupApiKeys.ps1)'
        }
    }
    if ($usable -eq 0) { Add-Result Secrets 'At least one AI key' FAIL 'none usable - first launch blocks on an interactive key prompt' 'Run backend\SetupApiKeys.ps1 or JARVIS.Host.exe --setup before launching. Groq is the preferred provider.' }

    # ----------------------------------------------------------------------
    Section "Voice and audio"
    try {
        Add-Type -AssemblyName System.Speech
        $synth = New-Object System.Speech.Synthesis.SpeechSynthesizer
        $voices = $synth.GetInstalledVoices() | Where-Object Enabled | ForEach-Object { $_.VoiceInfo }
        $synth.Dispose()
        $cfgVoice = 'Microsoft Zira Desktop'
        try { $cfgVoice = (Get-Content (Join-Path $hostDir 'appsettings.json') -Raw | ConvertFrom-Json).VoiceRuntime.TTS.VoiceName } catch {}
        if ($voices.Name -contains $cfgVoice) { Add-Result Voice "TTS voice '$cfgVoice'" PASS 'installed' }
        elseif ($voices | Where-Object { $_.Culture.Name -like 'en-*' }) { Add-Result Voice "TTS voice '$cfgVoice'" WARN 'missing; app falls back to another English voice' 'Settings > Time & language > Speech > Add voices' }
        else { Add-Result Voice 'English TTS voice' FAIL 'no English SAPI voice' 'Install an English speech pack (Settings > Time & language > Speech).' }
        $rec = [System.Speech.Recognition.SpeechRecognitionEngine]::InstalledRecognizers() | Where-Object { $_.Culture.Name -like 'en-*' }
        Add-Result Voice 'English speech recognizer (SAPI)' $(if ($rec) {'PASS'} else {'FAIL'}) $(if ($rec) { $rec[0].Description } else { 'none' }) 'Add English (US) language with Speech recognition feature.'
    } catch { Add-Result Voice 'System.Speech' WARN $_.Exception.Message }

    $mics = Get-PnpDevice -Class AudioEndpoint -Status OK -EA SilentlyContinue | Where-Object FriendlyName -match 'Microphone|Mic|Headset'
    Add-Result Voice 'Active microphone' $(if ($mics) {'PASS'} else {'WARN'}) $(if ($mics) { $mics[0].FriendlyName } else { 'none active' }) 'Voice features need a microphone; text commands still work.'
    $mp = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone\NonPackaged' -EA SilentlyContinue).Value
    Add-Result Voice 'Mic access for desktop apps' $(if ($mp -ne 'Deny') {'PASS'} else {'FAIL'}) "NonPackaged=$mp" 'Settings > Privacy & security > Microphone > Let desktop apps access your microphone.'

    # ----------------------------------------------------------------------
    Section "Ports (localhost listeners)"
    foreach ($p in 5001, 8765) {
        $used = Get-NetTCPConnection -State Listen -LocalPort $p -EA SilentlyContinue
        $what = @{ 5001='Testing HTTP API'; 8765='Browser bridge' }[$p]
        if ($used) { Add-Result Ports "$p ($what)" WARN "in use by PID $($used[0].OwningProcess)" 'Stop the other process or change the port in appsettings.json.' }
        else { Add-Result Ports "$p ($what)" PASS 'free' }
    }

    # ----------------------------------------------------------------------
    Section "Hardware control"
    try { $b = Get-CimInstance -Namespace root\wmi -ClassName WmiMonitorBrightness -EA Stop; Add-Result Hardware 'WMI brightness control' PASS "current=$($b[0].CurrentBrightness)" }
    catch { Add-Result Hardware 'WMI brightness control' WARN 'not supported (typical on desktop monitors)' 'Brightness commands will fail; everything else works.' }

    # ----------------------------------------------------------------------
    Section "Optional components"
    $tessCandidates = @("$env:ProgramFiles\Tesseract-OCR\tesseract.exe", "${env:ProgramFiles(x86)}\Tesseract-OCR\tesseract.exe", "$env:LOCALAPPDATA\Programs\Tesseract-OCR\tesseract.exe")
    $tess = $tessCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if ($tess) {
        $td = Join-Path (Split-Path $tess) 'tessdata'
        $langs = foreach ($l in 'eng','hin') { if (Test-Path (Join-Path $td "$l.traineddata")) { "$l=ok" } else { "$l=MISSING" } }
        Add-Result Optional 'Tesseract OCR' $(if ($langs -match 'MISSING') {'WARN'} else {'PASS'}) "$tess ($($langs -join ', '))" 'Config uses eng+hin; add hin.traineddata or change Vision:TesseractLanguages.'
    } else { Add-Result Optional 'Tesseract OCR' INFO 'not installed - vision falls back to cloud (Gemini)' 'Optional: winget install UB-Mannheim.TesseractOCR' }

    if (-not $SkipNetwork) {
        try { $tags = Invoke-RestMethod 'http://localhost:11434/api/tags' -TimeoutSec 3; $has = $tags.models.name -match '^llava'
              Add-Result Optional 'Ollama + llava:7b' $(if ($has) {'PASS'} else {'WARN'}) $(if ($has) {'running, model present'} else {'running, llava missing'}) 'ollama pull llava:7b' }
        catch { Add-Result Optional 'Ollama (local vision)' INFO 'not running/not installed - optional' }
    }
    # Google STT service is ALWAYS launched by SttServiceLifecycleManager as `python <script> server`
    $pyCmd = Get-Command python -EA SilentlyContinue
    if (-not $pyCmd) {
        Add-Result Optional 'Python for Google STT service' WARN 'python not on PATH - STT service will not start' 'Install Python 3.x, then: python -m pip install pywin32 pyaudiowpatch SpeechRecognition'
    } else {
        $missing = & python -c "import importlib.util as u;print(','.join(m for m in ['win32pipe','pyaudiowpatch','speech_recognition'] if not u.find_spec(m)))" 2>$null
        if ($missing) { Add-Result Optional 'Google STT Python packages' WARN "$(& python -V 2>&1); missing: $missing" 'python -m pip install pywin32 pyaudiowpatch SpeechRecognition  (else the service crash-loops 5x, JARVIS continues)' }
        else { Add-Result Optional 'Google STT Python packages' PASS (& python -V 2>&1) }
    }
    Add-Result Optional 'Python Vosk/Piper workers' INFO 'disabled (UsePythonWorkers=false)' 'Would need Python 3.11/3.12 (numpy<2, piper-tts 1.2.0) and a Piper model.'
}

# --------------------------------------------------------------------------
if (-not $SkipNetwork) {
    Section "Network reachability (HTTPS, no credentials sent)"
    $targets = @()
    if ($doBuild) { $targets += @{ U='https://api.nuget.org/v3/index.json'; N='NuGet.org (restore)'; Req=$true } }
    if ($doRun) {
        $targets += @{ U='https://api.groq.com';                        N='Groq (primary AI + STT)'; Req=$false }
        $targets += @{ U='https://generativelanguage.googleapis.com';   N='Gemini (fallback/vision)'; Req=$false }
        $targets += @{ U='https://openrouter.ai';                       N='OpenRouter';              Req=$false }
        $targets += @{ U='https://api.open-meteo.com';                  N='Open-Meteo (weather)';    Req=$false }
        $targets += @{ U='https://html.duckduckgo.com';                 N='DuckDuckGo (web search)'; Req=$false }
    }
    foreach ($t in $targets) {
        try {
            $null = Invoke-WebRequest -Uri $t.U -Method Head -TimeoutSec 8 -UseBasicParsing -EA Stop
            Add-Result Network $t.N PASS 'reachable'
        } catch {
            # Any HTTP status response means TLS + DNS worked
            if ($_.Exception.Response) { Add-Result Network $t.N PASS "reachable (HTTP $([int]$_.Exception.Response.StatusCode))" }
            else { Add-Result Network $t.N $(if ($t.Req) {'FAIL'} else {'WARN'}) $_.Exception.Message 'Check proxy/firewall.' }
        }
    }
}

# --------------------------------------------------------------------------
Section "Summary ($Scope)"
$fail = @($script:Results | Where-Object Status -eq 'FAIL')
$warn = @($script:Results | Where-Object Status -eq 'WARN')
Write-Host ("  PASS={0}  WARN={1}  FAIL={2}" -f @($script:Results | ? Status -eq 'PASS').Count, $warn.Count, $fail.Count)
if ($fail.Count) {
    Write-Host "  Blocking issues:" -ForegroundColor Red
    $fail | ForEach-Object { Write-Host ("   - {0}: {1}" -f $_.Check, $_.Fix) -ForegroundColor Red }
    exit 1
}
Write-Host "  No blocking issues for scope '$Scope'." -ForegroundColor Green
exit 0
