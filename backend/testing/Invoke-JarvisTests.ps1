#Requires -Version 5.1
[CmdletBinding()]
param(
    [ValidateSet('Run', 'Resume', 'FailedOnly', 'List')][string]$Mode = 'Run',
    [ValidateSet('Smoke', 'Core', 'Memory', 'Reminders', 'Permissions', 'Voice', 'AI', 'Performance', 'Packaging', 'Browser', 'Corpus', 'Regression', 'Validation', 'Endurance', 'All')]
    [string]$Group,
    [string]$Id,
    [ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9_-]{0,39}$')][string]$Checkpoint = 'default',
    [ValidateRange(1024, 65535)][int]$Port = 5001,
    [switch]$Force,
    [ValidateSet('None', 'Failure', 'Timeout', 'Hold')][string]$ValidationFault = 'None',
    [ValidateRange(1, 999)][int]$ValidationRevision = 1
)

$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$root = Join-Path $repo '.artifacts\JarvisTesting'
$state = Join-Path $root "checkpoints\$Checkpoint"
$manifest = Join-Path $state 'manifest.json'
$utf8 = New-Object Text.UTF8Encoding($false)
if ($env:OS -ne 'Windows_NT') { throw 'The controller requires Windows.' }
. (Join-Path $PSScriptRoot 'Invoke-EnduranceCase.ps1')
if (($ValidationFault -ne 'None' -or $ValidationRevision -ne 1) -and $Group -ne 'Validation') {
    throw 'Fault injection and fixture revisions require -Group Validation.'
}

function Save-Atomic($path, [string]$content) {
    $next = "$path.tmp"
    [IO.File]::WriteAllText($next, $content, $utf8)
    if ([IO.File]::Exists($path)) { [IO.File]::Replace($next, $path, "$path.bak") }
    else { [IO.File]::Move($next, $path) }
}

function Get-Digest([string]$value) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash($utf8.GetBytes($value))).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

function Assert-PlainPath([string]$path) {
    for ($parent = $path; $parent; $parent = [IO.Path]::GetDirectoryName($parent)) {
        if ((Test-Path -LiteralPath $parent) -and
            ((Get-Item -LiteralPath $parent -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'A controller directory is a reparse point.'
        }
    }
}

function Clear-Scratch([string]$name) {
    $parsed = [guid]::Empty
    if (-not [guid]::TryParseExact($name, 'N', [ref]$parsed)) { return 'Deferred: invalid scratch identity' }
    $path = [IO.Path]::GetFullPath((Join-Path $state "scratch\$name"))
    if (-not $path.StartsWith("$state\scratch\", [StringComparison]::OrdinalIgnoreCase)) {
        return 'Deferred: scratch is outside the checkpoint'
    }
    try {
        Assert-PlainPath $path
        if (-not (Test-Path -LiteralPath $path)) { return 'Absent' }
        $owner = Join-Path $path '.controller-owned'
        Assert-PlainPath $owner
        if (-not [IO.File]::Exists($owner) -or [IO.File]::ReadAllText($owner) -ne $name) {
            return 'Deferred: ownership marker unavailable'
        }
        # Check one level at a time so enumeration never follows a junction.
        $dirs = New-Object 'Collections.Generic.Stack[string]'
        $dirs.Push($path)
        while ($dirs.Count) {
            foreach ($item in Get-ChildItem -LiteralPath ($dirs.Pop()) -Force) {
                if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { return 'Deferred: reparse point in scratch' }
                if ($item.PSIsContainer) { $dirs.Push($item.FullName) }
            }
        }
        Remove-Item -LiteralPath $path -Recurse -Force
        return 'Removed'
    }
    catch { return 'Deferred: scratch removal failed' }
}

function Start-Owned([string]$exe, [string]$arguments, [string]$cwd, [hashtable]$overrides, [switch]$Capture) {
    $info = New-Object Diagnostics.ProcessStartInfo($exe, $arguments)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WorkingDirectory = $cwd
    $info.RedirectStandardOutput = $Capture.IsPresent
    $info.RedirectStandardError = $Capture.IsPresent
    $info.RedirectStandardInput = $true
    foreach ($key in @($info.EnvironmentVariables.Keys)) {
        if ($key -match '^(JARVIS_|DOTNET_STARTUP_HOOKS$|DOTNET_ADDITIONAL_DEPS$|DOTNET_SHARED_STORE$|VSTEST_|(GROQ|GEMINI|GOOGLE|OPENROUTER|OPENAI)_API_KEY$|PYTHONPATH$)') {
            $info.EnvironmentVariables.Remove($key)
        }
    }
    if ($scratch) {
        $info.EnvironmentVariables['TEMP'] = $scratch
        $info.EnvironmentVariables['TMP'] = $scratch
    }
    $info.EnvironmentVariables['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $info.EnvironmentVariables['MSBUILDDISABLENODEREUSE'] = '1'
    foreach ($key in $overrides.Keys) { $info.EnvironmentVariables[$key] = $overrides[$key] }
    $process = [Diagnostics.Process]::Start($info)
    try {
        $job = [JarvisWindowsTestSupport]::Own($process)
        $process.StandardInput.Close()
        $child = @{ Process = $process; Job = $job }
        if ($Capture) {
            $child.Out = $process.StandardOutput.ReadToEndAsync()
            $child.Err = $process.StandardError.ReadToEndAsync()
        }
        return $child
    }
    catch {
        if ($job) { $job.Dispose() }
        if (-not $process.HasExited) { $process.Kill() }
        $process.Dispose()
        throw
    }
}

function Invoke-Child([string]$exe, [string]$arguments, [int]$seconds, [string]$cwd = $repo, $tracked = $null) {
    $child = Start-Owned $exe $arguments $cwd @{} -Capture
    try {
        if ($tracked) {
            $tracked.process = @{ pid = $child.Process.Id; startedUtc = $child.Process.StartTime.ToUniversalTime().ToString('o') }
            Write-Checkpoint
        }
        if (-not $child.Process.WaitForExit($seconds * 1000)) {
            throw (New-Object TimeoutException("Child exceeded its ${seconds}s deadline"))
        }
        $code = $child.Process.ExitCode
        $child.Job.Dispose() # Release inherited pipe handles even when a subprocess outlives the parent.
        if (-not $child.Out.Wait(3000) -or -not $child.Err.Wait(3000)) {
            throw (New-Object TimeoutException('Child output did not close'))
        }
        return @{ Code = $code; Out = $child.Out; Err = $child.Err }
    }
    finally {
        $child.Job.Dispose()
        $exited = $child.Process.WaitForExit(3000)
        if ($tracked -and $tracked.process) { $tracked.process.shutdownConfirmed = $exited }
        $child.Process.Dispose()
    }
}

function Get-TreeDigest([string]$directory) {
    $prefixLength = $directory.Length + 1
    $lines = @(Get-ChildItem -LiteralPath $directory -File -Recurse -Force | Sort-Object FullName | ForEach-Object {
        '{0} {1}' -f $_.FullName.Substring($prefixLength), (Get-FileHash -LiteralPath $_.FullName).Hash
    })
    Get-Digest ($lines -join "`n")
}

function Get-SourceDigest {
    $paths = & git -c core.quotepath=false ls-files --cached --others --exclude-standard -- $roots
    if ($LASTEXITCODE -ne 0) { throw 'Cannot enumerate source inputs.' }
    Get-Digest (@($paths | Sort-Object -Unique | ForEach-Object {
        if (Test-Path -LiteralPath $_ -PathType Leaf) { "$_ $((Get-FileHash -LiteralPath $_).Hash)" }
        else { "$_ deleted" }
    }) -join "`n")
}

function Get-Result($case, $attempt) {
    $expected = $case.Expected
    if ($case.Kind -eq 'DotNet') { $expected = 'TRX reports executed tests, zero failures, and exit 0' }
    [ordered]@{
        id = $case.Id; category = $case.Group; evidenceType = $case.Evidence
        sourceCommit = $commit; sourceFingerprint = $source; configurationFingerprint = $fingerprints[$case.Id]
        build = $null; startedUtc = [DateTime]::UtcNow.ToString('o'); durationMs = $null
        status = 'NOT_RUN'; expected = $expected; actual = $null; verification = $null; failureReason = $null
        prerequisites = @($case.Prerequisite); evidence = "manifest.json#attempts/$attempt"
        scratch = $attempt; inProgress = $true; cleanup = $null; process = $null; totals = $null
    }
}

function Get-BuildTarget($case) {
    if ($case.Kind -eq 'Runtime') { return 'JARVIS.Host' }
    if ($case.Kind -eq 'DotNet') { return "JARVIS.$($case.Project).Tests" }
}

function Read-Build([string]$target) {
    if ($buildChecks.ContainsKey($target)) { return $buildChecks[$target] }
    $where = Join-Path $buildRoot "bin\$target\release"
    $stamp = Join-Path $buildRoot "$target.sha256"
    if ((Test-Path -LiteralPath $stamp) -and (Test-Path -LiteralPath $where)) {
        $digest = Get-TreeDigest $where
        if ($digest -eq [IO.File]::ReadAllText($stamp)) { $buildChecks[$target] = $digest; return $digest }
    }
}

function Confirm-Build($case, $result) {
    $target = Get-BuildTarget $case
    $digest = Read-Build $target
    if (-not $digest) {
        $project = if ($case.Kind -eq 'Runtime') { "backend/src/$target/$target.csproj" } else { "backend/tests/$target/$target.csproj" }
        # Repair a modified cache into a fresh build root on the next controller invocation.
        $stamp = Join-Path $buildRoot "$target.sha256"
        if (Test-Path -LiteralPath $stamp) { throw 'Build integrity check failed. Use the recovery instructions in the quick-start.' }
        $script:stage = 'Release build'
        $rebuild = if (Test-Path -LiteralPath (Join-Path $buildRoot "bin\$target\release")) { ' -t:Rebuild' } else { '' }
        $build = Invoke-Child $dotnet "build $project -c Release -m:2$rebuild -p:JarvisProductionPackage=false --artifacts-path `"$buildRoot`" --disable-build-servers -v quiet" 480
        if ($build.Code -ne 0) {
            $codes = @([regex]::Matches(($build.Out.Result + $build.Err.Result), '\b(?:NU|MSB|NETSDK|CS)\d{4}\b') |
                ForEach-Object Value | Sort-Object -Unique)
            $result.actual = @{ exitCode = $build.Code; diagnosticCodes = $codes }
            throw 'Release build failed'
        }
        if ((Get-SourceDigest) -ne $source) { throw 'Source changed during build; output receipt was withheld' }
        $digest = Get-TreeDigest (Join-Path $buildRoot "bin\$target\release")
        Save-Atomic $stamp $digest
        $buildChecks[$target] = $digest
    }
    $result.build = @{ target = $target; sha256 = $digest; configuration = 'Release'; productionPackage = $false }
    return (Join-Path $buildRoot "bin\$target\release")
}

function Invoke-DotNetCase($case, $result, [string]$output) {
    $script:stage = 'Focused .NET test execution'
    $target = Get-BuildTarget $case
    $project = "backend/tests/$target/$target.csproj"
    $filter = ''
    if ($case.Filter) {
        $terms = @($case.Filter.Split('|') | ForEach-Object { "FullyQualifiedName~$_" })
        $filter = ' --filter "' + ($terms -join '|') + '"'
    }
    $run = Invoke-Child $dotnet "test $project -c Release --no-build --artifacts-path `"$buildRoot`" --results-directory `"$scratch`" --logger trx`;LogFileName=result.trx$filter" 240
    $trx = Join-Path $scratch 'result.trx'
    if (-not (Test-Path -LiteralPath $trx)) {
        $result.actual = @{ exitCode = $run.Code }
        throw 'VSTest did not produce a result file'
    }
    [xml]$data = Get-Content -LiteralPath $trx -Raw
    $count = $data.TestRun.ResultSummary.Counters
    # VSTest 18 can report zero in notExecuted even when individual xUnit results are NotExecuted.
    $skipped = @($data.TestRun.Results.UnitTestResult | Where-Object outcome -in @('NotExecuted', 'Skipped')).Count
    $result.totals = @{ total = [int]$count.total; executed = [int]$count.executed; passed = [int]$count.passed
        failed = [int]$count.failed; skipped = $skipped }
    $failures = @($data.TestRun.Results.UnitTestResult | Where-Object outcome -eq 'Failed' | ForEach-Object {
        ($_.testName -split '\(')[0] -replace '[^a-zA-Z0-9_.]', ''
    } | Select-Object -First 20)
    $result.actual = @{ exitCode = $run.Code; failedMethods = $failures }
    $result.verification = 'VSTest TRX counters and process exit code'
    if ($run.Code -ne 0 -or $result.totals.failed -or $result.totals.passed -ne $result.totals.executed) {
        throw 'VSTest reported failure or incomplete execution'
    }
    if (-not $result.totals.executed) { $result.failureReason = 'No matching test executed'; return 'BLOCKED' }
    return 'PASS'
}

function Invoke-VoiceWorkerCase($result) {
    $script:stage = 'Python worker prerequisites'
    if (-not $pythonIdentity) { $result.failureReason = 'Python and voice worker package identities were not resolved'; return 'BLOCKED' }
    $cwd = Join-Path $repo 'backend\python_voice'
    $probe = Invoke-Child $python '-B -c "import speech_recognition, pyaudiowpatch, win32pipe, win32file, pywintypes"' 15 $cwd
    if ($probe.Code -ne 0) { $result.failureReason = 'Python worker dependencies could not be imported'; return 'BLOCKED' }
    $script:stage = 'Mocked Python worker tests'
    $run = Invoke-Child $python '-B -m unittest test_google_stt_service' 30 $cwd
    $stderr = $run.Err.Result
    $match = [regex]::Match($stderr, '(?m)^Ran (\d+) tests? in')
    $result.actual = @{ exitCode = $run.Code; count = [int]$match.Groups[1].Value }
    $result.verification = 'Python unittest counter and exit code; capture and recognition are mocked'
    if ($run.Code -ne 0 -or -not $result.actual.count -or $stderr -notmatch '(?m)^OK\s*$') {
        throw 'Python unittest did not report a successful run'
    }
    return 'PASS'
}

function Get-PythonIdentity {
    if (-not $python -or $python -like '*\Microsoft\WindowsApps\*') { return }
    # RECORD describes the installed distribution. Its digest detects replacement or reinstall
    # with different packaged files at the same version without storing any user Python paths.
    $inventory = 'import hashlib, sys; from importlib.metadata import distribution as d; print(sys.version); [print(p.version, hashlib.sha256((p.read_text(''RECORD'') or '''').encode()).hexdigest()) for p in map(d, (''SpeechRecognition'', ''PyAudioWPatch'', ''pywin32''))]'
    try {
        $run = Invoke-Child $python "-B -c `"$inventory`"" 15
        if ($run.Code -eq 0) { Get-Digest "$((Get-FileHash -LiteralPath $python).Hash)|$($run.Out.Result)" }
    }
    catch [TimeoutException] {}
}

function Invoke-Api([string]$route, [string]$token, [string]$command, [int]$timeout) {
    $request = [Net.HttpWebRequest]::Create("http://127.0.0.1:$Port/api/test/$route")
    $request.Proxy = $null
    $request.AllowAutoRedirect = $false
    $request.Timeout = $timeout
    $request.ReadWriteTimeout = $timeout
    if ($token) { $request.Headers['Authorization'] = "Bearer $token" }
    if ($route -eq 'command') {
        $request.Method = 'POST'
        $request.ContentType = 'application/json; charset=utf-8'
        $body = $utf8.GetBytes((@{ command = $command } | ConvertTo-Json -Compress))
        $request.ContentLength = $body.Length
        $stream = $request.GetRequestStream()
        try { $stream.Write($body, 0, $body.Length) } finally { $stream.Dispose() }
    }
    try { $response = $request.GetResponse() }
    catch [Net.WebException] {
        $response = $_.Exception.Response
        if (-not $response) { throw }
    }
    try {
        $reader = New-Object IO.StreamReader($response.GetResponseStream(), $utf8)
        try { return @{ Http = [int]$response.StatusCode; Body = ($reader.ReadToEnd() | ConvertFrom-Json) } }
        finally { $reader.Dispose() }
    }
    finally { $response.Dispose() }
}

function Wait-Health($process, [string]$token) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 30 -and -not $process.HasExited) {
        try {
            $health = Invoke-Api health $token '' 800
            if ($health.Http -eq 200 -and $health.Body.service -eq 'JARVIS Testing API' -and $health.Body.sessionId) {
                return $health
            }
        }
        catch [Net.WebException] {}
        Start-Sleep -Milliseconds 200
    }
    throw 'Authenticated host readiness was not observed within 30 seconds'
}

function Invoke-RuntimeCase($case, $result, [string]$output) {
    $script:stage = 'Desktop prerequisites'
    if (-not [Environment]::UserInteractive -or (Get-Process -Id $PID).SessionId -eq 0) {
        $result.failureReason = 'An interactive Windows desktop session is required'
        return 'BLOCKED'
    }
    $mutex = $null
    if ([Threading.Mutex]::TryOpenExisting('Local\JARVIS.Host.Running', [ref]$mutex)) {
        $mutex.Dispose()
        $result.failureReason = 'An existing JARVIS host holds the single-instance mutex'
        return 'BLOCKED'
    }
    if ($case.Check -eq 'File' -and -not $scratch.StartsWith(
        ([Environment]::GetFolderPath('UserProfile').TrimEnd('\') + '\'), [StringComparison]::OrdinalIgnoreCase)) {
        $result.failureReason = 'Checkout is outside the Windows user profile; its workspace fixture cannot exercise authorized FILE writes'
        return 'BLOCKED'
    }
    $model = 'models\vosk\vosk-model-small-en-us-0.15'
    $localBackend = [IO.Path]::GetFullPath((Join-Path $output '..\..\..\..\..'))
    if ((Test-Path (Join-Path $output 'appsettings.Deployment.json')) -or
        (Test-Path (Join-Path $output $model)) -or
        (Test-Path (Join-Path $output "..\..\..\..\$model")) -or
        ((Test-Path (Join-Path $localBackend 'JARVIS.slnx')) -and (Test-Path (Join-Path $localBackend $model)))) {
        $result.failureReason = 'The build layout contains deployment overrides or a discoverable wake model'
        return 'BLOCKED'
    }
    $prefix = New-Object Net.HttpListener
    $prefix.Prefixes.Add("http://127.0.0.1:$Port/api/test/")
    try { $prefix.Start() }
    catch [Net.HttpListenerException] {
        $result.failureReason = "Loopback prefix unavailable (Windows error $($_.Exception.ErrorCode))"
        return 'BLOCKED'
    }
    finally { $prefix.Close() }

    $bytes = New-Object byte[] 32
    $random = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $random.GetBytes($bytes) } finally { $random.Dispose() }
    $token = [Convert]::ToBase64String($bytes)
    $options = @{
        JARVIS_TEST_HTTP_TOKEN = $token; JARVIS_Testing__HttpApiEnabled = 'true'; JARVIS_Testing__HttpApiPort = "$Port"
        JARVIS_BrowserBridge__Enabled = 'false'; JARVIS_Shell__StartMinimised = 'true'
        JARVIS_Shell__AlwaysOnTop = 'false'
    }
    $exe = Join-Path $output 'JARVIS.Host.exe'
    $script:stage = 'Desktop host startup'
    $hostRun = Start-Owned $exe '--testing --skip-privacy-notice' $scratch $options -Capture
    $process = $hostRun.Process
    $result.process = @{}
    $profile = $null
    try {
        $result.process = @{ pid = $process.Id; startedUtc = $process.StartTime.ToUniversalTime().ToString('o') }
        Write-Checkpoint
        $health = Wait-Health $process $token
        $profiles = @(Get-ChildItem -LiteralPath $scratch -Directory -Filter 'JARVIS-Testing-*')
        if ($profiles.Count -ne 1) { throw 'Host did not create exactly one isolated profile under its assigned TEMP' }
        $profile = $profiles[0].FullName
        Assert-PlainPath $profile
        $db = Join-Path $profile 'jarvis.db'
        if (-not [IO.File]::Exists($db) -or $process.MainModule.FileName -ne $exe -or
            [IO.File]::Exists((Join-Path $profile '.privacy-notice-1'))) {
            throw 'Host image or synthetic SQLite profile could not be verified'
        }

        $script:stage = 'Authenticated command and independent validation'
        if ($case.Check -eq 'Endurance') { return (Invoke-EnduranceCase $process $result $health $token $db) }
        if ($case.Check -eq 'Auth') {
            $anonymous = Invoke-Api health '' '' 1500
            $invalid = Invoke-Api health 'invalid-controller-probe' '' 1500
            $result.actual = @{ authenticated = $health.Http; anonymous = $anonymous.Http; invalid = $invalid.Http }
            if ($anonymous.Http -ne 401 -or $invalid.Http -ne 401) { throw 'Missing or invalid authorization was accepted' }
            $result.verification = 'Independent HTTP probes plus process image and isolated database identity'
            return 'PASS'
        }

        $fixtures = Join-Path $scratch 'fixtures'
        $folder = Join-Path $fixtures 'alpha'
        if ($case.Check -eq 'File') { $null = [IO.Directory]::CreateDirectory($folder) }
        $command = $corpus[$case.Corpus].Replace('<FIXTURES>', $fixtures)
        if ($case.Check -eq 'Memory') {
            $noteSql = "SELECT count(*) FROM memory_records WHERE is_deleted=0 AND record_type='ExplicitPreference' AND provenance_source='user:quick-note'"
            $notesBefore = [JarvisWindowsTestSupport]::ReadCount($db, $noteSql)
        }
        $clockStart = Get-Date
        $reply = Invoke-Api command $token $command 35000
        $clockEnd = Get-Date
        if ($reply.Body.sessionId -ne $health.Body.sessionId -and $reply.Http -ne 408) { throw 'Command used an unexpected API session' }
        $result.actual = @{ http = $reply.Http; outcome = $reply.Body.outcome.kind; correlationId = $reply.Body.correlationId }
        if ($reply.Http -eq 408) { throw (New-Object TimeoutException('Testing API cancelled its command')) }

        $classification = 'PASS'
        $statusCode = 200
        $kind = 'Success'
        switch ($case.Check) {
            'Clock' {
                $readings = @($clockStart, $clockEnd) | ForEach-Object { $_.ToString('h:mm tt', [Globalization.CultureInfo]::InvariantCulture) }
                $match = [regex]::Match([string]$reply.Body.response, '\b\d{1,2}:\d{2} [AP]M\b')
                $verified = $match.Success -and $readings -contains $match.Value
                $result.verification = "Reply minute matched independent Windows clock sample: $verified"
            }
            'File' {
                $path = Join-Path $folder 'note1.txt'
                $verified = [IO.File]::Exists($path) -and [IO.File]::ReadAllText($path) -ceq 'hello batch seven f'
                $result.verification = "Synthetic file exists with exact expected text: $verified"
                if ($verified) { $result.actual.fileSha256 = (Get-FileHash -LiteralPath $path).Hash }
            }
            'Memory' {
                $rows = [JarvisWindowsTestSupport]::ReadCount($db, "$noteSql AND is_encrypted=1")
                $recall = Invoke-Api command $token $corpus[$case.FollowUp] 35000
                $matchesNote = $recall.Http -eq 200 -and $recall.Body.sessionId -eq $health.Body.sessionId -and
                    $recall.Body.response -match '(?i)\bproject color is cobalt\b'
                $verified = $notesBefore -eq 0 -and $rows -eq 1 -and $matchesNote
                $result.verification = "SQLite quick-note rows before: $notesBefore; encrypted rows after: $rows; synthetic value matched recall: $matchesNote"
            }
            { $_ -in 'Reminder', 'Clarify' } {
                $sql = "SELECT count(*) FROM schedules WHERE is_enabled=1 AND next_fire_time IS NOT NULL AND lower(display_name) LIKE '%batch seven f synthetic reminder%'"
                if ($_ -eq 'Clarify') {
                    $classification = 'CORRECT_CLARIFICATION'; $statusCode = 422; $kind = 'Clarify'
                    $sql = 'SELECT count(*) FROM schedules'
                }
                $rows = [JarvisWindowsTestSupport]::ReadCount($db, $sql)
                $verified = $rows -eq [int]($_ -eq 'Reminder')
                $result.verification = "SQLite schedule rows matching validator: $rows"
            }
            'Denial' {
                $classification = 'CORRECT_DENIAL'; $statusCode = 403; $kind = 'Denied'
                $absent = -not (Test-Path -LiteralPath $folder)
                $grants = [JarvisWindowsTestSupport]::ReadCount($db, "SELECT count(*) FROM permission_grants WHERE capability_id='CAP-FILE-005'")
                $verified = $absent -and $grants -eq 0
                $result.verification = "Requested directory absent: $absent; SQLite grants for CreateFolder: $grants"
            }
            'Unsupported' {
                $classification = 'CORRECT_UNSUPPORTED'; $statusCode = 501; $kind = 'Unsupported'
                $correlation = [guid]::Parse($reply.Body.correlationId).ToString()
                $rows = [JarvisWindowsTestSupport]::ReadCount($db, "SELECT count(*) FROM audit_log WHERE correlation_id='$correlation' AND capability_id IS NOT NULL")
                $verified = $rows -eq 0
                $result.verification = "SQLite capability audit rows for turn at readback: $rows"
            }
        }
        if (-not $verified -or $reply.Http -ne $statusCode -or $reply.Body.outcome.kind -ne $kind) {
            if ($reply.Http -eq 206) { $result.failureReason = 'API returned partial success'; return 'PARTIAL' }
            throw 'Structured outcome or independent effect differed from the expectation'
        }
        return $classification
    }
    finally {
        $stop = [Diagnostics.Stopwatch]::StartNew()
        $posted = $false
        try {
            if (-not $process.HasExited) { $result.process.peakWorkingSetBytes = $process.PeakWorkingSet64 }
            while (-not $process.HasExited -and -not $posted -and $stop.ElapsedMilliseconds -lt 3000) {
                $posted = [JarvisWindowsTestSupport]::RequestQuit($process.Id)
                if (-not $posted) { Start-Sleep -Milliseconds 100 }
            }
            $exited = $process.WaitForExit(5000)
            $result.process.shutdown = @{
                quitPosted = $posted; exitedBeforeJobClose = $exited
                cleanMarker = [bool]($profile -and [IO.File]::Exists((Join-Path $profile '.shutdown-clean')))
                exitCode = $(if ($exited) { $process.ExitCode })
            }
            if ($case.Check -eq 'Unsupported' -and $correlation -and $result.process.shutdown.cleanMarker) {
                $rows = [JarvisWindowsTestSupport]::ReadCount($db, "SELECT count(*) FROM audit_log WHERE correlation_id='$correlation' AND capability_id IS NOT NULL")
                $result.verification = "SQLite capability audit rows for turn after clean shutdown: $rows"
                if ($rows) { throw 'Unsupported command left capability audit records' }
            }
        }
        finally {
            $hostRun.Job.Dispose()
            $result.process.shutdownConfirmed = $process.WaitForExit(3000)
            $process.Dispose()
        }
    }
}

function Write-Checkpoint {
    Save-Atomic $manifest ($ledger | ConvertTo-Json -Depth 16)
}

function Write-Summary {
    $snapshot = foreach ($case in $scopeCases) {
        $entry = Get-Current $case
        [pscustomobject]@{
            Id = $case.Id; Evidence = $case.Evidence
            Status = $(if ($entry) { $entry.status } else { 'NOT_RUN' })
            Verification = $(if ($entry) { $entry.verification })
            Reason = $(if ($entry) { $entry.failureReason })
            Totals = $(if ($entry) { $entry.totals })
        }
    }
    $lines = @("# JARVIS testing checkpoint $Checkpoint", '', "- Source commit: $commit", "- Group: $Group", '')
    foreach ($evidence in $snapshot | Group-Object Evidence) {
        $counts = @($evidence.Group | Group-Object Status | ForEach-Object { "$($_.Name)=$($_.Count)" })
        $lines += "- $($evidence.Name): $($counts -join ', ')"
    }
    $lines += ''
    foreach ($row in $snapshot) {
        $detail = @($row.Verification, $row.Reason) | Where-Object { $_ }
        if ($row.Totals) {
            $detail += "TRX total $($row.Totals.total), executed $($row.Totals.executed), passed $($row.Totals.passed), failed $($row.Totals.failed), skipped $($row.Totals.skipped)"
        }
        $lines += "- $($row.Id) | $($row.Status) | $($detail -join '. ')"
    }
    if ($Group -eq 'Regression') {
        $lines += ''
        $lines += 'Release regression counters from current TRX evidence by project:'
        foreach ($field in 'total', 'executed', 'passed', 'failed', 'skipped') {
            $sum = ($snapshot | Where-Object Totals | ForEach-Object { $_.Totals.$field } | Measure-Object -Sum).Sum
            $lines += "- ${field}: $([int]$sum)"
        }
        $lines += "- Projects with current TRX counters: $(@($snapshot | Where-Object Totals).Count)/$($scopeCases.Count)"
    }
    Save-Atomic (Join-Path $state 'summary.md') ($lines -join "`r`n")
}

function Get-Current($case) {
    $entry = $ledger.attempts.PSObject.Properties | Where-Object { $_.Value.id -eq $case.Id } | Select-Object -Last 1
    if (-not $entry) { return }
    $value = $entry.Value
    if ($value.inProgress -or $value.configurationFingerprint -ne $fingerprints[$case.Id]) { return }
    if ($value.build) {
        $digest = Read-Build $value.build.target
        if ($value.build.sha256 -ne $digest) { return }
    }
    return $value
}

Assert-PlainPath $state
$null = [IO.Directory]::CreateDirectory($state)
$lock = $null
Push-Location $repo
try {
    $lock = [IO.File]::Open((Join-Path $root 'controller.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
    $gitRoot = & git rev-parse --show-toplevel
    if ($LASTEXITCODE -ne 0 -or [IO.Path]::GetFullPath($gitRoot) -ne $repo -or -not (Test-Path backend/JARVIS.slnx)) {
        throw 'Expected controller location in the JARVIS Git root.'
    }
    $commit = & git rev-parse --verify HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Cannot establish source commit.' }
    $dotnet = (Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    $sdk = if ($dotnet) { (& $dotnet --version) -join '' } else { 'unavailable' }
    if ($dotnet) { $runtimes = (& $dotnet --list-runtimes) -join "`n" } else { $runtimes = '' }
    $roots = @('backend/src', 'backend/tests', 'backend/resources', 'backend/JARVIS.slnx', 'backend/Directory.Build.props',
        'backend/Directory.Build.targets', 'backend/Directory.Packages.props', 'global.json', 'Directory.Build.props',
        'Directory.Build.targets', 'Directory.Packages.props', 'NuGet.Config', 'backend/NuGet.Config')
    $source = Get-SourceDigest
    $machine = "$([Environment]::OSVersion.Version)|$env:PROCESSOR_ARCHITECTURE|$env:COMPUTERNAME|$sdk|$dotnet|$runtimes|$([TimeZoneInfo]::Local.Id)|$([Globalization.CultureInfo]::CurrentCulture.Name)"
    $buildKey = Get-Digest "$source|$machine|Release|JarvisProductionPackage=false"
    $buildRoot = Join-Path $root "build\$buildKey"
    Assert-PlainPath $buildRoot
    $null = [IO.Directory]::CreateDirectory($buildRoot)
    $buildChecks = @{}
    $python = (Get-Command python -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    if (-not ('JarvisWindowsTestSupport' -as [type])) { Add-Type -Path (Join-Path $PSScriptRoot 'WindowsTestSupport.cs') }
    $catalog = Import-PowerShellDataFile (Join-Path $PSScriptRoot 'Cases.psd1')
    $corpus = @{}
    $samples = Join-Path $PSScriptRoot 'SampleCommands.csv'
    foreach ($row in Import-Csv -LiteralPath $samples -Encoding UTF8) {
        if ($row.Label) { $corpus[$row.Label] = $row.Command }
    }
    $cases = @(foreach ($case in $catalog.Runtime) {
        $case.Kind = 'Runtime'
        $case.Evidence = if ($case.Corpus) { 'Actual desktop-host runtime / deterministic command' } else { 'Actual desktop-host runtime' }
        $case.Prerequisite = 'Windows desktop session, .NET 10 SDK, exclusive JARVIS mutex and allowed loopback prefix'
        foreach ($label in @($case.Corpus, $case.FollowUp) | Where-Object { $_ }) {
            if (-not $corpus.ContainsKey($label)) { throw "Missing corpus label $label" }
        }
        $case
    })
    $cases += @(foreach ($case in $catalog.DotNet) {
        $case.Kind = 'DotNet'; $case.Prerequisite = '.NET 10 SDK, package restore and Windows Desktop Runtime'; $case
    })
    $catalog.Python.Kind = 'Python'
    $cases += $catalog.Python
    $cases += @(foreach ($case in $catalog.Gates) {
        $case.Kind = 'Gate'; $case.Expected = 'Run only when prerequisite and safe execution path are available'; $case
    })
    $cases += @(foreach ($project in ([xml](Get-Content backend/JARVIS.slnx -Raw)).SelectNodes('//Project')) {
        if ($project.Path -match '^tests/JARVIS\.(.+)\.Tests/') {
            @{ Id = "regression.$($Matches[1])"; Group = 'Regression'; Kind = 'DotNet'; Project = $Matches[1]
                Evidence = 'Release regression project (mixed tests)'; Prerequisite = '.NET 10 SDK and existing Release test prerequisites' }
        }
    })
    $cases += @(foreach ($name in 'sentinel', 'fault', 'tail') {
        @{ Id = "validation.$name"; Group = 'Validation'; Kind = 'Validation'; Evidence = 'Synthetic controller validation'
            Expected = 'Durable result after a bounded synthetic child'; Prerequisite = 'Windows PowerShell' }
    })
    if (Test-Path -LiteralPath $manifest) {
        $ledger = Get-Content -LiteralPath $manifest -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($ledger.version -ne 1 -or -not $ledger.attempts) { throw 'Unknown or invalid checkpoint format.' }
    }
    else {
        $ledger = [pscustomobject]@{ version = 1; group = $null; attempts = [pscustomobject]@{} }
    }
    if (-not $Group) { $Group = if ($Mode -eq 'Run' -or -not $ledger.group) { 'Smoke' } else { $ledger.group } }
    if (-not $Id) { $ledger.group = $Group }
    $scopeCases = @($cases | Where-Object {
        if ($Id) { $_.Id -eq $Id }
        elseif ($Group -eq 'All') { $_.Group -notin 'Regression', 'Corpus', 'Validation', 'Endurance' }
        else { $_.Group -eq $Group -or ($_.Group -eq 'Smoke' -and $_.Id -like "$Group.*") }
    })
    if (-not $scopeCases.Count) { throw 'No matching test identifier or group.' }
    if ($Mode -eq 'List') {
        $scopeCases | ForEach-Object { "{0,-36} {1,-14} {2}" -f $_.Id, $_.Group, $_.Evidence }
        return
    }
    $toolIdentity = Get-TreeDigest $PSScriptRoot
    $fingerprints = @{}
    foreach ($case in $scopeCases) {
        $labels = if ($case.Check -eq 'Endurance') { 'time_en', 'time_hi', 'time_hinglish', 'remember_fact', 'recall_fact' }
            else { @($case.Corpus, $case.FollowUp) }
        $command = @($labels | Where-Object { $_ } | ForEach-Object { $corpus[$_] }) -join '|'
        $context = switch ($case.Kind) {
            'Runtime' { "$Port|$repo|$([Environment]::GetFolderPath('UserProfile'))" }
            'Validation' { "$ValidationRevision" }
            'Python' {
                $pythonIdentity = Get-PythonIdentity
                "$python|$pythonIdentity|$(Get-TreeDigest (Join-Path $repo 'backend\python_voice'))"
            }
        }
        $definition = @($case.Keys | Sort-Object | ForEach-Object { "$_=$($case[$_])" }) -join '|'
        $fingerprints[$case.Id] = Get-Digest "$buildKey|$toolIdentity|$definition|$command|$context"
    }
    foreach ($entry in $ledger.attempts.PSObject.Properties) {
        if ($entry.Value.inProgress) {
            $entry.Value.inProgress = $false
            $entry.Value.failureReason = 'Interrupted before terminal checkpoint'
            $entry.Value.cleanup = Clear-Scratch $entry.Name
        }
    }
    Write-Checkpoint
    # Freeze the selection before running. A controlled failure never changes the remaining queue.
    $selected = @(foreach ($case in $scopeCases) {
        $previous = Get-Current $case
        if ($Mode -eq 'FailedOnly') {
            if ($previous.status -in 'FAIL', 'PARTIAL') { $case }
        }
        elseif ($Force -or $previous.status -notin 'PASS', 'CORRECT_DENIAL', 'CORRECT_CLARIFICATION', 'CORRECT_UNSUPPORTED') {
            $case
        }
    })
    $exitCode = 0
    foreach ($case in $selected) {
        $attempt = [guid]::NewGuid().ToString('N')
        $scratch = Join-Path $state "scratch\$attempt"
        $result = Get-Result $case $attempt
        Add-Member -InputObject $ledger.attempts -NotePropertyName $attempt -NotePropertyValue $result
        Write-Checkpoint
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $stage = 'Prerequisites'
        try {
            $null = [IO.Directory]::CreateDirectory($scratch)
            [IO.File]::WriteAllText((Join-Path $scratch '.controller-owned'), $attempt, $utf8)
            if ($case.Kind -eq 'Gate') {
                $result.failureReason = $case.Prerequisite
                $result.status = 'BLOCKED'
            }
            elseif ($case.Kind -eq 'Python') {
                $result.status = Invoke-VoiceWorkerCase $result
            }
            elseif ($case.Kind -eq 'Validation') {
                $stage = 'Synthetic child'
                $program = Join-Path $PSHOME 'powershell.exe'
                $command = 'exit 0'
                $seconds = 10
                $tracked = $null
                if ($case.Id -eq 'validation.fault' -and $ValidationFault -in 'Timeout', 'Hold') {
                    $command = 'Start-Sleep -Seconds 40'
                    $seconds = if ($ValidationFault -eq 'Timeout') { 1 } else { 45 }
                    $tracked = $result
                }
                elseif ($case.Id -eq 'validation.fault' -and $ValidationFault -eq 'Failure') {
                    $command = 'exit 17'
                }
                $run = Invoke-Child $program "-NoProfile -Command `"$command`"" $seconds $scratch $tracked
                $result.actual = @{ exitCode = $run.Code }
                if ($run.Code -ne 0) { throw 'Synthetic child returned a controlled failure' }
                $result.verification = 'Synthetic child exited zero and case reached terminal checkpoint'
                $result.status = 'PASS'
            }
            elseif ($sdk -notmatch '^10\.') {
                $result.failureReason = 'A .NET 10 SDK was not resolved'
                $result.status = 'BLOCKED'
            }
            else {
                $output = Confirm-Build $case $result
                $result.status = if ($case.Kind -eq 'Runtime') { Invoke-RuntimeCase $case $result $output }
                    else { Invoke-DotNetCase $case $result $output }
                if ($result.process -and
                    (-not $result.process.shutdownConfirmed -or -not $result.process.shutdown.cleanMarker -or $result.process.shutdown.exitCode -ne 0)) {
                    $result.status = 'FAIL'
                    $result.failureReason = 'Graceful desktop-host shutdown was not independently verified'
                }
                if ((Get-SourceDigest) -ne $source) {
                    $result.status = 'NOT_RUN'
                    $result.failureReason = 'Source changed during this invocation; effects require a fresh run'
                }
            }
        }
        catch {
            $result.status = 'FAIL'
            # Record controller-authored messages and exception types. API/build output may contain local paths.
            $reason = if ($_.Exception -is [TimeoutException]) { $_.Exception.Message }
                elseif ($_.FullyQualifiedErrorId -eq $_.Exception.Message) { $_.Exception.Message }
                else { $_.Exception.GetType().Name }
            $result.failureReason = "$stage | $reason"
        }
        finally {
            $result.durationMs = $timer.ElapsedMilliseconds
            $result.inProgress = $false
            $result.cleanup = Clear-Scratch $attempt
            Write-Checkpoint
        }
        if ($result.status -in 'FAIL', 'PARTIAL') { $exitCode = 1 }
        Write-Host "$($case.Id) $($result.status) ($($result.durationMs) ms)"
    }
    Write-Summary
    Write-Host "Selected $($selected.Count) of $($scopeCases.Count). Evidence: $manifest"
}
finally {
    if ($lock) { $lock.Dispose() }
    Pop-Location
}
exit $exitCode
