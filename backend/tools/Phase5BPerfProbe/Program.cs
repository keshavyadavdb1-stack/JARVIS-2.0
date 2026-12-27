using System.Diagnostics;
using System.Globalization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.ResultIntelligence;
using JARVIS.ResultIntelligence.Context;
using JARVIS.ResultIntelligence.Grounded;
using JARVIS.ResultIntelligence.Reasoning;
using JARVIS.ResultIntelligence.Synthesis;

// Phase 5B performance probe: measures local latency, allocations, prompt size, fallback latency,
// and bounded snapshot memory. Online-only architecture; no local model, no network calls.
var now = new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);
var clock = new FixedTime(now);
var options = new ResultReasoningOptions();
var policy = ResultGroundingPolicy.Default;
var grounder = new ResultGrounder(policy, options, clock);
var evaluator = new LocalResultEvaluator(options);

StepExecutionResult Step(CapabilityId cap, object payload, int index) => new()
{
    StepIndex = index,
    StepId = $"s{index}",
    CapabilityId = cap,
    Status = StepExecutionStatus.Completed,
    CapabilityResult = CapabilityResult.Success(payload),
    VerificationStatus = StepVerificationStatus.HandlerReported,
    StartedAt = now.AddSeconds(-1),
    CompletedAt = now,
    Duration = TimeSpan.FromSeconds(1),
};

var cpuStep = Step(CapabilityId.GetCpuInfo, new { cpuUsagePercent = 45.0 }, 0);
var memStep = Step(CapabilityId.GetMemoryInfo, new { ramUsedMb = 6800L, ramTotalMb = 8192L }, 1);
var diskStep = Step(CapabilityId.GetDiskInfo, new
{
    drives = new[]
    {
        new { Name = "C:\\", TotalGb = 500.0, FreeGb = 120.5, UsedPercent = 75.9 },
        new { Name = "D:\\", TotalGb = 1000.0, FreeGb = 310.2, UsedPercent = 69.0 },
        new { Name = "E:\\", TotalGb = 200.0, FreeGb = 50.0, UsedPercent = 75.0 },
    }
}, 2);
var procStep = Step(CapabilityId.ListProcesses, new
{
    processes = Enumerable.Range(0, 25).Select(i => new { Pid = i, Name = $"proc{i}", MemoryMb = 100.0 + i, CpuTimeSeconds = 1.5 }).ToArray(),
    limit = 25,
}, 3);
var batteryStep = Step(CapabilityId.GetBatteryInfo, new { isPresent = true, chargePercent = 18, isCharging = false, isOnAcPower = false }, 4);

var cpu = grounder.Ground(cpuStep, now);
var mem = grounder.Ground(memStep, now);
var disk = grounder.Ground(diskStep, now);
var proc = grounder.Ground(procStep, now);
var battery = grounder.Ground(batteryStep, now);
var cpuMetric = ResultFactBuilder.ToMetric(cpu, policy)!;
var memMetric = ResultFactBuilder.ToMetric(mem, policy)!;
var rankEntries = new List<RankingEntryInput>
{
    new("C:\\", 120.5, "GB", MeasurementDimension.Size, "CAP-SYS-014"),
    new("D:\\", 310.2, "GB", MeasurementDimension.Size, "CAP-SYS-014"),
    new("E:\\", 50.0, "GB", MeasurementDimension.Size, "CAP-SYS-014"),
};

Console.WriteLine("| Measurement | Iterations | Total ms | Avg us | Allocated bytes/op |");
Console.WriteLine("|---|---:|---:|---:|---:|");
Measure("Ground CPU result", 5000, () => grounder.Ground(cpuStep, now));
Measure("Compare CPU vs RAM", 20000, () => evaluator.Compare(cpuMetric, memMetric));
Measure("Rank 3 drives", 20000, () => evaluator.Rank(rankEntries, "free storage"));
Measure("Filter 3 drives", 20000, () => evaluator.Filter(rankEntries, FilterOperator.GreaterOrEqual, 100));
Measure("Ground 5 results", 5000, () => grounder.GroundAll(new[] { cpuStep, memStep, diskStep, procStep, batteryStep }, now));

var localReasoner = new ResultReasoner(null, options, null, clock, policy);
var comparisonRequest = new ResultReasoningRequest
{
    CorrelationId = CorrelationId.New(),
    UserRequestText = "Tell me which is higher right now, CPU usage or RAM usage.",
    StepResults = [cpuStep, memStep],
    Requirements =
    [
        new("R0", ReasoningRequirementKind.InformationRead, [], "cpu", CapabilityId.GetCpuInfo),
        new("R1", ReasoningRequirementKind.InformationRead, [], "ram", CapabilityId.GetMemoryInfo),
        new("R2", ReasoningRequirementKind.Comparison, ["R0", "R1"], "which is higher"),
    ],
};
MeasureAsync("ReasonAsync comparison (local, no provider)", 500, () => localReasoner.ReasonAsync(comparisonRequest));

var rankingReasoner = new ResultReasoner(null, options, null, clock, policy);
var rankingRequest = new ResultReasoningRequest
{
    CorrelationId = CorrelationId.New(),
    UserRequestText = "Which drive has the most free storage?",
    StepResults = [diskStep],
    Requirements =
    [
        new("R0", ReasoningRequirementKind.InformationRead, [], "disks", CapabilityId.GetDiskInfo),
        new("R1", ReasoningRequirementKind.Ranking, ["R0"], "most free"),
    ],
};
MeasureAsync("ReasonAsync ranking (local, no provider)", 500, () => rankingReasoner.ReasonAsync(rankingRequest));

var batteryRequest = new ResultReasoningRequest
{
    CorrelationId = CorrelationId.New(),
    UserRequestText = "Check my battery and tell me whether I should charge it now.",
    StepResults = [batteryStep],
    Requirements =
    [
        new("R0", ReasoningRequirementKind.InformationRead, [], "battery", CapabilityId.GetBatteryInfo),
        new("R1", ReasoningRequirementKind.Assessment, ["R0"], "whether to charge"),
    ],
};
var fallbackReasoner = new ResultReasoner(null, options, null, clock, policy);
MeasureAsync("ReasonAsync assessment, provider unavailable fallback", 500, () => fallbackReasoner.ReasonAsync(batteryRequest));

var blockingProvider = new ThrowingGenerate();
var throwingReasoner = new ResultReasoner(blockingProvider, options, null, clock, policy);
MeasureAsync("ReasonAsync assessment, provider throws fallback", 500, () => throwingReasoner.ReasonAsync(batteryRequest));
Console.WriteLine($"Provider invocations during throwing fallback benchmark: {blockingProvider.Invocations}");

var promptBuilder = new SynthesisPromptBuilder(options);
var health = grounder.Ground(Step(CapabilityId.GetSystemHealthReport, new
{
    CapturedAt = now,
    UptimeSeconds = 3600L,
    CpuUsagePercent = 33.3,
    RamUsedMb = 6800L,
    RamTotalMb = 8192L,
    Drives = new[] { new { Name = "C:\\", TotalGb = 500.0, FreeGb = 120.5, UsedPercent = 75.9 } },
    Battery = new { isPresent = true, chargePercent = 18, isCharging = false, isOnAcPower = false },
}, 5), now);
var prompt = promptBuilder.Build(new SynthesisPromptInput
{
    UserRequestText = "Check my battery and assess whether it is sufficient for multitasking.",
    GroundedResults = [cpu, mem, disk, battery, health],
    Facts = ResultFactBuilder.BuildMeasurementFacts([cpu, mem, disk, battery, health], policy),
});
Console.WriteLine();
Console.WriteLine($"Prompt chars: {prompt.Text.Length}");
Console.WriteLine($"Prompt estimated input tokens (chars/4): {prompt.EstimatedInputTokens}");
Console.WriteLine($"Prompt max sensitivity: {prompt.MaxSensitivity}");
Console.WriteLine($"Prompt included capabilities: {string.Join(",", prompt.IncludedCapabilities)}");

var storeOptions = new ResultReasoningOptions();
var store = new RecentResultStore(storeOptions, clock);
var session = Guid.NewGuid();
for (var i = 0; i < 8; i++)
{
    store.Store(store.CreateSnapshot(session, [cpu, mem, disk, proc], [], new string('x', 400), now), now);
}
Console.WriteLine($"Snapshot store bounded: sessions={store.SessionCount} snapshots={store.SnapshotCount} estimatedBytes={store.EstimatedBytes} (cap per session={storeOptions.MaxSnapshotsPerSession})");

// Repeated reasoning performance: 100 turns, same session, verify bounded snapshot count.
var repeatedReasoner = new ResultReasoner(null, options, null, clock, policy);
var repeatedSession = Guid.NewGuid();
var repeatedRequest = comparisonRequest with { SessionId = repeatedSession };
var swRepeated = Stopwatch.StartNew();
for (var i = 0; i < 100; i++)
    await repeatedReasoner.ReasonAsync(repeatedRequest);
swRepeated.Stop();
Console.WriteLine($"Repeated 100 local reasoning turns: {swRepeated.Elapsed.TotalMilliseconds:F2} ms total ({swRepeated.Elapsed.TotalMilliseconds / 100:F3} ms/turn), snapshots={repeatedReasoner.RecentResults.SnapshotCount}, bytes={repeatedReasoner.RecentResults.EstimatedBytes}");
Console.WriteLine($"Process working set: {Environment.WorkingSet / (1024 * 1024)} MB; GC heap: {GC.GetTotalMemory(false) / 1024} KB");

static void Measure(string name, int iterations, Action action)
{
    for (var i = 0; i < Math.Min(100, iterations); i++) action();
    var before = GC.GetAllocatedBytesForCurrentThread();
    var sw = Stopwatch.StartNew();
    for (var i = 0; i < iterations; i++) action();
    sw.Stop();
    var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    Console.WriteLine(FormattableString.Invariant($"| {name} | {iterations} | {sw.Elapsed.TotalMilliseconds:F2} | {sw.Elapsed.TotalMilliseconds * 1000 / iterations:F1} | {allocated / iterations} |"));
}

static void MeasureAsync(string name, int iterations, Func<Task> action)
{
    for (var i = 0; i < Math.Min(50, iterations); i++) action().GetAwaiter().GetResult();
    var before = GC.GetAllocatedBytesForCurrentThread();
    var sw = Stopwatch.StartNew();
    for (var i = 0; i < iterations; i++) action().GetAwaiter().GetResult();
    sw.Stop();
    var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    Console.WriteLine(FormattableString.Invariant($"| {name} | {iterations} | {sw.Elapsed.TotalMilliseconds:F2} | {sw.Elapsed.TotalMilliseconds * 1000 / iterations:F1} | {allocated / iterations} |"));
}

sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

sealed class ThrowingGenerate : IGenerate
{
    public int Invocations { get; private set; }
    public async IAsyncEnumerable<GenerationFragment> GenerateStreamAsync(GenerationRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        Invocations++;
        await Task.Yield();
        yield return new GenerationFragment
        {
            Kind = GenerationFragmentKind.FinalResult,
            FinalResult = new GenerationResult { FullText = string.Empty, ProviderUsed = "none", TotalTokensConsumed = 0, Error = AIGatewayError.AllProvidersUnavailable },
        };
    }
}
