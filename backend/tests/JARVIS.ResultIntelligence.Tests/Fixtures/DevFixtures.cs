using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.ResultIntelligence.Context;
using JARVIS.ResultIntelligence.Grounded;
using JARVIS.ResultIntelligence.Reasoning;

namespace JARVIS.ResultIntelligence.Tests.Fixtures;

// DEV fixtures only; shapes mirror the actual read-only handler payloads at baseline d95f83c.
public sealed record CpuPayload(double cpuUsagePercent);
public sealed record MemoryPayload(long ramUsedMb, long ramTotalMb);
public sealed record BatteryPayload(bool isPresent, int chargePercent, bool isCharging, bool isOnAcPower);
public sealed record DrivePayload(string Name, double TotalGb, double FreeGb, double UsedPercent);
public sealed record DiskPayload(IReadOnlyList<DrivePayload> drives);
public sealed record ProcessPayload(int Pid, string Name, double MemoryMb, double CpuTimeSeconds);
public sealed record ProcessesPayload(IReadOnlyList<ProcessPayload> processes, int limit);
public sealed record FilePayload(string path, bool truncated, string text);
public sealed record HealthPayload(
    DateTimeOffset CapturedAt,
    long UptimeSeconds,
    double CpuUsagePercent,
    long RamUsedMb,
    long RamTotalMb,
    IReadOnlyList<DrivePayload> Drives,
    BatteryPayload? Battery);

public sealed class FakeTimeProvider : TimeProvider
{
    public DateTimeOffset Now { get; set; }
    public FakeTimeProvider(DateTimeOffset now) => Now = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

public sealed class CapturingGenerate : IGenerate
{
    private readonly Func<GenerationRequest, CancellationToken, IAsyncEnumerable<GenerationFragment>> _handler;
    public List<GenerationRequest> Requests { get; } = [];
    public int Invocations { get; private set; }

    public CapturingGenerate(Func<GenerationRequest, CancellationToken, IAsyncEnumerable<GenerationFragment>> handler) => _handler = handler;

    public IAsyncEnumerable<GenerationFragment> GenerateStreamAsync(GenerationRequest request, CancellationToken cancellationToken = default)
    {
        Invocations++;
        Requests.Add(request);
        return _handler(request, cancellationToken);
    }

    public static CapturingGenerate Returning(string text, string provider = "fake-provider", int tokens = 42) =>
        new((_, _) => Emit(text, provider, tokens, null));

    public static CapturingGenerate ReturningError(AIGatewayError error) =>
        new((_, _) => Emit(string.Empty, "none", 0, error));

    public static CapturingGenerate Throwing() =>
        new((_, _) => ThrowAsync());

    public static CapturingGenerate Hanging() =>
        new((_, ct) => HangAsync(ct));

    public static CapturingGenerate Delayed(TimeSpan delay, string text) =>
        new((_, ct) => DelayThenEmitAsync(delay, text, ct));

    public static CapturingGenerate Chunked(params string[] chunks) =>
        new((_, _) => EmitChunks(chunks));

    private static async IAsyncEnumerable<GenerationFragment> Emit(string text, string provider, int tokens, AIGatewayError? error)
    {
        await Task.Yield();
        yield return new GenerationFragment
        {
            Kind = GenerationFragmentKind.FinalResult,
            FinalResult = new GenerationResult
            {
                FullText = text,
                ProviderUsed = provider,
                TotalTokensConsumed = tokens,
                Error = error,
            },
        };
    }

    private static async IAsyncEnumerable<GenerationFragment> EmitChunks(string[] chunks)
    {
        foreach (var chunk in chunks)
        {
            await Task.Yield();
            yield return new GenerationFragment { Kind = GenerationFragmentKind.TextChunk, TextChunk = chunk };
        }
        yield return new GenerationFragment
        {
            Kind = GenerationFragmentKind.FinalResult,
            FinalResult = new GenerationResult
            {
                FullText = string.Concat(chunks),
                ProviderUsed = "chunked-fake",
                TotalTokensConsumed = 10,
            },
        };
    }

    private static async IAsyncEnumerable<GenerationFragment> ThrowAsync()
    {
        await Task.Yield();
        throw new InvalidOperationException("simulated provider failure");
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private static async IAsyncEnumerable<GenerationFragment> HangAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        yield break;
    }

    private static async IAsyncEnumerable<GenerationFragment> DelayThenEmitAsync(TimeSpan delay, string text, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Delay(delay, ct);
        yield return new GenerationFragment
        {
            Kind = GenerationFragmentKind.FinalResult,
            FinalResult = new GenerationResult { FullText = text, ProviderUsed = "slow-fake", TotalTokensConsumed = 5 },
        };
    }
}

public static class DevFixtures
{
    public static readonly DateTimeOffset BaseTime = new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);

    public static StepExecutionResult Step(
        CapabilityId capability,
        object? payload = null,
        int index = 0,
        DateTimeOffset? at = null,
        StepExecutionStatus status = StepExecutionStatus.Completed,
        CapabilityResult? result = null,
        StepVerificationStatus verification = StepVerificationStatus.HandlerReported,
        string? error = null,
        IReadOnlyDictionary<string, object>? resolvedArgs = null)
    {
        var completed = at ?? BaseTime;
        var capabilityResult = result ?? (status == StepExecutionStatus.Completed
            ? CapabilityResult.Success(payload)
            : CapabilityResult.Failure(CapabilityFailureCause.Unknown, error ?? "simulated failure"));
        return new StepExecutionResult
        {
            StepIndex = index,
            StepId = $"step-{index}",
            CapabilityId = capability,
            Status = status,
            CapabilityResult = capabilityResult,
            VerificationStatus = verification,
            ErrorMessage = error,
            StartedAt = completed.AddSeconds(-1),
            CompletedAt = completed,
            Duration = TimeSpan.FromSeconds(1),
            ResolvedArguments = resolvedArgs,
        };
    }

    public static StepExecutionResult Cpu(double usage = 45.0, int index = 0, DateTimeOffset? at = null) =>
        Step(CapabilityId.GetCpuInfo, new CpuPayload(usage), index, at);

    public static StepExecutionResult Memory(long usedMb = 6800, long totalMb = 8192, int index = 1, DateTimeOffset? at = null) =>
        Step(CapabilityId.GetMemoryInfo, new MemoryPayload(usedMb, totalMb), index, at);

    public static StepExecutionResult Battery(int percent = 18, bool charging = false, bool ac = false, int index = 2, DateTimeOffset? at = null) =>
        Step(CapabilityId.GetBatteryInfo, new BatteryPayload(true, percent, charging, ac), index, at);

    public static StepExecutionResult Disks(int index = 3, DateTimeOffset? at = null, params (string Name, double Total, double Free, double UsedPct)[] drives)
    {
        if (drives.Length == 0)
            drives = [("C:\\", 500, 120.5, 75.9), ("D:\\", 1000, 310.2, 69.0)];
        var rows = drives.Select(d => new DrivePayload(d.Name, d.Total, d.Free, d.UsedPct)).ToList();
        return Step(CapabilityId.GetDiskInfo, new DiskPayload(rows), index, at);
    }

    public static StepExecutionResult Processes(int index = 4, DateTimeOffset? at = null, params (int Pid, string Name, double MemoryMb)[] processes)
    {
        if (processes.Length == 0)
            processes = [(100, "chrome", 1450.5), (200, "code", 820.0), (300, "notepad", 45.2)];
        var rows = processes.Select(p => new ProcessPayload(p.Pid, p.Name, p.MemoryMb, 12.3)).ToList();
        return Step(CapabilityId.ListProcesses, new ProcessesPayload(rows, 100), index, at);
    }

    public static StepExecutionResult Health(int index = 5, DateTimeOffset? at = null)
    {
        var stamp = at ?? BaseTime;
        return Step(CapabilityId.GetSystemHealthReport, new HealthPayload(
            stamp,
            3600,
            33.3,
            6800,
            8192,
            [new DrivePayload("C:\\", 500, 120.5, 75.9)],
            new BatteryPayload(true, 18, false, false)), index, stamp);
    }

    public static StepExecutionResult FileContent(string text = "private secret file body", int index = 6, DateTimeOffset? at = null) =>
        Step(CapabilityId.ReadFileContent, new FilePayload("C:\\Users\\someone\\secret.txt", false, text), index, at);

    public static ReasoningRequirement Read(string id, CapabilityId capability) =>
        new(id, ReasoningRequirementKind.InformationRead, [], id, capability);

    public static ReasoningRequirement Response(string id, ReasoningRequirementKind kind, params string[] inputs) =>
        new(id, kind, inputs, $"{kind} requirement");

    public static ResultReasoningRequest Request(
        IReadOnlyList<StepExecutionResult> steps,
        IReadOnlyList<ReasoningRequirement> requirements,
        Guid? sessionId = null,
        string text = "dev request",
        TaskPlanningBudget? budget = null,
        bool requiresCurrent = false) => new()
        {
            SessionId = sessionId ?? Guid.Empty,
            CorrelationId = CorrelationId.New(),
            UserRequestText = text,
            StepResults = steps,
            Requirements = requirements,
            PlanningBudget = budget,
            RequestsCurrentMeasurement = requiresCurrent,
        };

    public static ResultReasoner Reasoner(
        IGenerate? generate = null,
        FakeTimeProvider? time = null,
        ResultReasoningOptions? options = null,
        RecentResultStore? recent = null)
    {
        var clock = time ?? new FakeTimeProvider(BaseTime);
        return new ResultReasoner(generate, options ?? new ResultReasoningOptions(), recent, clock);
    }
}
