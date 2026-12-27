# Loaded by Invoke-JarvisTests.ps1. The controller owns the host, profile and cleanup.
function Invoke-EnduranceCase($process, $result, $health, [string]$token, [string]$db) {
    $script:stage = 'Mixed desktop command workload and idle observation'
    $observations = New-Object 'Collections.Generic.List[object]'
    $latencies = New-Object 'Collections.Generic.List[double]'
    $result.actual = @{ workloadMinutes = 20; idleMinutes = 10; samples = $observations; verifiedCommands = 0 }
    $seed = Invoke-Api command $token $corpus['remember_fact'] 35000
    $notes = [JarvisWindowsTestSupport]::ReadCount($db,
        "SELECT count(*) FROM memory_records WHERE record_type='ExplicitPreference' AND provenance_source='user:quick-note' AND is_encrypted=1 AND is_deleted=0")
    if ($seed.Http -ne 200 -or $seed.Body.sessionId -ne $health.Body.sessionId -or $notes -ne 1) {
        throw 'Endurance memory seed was not independently verified'
    }

    $labels = @('time_en', 'time_hi', 'time_hinglish', 'recall_fact')
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $lastSample = -30
    $lastCommand = -5
    do {
        $elapsed = $timer.Elapsed.TotalSeconds
        $phase = if ($elapsed -lt 1200) { 'workload' } else { 'idle' }
        if ($process.HasExited) { throw 'Desktop host exited during the observation period' }
        if ($elapsed -ge ($lastSample + 30) -or $phase -ne $lastPhase -or $elapsed -ge 1800) {
            $process.Refresh()
            $wal = Get-Item -LiteralPath "$db-wal" -ErrorAction SilentlyContinue
            $children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId = $($process.Id)" -OperationTimeoutSec 5)
            $observations.Add([ordered]@{
                second = [math]::Round($elapsed, 2); phase = $phase
                cpuMs = [math]::Round($process.TotalProcessorTime.TotalMilliseconds, 1)
                workingBytes = $process.WorkingSet64; privateBytes = $process.PrivateMemorySize64
                threads = $process.Threads.Count; directChildren = $children.Count
                databaseBytes = (Get-Item -LiteralPath $db).Length; walBytes = [long]$wal.Length
                commandCount = $result.actual.verifiedCommands
            })
            $lastSample = $elapsed
            $lastPhase = $phase
            Write-Checkpoint
        }
        if ($phase -eq 'workload' -and $elapsed -ge ($lastCommand + 5)) {
            $lastCommand = $elapsed
            $label = $labels[$result.actual.verifiedCommands % $labels.Count]
            $before = Get-Date
            $request = [Diagnostics.Stopwatch]::StartNew()
            $reply = Invoke-Api command $token $corpus[$label] 35000
            $latencies.Add($request.Elapsed.TotalMilliseconds)
            if ($label -eq 'recall_fact') {
                $matchesEffect = $reply.Body.response -match '(?i)\bproject color is cobalt\b'
            }
            else {
                $minutes = @($before, (Get-Date)) | ForEach-Object {
                    $_.ToString('h:mm tt', [Globalization.CultureInfo]::InvariantCulture)
                }
                $displayed = [regex]::Match([string]$reply.Body.response, '\b\d{1,2}:\d{2} [AP]M\b')
                $matchesEffect = $displayed.Success -and $minutes -contains $displayed.Value
            }
            if ($reply.Http -ne 200 -or $reply.Body.outcome.kind -ne 'Success' -or
                $reply.Body.sessionId -ne $health.Body.sessionId -or -not $matchesEffect) {
                throw "Endurance command failed independent validation ($label)"
            }
            $result.actual.verifiedCommands++
        }
        if ($elapsed -lt 1800) { Start-Sleep -Milliseconds 250 }
    } while ($elapsed -lt 1800)

    $finalHealth = Invoke-Api health $token '' 1500
    if ($finalHealth.Http -ne 200 -or $finalHealth.Body.sessionId -ne $health.Body.sessionId -or
        $result.actual.verifiedCommands -lt 200) { throw 'Endurance observation or final readiness was incomplete' }
    $orderedLatencies = @($latencies | Sort-Object)
    $result.actual.latencyP95Ms = [math]::Round($orderedLatencies[[math]::Ceiling($latencies.Count * 0.95) - 1], 1)
    $result.actual.latencyMaxMs = [math]::Round($orderedLatencies[-1], 1)
    $result.verification = '20 minutes of commands verified against the OS clock or an independently seeded SQLite note, then 10 minutes idle and an authenticated readiness probe'
    return 'PASS'
}
