using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.OrchestrationKernel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace JARVIS.OrchestrationKernel.Tests;

public sealed class FilePlanPersistencePrivacyTests : IDisposable
{
    private static class Sentinels
    {
        public const string Credential = "sk-SECRET-API-KEY-9f3a7c";
        public const string FileContent = "SYNTHETIC_FILE_CONTENT_TOKEN_7d1e";
        public const string Memory = "MEMORY_PRIVATE_SUBJECT_4c2b";
        public const string Path = @"C:\Users\SyntheticUser\Private\health-report.txt";
        public const string Reminder = "REMINDER_SUBJECT_TAKE_MEDICATION_88aa";
        public const string Request = "ORIGINAL_REQUEST_SENSITIVE_TEXT_2b19";
        public const string Goal = "PLAN_GOAL_SENSITIVE_TEXT_44dd";
        public const string ResolvedArgument = "RESOLVED_ARG_SENTINEL_5e77";
        public const string Webpage = "UNTRUSTED_WEBPAGE_SENTINEL_0f31";
        public const string ProviderOutput = "PROVIDER_GENERATED_OUTPUT_SENTINEL_a6c4";
        public const string Error = "FREETEXT_EXCEPTION_SENTINEL_c9d0";
        public const string StepDescription = "STEP_DESCRIPTION_SENTINEL_11aa";
        public const string OutputDescription = "OUTPUT_DESCRIPTION_SENTINEL_33cc";
        public const string TransformDirectory = "TRANSFORM_DIR_SENTINEL_22bb";

        public static readonly string[] All =
        [
            Credential, FileContent, Memory, Path, Reminder, Request, Goal,
            ResolvedArgument, Webpage, ProviderOutput, Error, StepDescription,
            OutputDescription, TransformDirectory
        ];
    }

    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "jarvis-plan-privacy-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _output;

    public FilePlanPersistencePrivacyTests(ITestOutputHelper output) => _output = output;

    private string PlansDir => Path.Combine(_root, "Plans");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
            // Disposable test directory cleanup only.
        }
    }

    private FilePlanPersistence CreatePersistence(
        ILogger<FilePlanPersistence>? logger = null, int? retentionDays = null, int? maxFiles = null)
    {
        var settings = new Dictionary<string, string?> { ["JARVIS:PlanDirectory"] = PlansDir };
        if (retentionDays is not null)
            settings["JARVIS:PlanRetentionDays"] = retentionDays.Value.ToString(CultureInfo.InvariantCulture);
        if (maxFiles is not null)
            settings["JARVIS:PlanMaxFiles"] = maxFiles.Value.ToString(CultureInfo.InvariantCulture);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new FilePlanPersistence(logger ?? NullLogger<FilePlanPersistence>.Instance, configuration);
    }

    private static ExecutionPlan SensitivePlan(string planId = "plan-sensitive-1") => new()
    {
        PlanId = planId,
        OriginalRequest = $"{Sentinels.Request} {Sentinels.Credential}",
        Goal = Sentinels.Goal,
        Version = 1,
        Steps =
        [
            new ExecutionStep
            {
                StepIndex = 0,
                StepId = "read-step",
                CapabilityId = CapabilityId.ReadFileContent,
                Arguments = new Dictionary<string, object>
                {
                    ["path"] = Sentinels.Path,
                    ["apiKey"] = Sentinels.Credential,
                    ["reminder"] = Sentinels.Reminder
                },
                DeclaredRiskTier = RiskTier.Low,
                IdempotencyClass = IdempotencyClass.Idempotent,
                Timeout = TimeSpan.FromSeconds(15),
                IdempotencyKey = "idem-0",
                Description = Sentinels.StepDescription,
                DependsOnOutputsFrom = [],
                ProducesOutputs =
                [
                    new OutputReference
                    {
                        Name = "text",
                        Type = "string",
                        Description = Sentinels.OutputDescription
                    }
                ],
                InputBindings =
                [
                    new StepInputBinding("source", "step-0", "path")
                    {
                        Transform = new StepBindingTransform(StepBindingTransformKind.ComposeFilePath)
                        {
                            Directory = Sentinels.TransformDirectory
                        }
                    }
                ],
                FailurePolicy = StepFailurePolicy.ContinueOnFailure
            },
            new ExecutionStep
            {
                StepIndex = 1,
                StepId = "note-step",
                CapabilityId = CapabilityId.CreateQuickNote,
                Arguments = new Dictionary<string, object> { ["text"] = Sentinels.Memory },
                DeclaredRiskTier = RiskTier.Low,
                IdempotencyClass = IdempotencyClass.NonIdempotent,
                Timeout = TimeSpan.FromSeconds(10),
                IdempotencyKey = "idem-1",
                Description = Sentinels.StepDescription,
                DependsOnOutputsFrom = ["read-step"],
                ProducesOutputs = [],
                FailurePolicy = StepFailurePolicy.StopOnFailure
            }
        ],
        MaxStepBudget = 5,
        TimeBudget = TimeSpan.FromSeconds(30),
        MaxRiskTier = RiskTier.Medium,
        RequiresConfirmation = true,
        IsAiGenerated = true,
        CreatedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero)
    };

    private static StepExecutionResult SensitiveSuccessResult(int stepIndex = 0) => new()
    {
        StepIndex = stepIndex,
        StepId = "read-step",
        CapabilityId = CapabilityId.ReadFileContent,
        Status = StepExecutionStatus.Completed,
        CapabilityResult = CapabilityResult.Success(new
        {
            path = Sentinels.Path,
            text = Sentinels.FileContent,
            reminder = Sentinels.Reminder,
            webpage = Sentinels.Webpage,
            provider = Sentinels.ProviderOutput,
            credential = Sentinels.Credential
        }, TimeSpan.FromMilliseconds(42)),
        VerificationStatus = StepVerificationStatus.HandlerReported,
        Duration = TimeSpan.FromMilliseconds(55),
        StartedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 6, TimeSpan.Zero),
        CompletedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 6, TimeSpan.Zero) + TimeSpan.FromMilliseconds(55),
        ResolvedArguments = new Dictionary<string, object>
        {
            ["path"] = Sentinels.ResolvedArgument,
            ["text"] = Sentinels.Memory
        },
        Iterations =
        [
            new StepExecutionResult
            {
                StepIndex = stepIndex,
                CapabilityId = CapabilityId.ReadFileContent,
                Status = StepExecutionStatus.Completed,
                CapabilityResult = CapabilityResult.Success(new { text = Sentinels.FileContent }),
                ErrorMessage = Sentinels.Error
            }
        ]
    };

    private static IEnumerable<(string Name, StepExecutionResult Result)> SensitiveStepResults()
    {
        yield return ("success", SensitiveSuccessResult());

        var failure = SensitiveSuccessResult(1) with
        {
            StepId = "fail-step",
            CapabilityId = CapabilityId.CreateQuickNote,
            Status = StepExecutionStatus.Failed,
            CapabilityResult = CapabilityResult.Failure(
                CapabilityFailureCause.Unauthorized, $"{Sentinels.Error} {Sentinels.Credential} {Sentinels.Path}"),
            VerificationStatus = StepVerificationStatus.NotAssessed,
            ErrorMessage = $"{Sentinels.Error} {Sentinels.Path}"
        };
        yield return ("failure", failure);

        var partial = SensitiveSuccessResult(2) with
        {
            StepId = "partial-step",
            Status = StepExecutionStatus.Failed,
            CapabilityResult = CapabilityResult.PartialSuccess(
                $"Compensation required for {Sentinels.Reminder}"),
            VerificationStatus = StepVerificationStatus.NotAssessed,
            ErrorMessage = $"Only part completed: {Sentinels.Error}"
        };
        yield return ("partial", partial);

        var indeterminate = SensitiveSuccessResult(3) with
        {
            StepId = "indeterminate-step",
            Status = StepExecutionStatus.Failed,
            CapabilityResult = CapabilityResult.Indeterminate(
                $"Reconcile whether {Sentinels.FileContent} changed"),
            VerificationStatus = StepVerificationStatus.Unverified,
            ErrorMessage = $"Unconfirmed: {Sentinels.Error}"
        };
        yield return ("indeterminate", indeterminate);

        var unverified = SensitiveSuccessResult(4) with
        {
            StepId = "unverified-step",
            Status = StepExecutionStatus.Failed,
            VerificationStatus = StepVerificationStatus.Unverified,
            ErrorMessage = $"Verification failed for {Sentinels.Path}"
        };
        yield return ("unverified", unverified);

        var skipped = SensitiveSuccessResult(5) with
        {
            StepId = "skipped-step",
            Status = StepExecutionStatus.Skipped,
            CapabilityResult = null,
            VerificationStatus = StepVerificationStatus.NotAssessed,
            ErrorMessage = $"Skipped because {Sentinels.Request}",
            ResolvedArguments = null,
            Iterations = null
        };
        yield return ("skipped", skipped);
    }

    private void AssertNoSentinelsOnDisk(params string[] extra)
    {
        var sentinels = Sentinels.All.Concat(extra).Distinct(StringComparer.Ordinal).ToArray();
        Assert.True(Directory.Exists(PlansDir), "Plan directory was not created.");
        foreach (var file in Directory.EnumerateFiles(PlansDir, "*", SearchOption.AllDirectories))
        {
            var text = Encoding.UTF8.GetString(File.ReadAllBytes(file));
            foreach (var sentinel in sentinels)
                Assert.DoesNotContain(sentinel, text);
        }
    }

    private void AssertNoTemporaryFiles()
    {
        foreach (var file in Directory.EnumerateFiles(PlansDir, "*.tmp", SearchOption.AllDirectories))
            Assert.Fail($"Temporary file left behind: {Path.GetFileName(file)}");
    }

    // ── Default-deny field selection ──────────────────────────────────────────

    [Fact]
    public async Task SaveAsync_PersistsOnlyAllowlistedPlanMetadata_AndExcludesSyntheticSentinels()
    {
        var persistence = CreatePersistence();
        var plan = SensitivePlan();

        await persistence.SaveAsync(plan, PlanExecutionState.Executing);

        var files = Directory.GetFiles(PlansDir).Select(Path.GetFileName).ToArray();
        var planFile = Assert.Single(files, name => name!.EndsWith(".plan.meta.json", StringComparison.Ordinal));
        Assert.DoesNotContain(files, name => name!.EndsWith(".json", StringComparison.Ordinal) &&
            !name.EndsWith(".meta.json", StringComparison.Ordinal));

        var json = await File.ReadAllTextAsync(Path.Combine(PlansDir, planFile!));
        AssertNoSentinelsOnDisk();
        AssertNoTemporaryFiles();

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("SchemaVersion").GetInt32());
        Assert.Equal(plan.PlanId, root.GetProperty("PlanId").GetString());
        Assert.Equal("Executing", root.GetProperty("State").GetString());
        Assert.Equal(1, root.GetProperty("Version").GetInt32());
        Assert.Equal("Medium", root.GetProperty("MaxRiskTier").GetString());
        Assert.True(root.GetProperty("IsAiGenerated").GetBoolean());
        Assert.Equal(2, root.GetProperty("Steps").GetArrayLength());

        var first = root.GetProperty("Steps")[0];
        Assert.Equal(0, first.GetProperty("StepIndex").GetInt32());
        Assert.Equal("read-step", first.GetProperty("StepId").GetString());
        Assert.Equal(CapabilityId.ReadFileContent.Value, first.GetProperty("CapabilityId").GetString());
        Assert.Equal("ContinueOnFailure", first.GetProperty("FailurePolicy").GetString());
        Assert.Equal("text", first.GetProperty("ProducesOutputs")[0].GetString());

        foreach (var forbidden in new[]
                 {
                     "OriginalRequest", "Goal", "Arguments", "Description", "InputBindings",
                     "IdempotencyKey", "Transform"
                 })
        {
            Assert.DoesNotContain($"\"{forbidden}\"", json);
        }

        Assert.Null(await persistence.LoadAsync(plan.PlanId));
    }

    [Fact]
    public async Task SaveStepResultAsync_PersistsAllowlistedMetadata_AndLoadReturnsSanitizedRecords()
    {
        var persistence = CreatePersistence();
        var results = SensitiveStepResults().ToList();
        foreach (var (_, result) in results)
            await persistence.SaveStepResultAsync("plan-sensitive-1", result);

        var file = Assert.Single(Directory.GetFiles(PlansDir));
        Assert.EndsWith(".steps.meta.jsonl", file);
        AssertNoSentinelsOnDisk();
        AssertNoTemporaryFiles();

        var raw = await File.ReadAllTextAsync(file);
        foreach (var forbidden in new[]
                 {
                     "OutputPayload", "ResolvedArguments", "Iterations", "FailureMessage",
                     "ReconciliationGuidance", "CompensationRequired", "ErrorMessage"
                 })
        {
            Assert.DoesNotContain($"\"{forbidden}\"", raw);
        }

        var loaded = await persistence.LoadStepResultsAsync("plan-sensitive-1");
        Assert.Equal(results.Count, loaded.Count);
        Assert.All(loaded, record =>
        {
            Assert.Null(record.CapabilityResult);
            Assert.Null(record.ResolvedArguments);
            Assert.Null(record.Iterations);
            foreach (var text in new[] { record.ErrorMessage ?? string.Empty })
                foreach (var sentinel in Sentinels.All)
                    Assert.DoesNotContain(sentinel, text);
        });

        var success = loaded.Single(r => r.StepIndex == 0);
        Assert.Equal("read-step", success.StepId);
        Assert.Equal(CapabilityId.ReadFileContent, success.CapabilityId);
        Assert.Equal(StepExecutionStatus.Completed, success.Status);
        Assert.Equal(StepVerificationStatus.HandlerReported, success.VerificationStatus);
        Assert.Equal(TimeSpan.FromMilliseconds(55), success.Duration);
        Assert.Null(success.ErrorMessage);

        var failure = loaded.Single(r => r.StepIndex == 1);
        Assert.Equal(StepExecutionStatus.Failed, failure.Status);
        Assert.Equal("CapabilityFailure:Unauthorized", failure.ErrorMessage);

        Assert.Equal("PartialSuccess", loaded.Single(r => r.StepIndex == 2).ErrorMessage);
        Assert.Equal("Indeterminate", loaded.Single(r => r.StepIndex == 3).ErrorMessage);
        Assert.Equal("VerificationUnverified", loaded.Single(r => r.StepIndex == 4).ErrorMessage);
        Assert.Equal("Skipped", loaded.Single(r => r.StepIndex == 5).ErrorMessage);

        var lineCount = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
        Assert.Equal(results.Count, lineCount);
    }

    [Fact]
    public async Task UnexpectedOrUnsupportedPayloadTypes_AreNeverSerialized_AndDoNotFailPersistence()
    {
        var persistence = CreatePersistence();
        var result = new StepExecutionResult
        {
            StepIndex = 0,
            StepId = "throwing-payload",
            CapabilityId = CapabilityId.ReadFileContent,
            Status = StepExecutionStatus.Completed,
            CapabilityResult = CapabilityResult.Success(new ThrowingPayload(), TimeSpan.FromSeconds(1)),
            VerificationStatus = StepVerificationStatus.HandlerReported,
            ResolvedArguments = new Dictionary<string, object> { ["value"] = new ThrowingPayload() },
            Duration = TimeSpan.FromSeconds(1),
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow
        };

        await persistence.SaveStepResultAsync("plan-throwing", result);
        await persistence.SaveStepResultAsync("plan-throwing", result with { CapabilityResult = null });

        AssertNoSentinelsOnDisk(Sentinels.Error);
        var loaded = await persistence.LoadStepResultsAsync("plan-throwing");
        Assert.Equal(2, loaded.Count);
        Assert.All(loaded, record => Assert.Equal(StepExecutionStatus.Completed, record.Status));
    }

    // ── Failure handling and interrupted writes ──────────────────────────────

    [Fact]
    public async Task WriteFailure_DoesNotLeaveTemporaryFileBehind_AndReportsFailure()
    {
        var persistence = CreatePersistence();
        var plan = SensitivePlan("plan-collision");
        var target = Path.Combine(PlansDir, "plan-collision.plan.meta.json");
        Directory.CreateDirectory(target);

        var exception = await Record.ExceptionAsync(() => persistence.SaveAsync(plan, PlanExecutionState.Executing));
        Assert.True(exception is IOException or UnauthorizedAccessException, exception?.ToString());

        AssertNoSentinelsOnDisk();
        Assert.Empty(Directory.GetFiles(PlansDir, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task LockedStepFile_FailsWithoutTruncatingOrLeaking_AndSucceedsAfterUnlock()
    {
        var persistence = CreatePersistence();
        var result = SensitiveSuccessResult();
        await persistence.SaveStepResultAsync("plan-locked", result);

        var file = Path.Combine(PlansDir, "plan-locked.steps.meta.jsonl");
        await using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsAsync<IOException>(() =>
                persistence.SaveStepResultAsync("plan-locked", result with { StepIndex = 1 }));
        }

        AssertNoSentinelsOnDisk();
        await persistence.SaveStepResultAsync("plan-locked", result with { StepIndex = 1 });
        var loaded = await persistence.LoadStepResultsAsync("plan-locked");
        Assert.Equal([0, 1], loaded.Select(r => r.StepIndex).OrderBy(x => x));
    }

    [Fact]
    public void InvalidStoragePath_FailsConstructor_WithoutWritingAnything()
    {
        Directory.CreateDirectory(_root);
        var filePath = Path.Combine(_root, "not-a-directory");
        File.WriteAllText(filePath, "sentinel");
        var settings = new Dictionary<string, string?> { ["JARVIS:PlanDirectory"] = filePath };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        Assert.ThrowsAny<IOException>(() =>
            new FilePlanPersistence(NullLogger<FilePlanPersistence>.Instance, configuration));
        Assert.Equal("sentinel", File.ReadAllText(filePath));
    }

    [Fact]
    public async Task InvalidPlanIdentifiers_AreRejected_WithoutEscapingStorageDirectory()
    {
        var persistence = CreatePersistence();
        var plan = SensitivePlan();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            persistence.SaveAsync(plan with { PlanId = "..\\escape" }, PlanExecutionState.Executing));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            persistence.SaveStepResultAsync("", SensitiveSuccessResult()));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            persistence.SaveStepResultAsync("../escape", SensitiveSuccessResult()));

        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task MalformedAndTruncatedStepRecords_AreSkipped_WithoutLeakingRawContent()
    {
        var persistence = CreatePersistence();
        await persistence.SaveStepResultAsync("plan-corrupt", SensitiveSuccessResult(0));
        var file = Path.Combine(PlansDir, "plan-corrupt.steps.meta.jsonl");
        await File.AppendAllTextAsync(file,
            "{not-json\n" +
            "{\"SchemaVersion\":1,\"PlanId\":\"plan-corrupt\",\"StepIndex\":1,\"CapabilityId\":\"CAP-FILE-002\",\"Status\":\"Completed\"" +
            "\n{\"SchemaVersion\":99,\"PlanId\":\"plan-corrupt\",\"StepIndex\":2}\n" +
            "{\"SchemaVersion\":1,\"PlanId\":\"plan-corrupt\",\"StepIndex\":3,\"StepId\":\"broken");

        var loaded = await persistence.LoadStepResultsAsync("plan-corrupt");

        Assert.Single(loaded);
        Assert.Equal(0, loaded[0].StepIndex);
        Assert.DoesNotContain(loaded, r => r.StepIndex == 3);
    }

    [Fact]
    public async Task ConcurrentStepWritesAndPlanWrites_PreserveAllRecordsAndValidFiles()
    {
        var persistence = CreatePersistence(retentionDays: 30, maxFiles: 1000);
        var writes = Enumerable.Range(0, 20).Select(i =>
            persistence.SaveStepResultAsync("plan-concurrent", SensitiveSuccessResult(i) with { StepIndex = i }));
        await Task.WhenAll(writes);

        var loaded = await persistence.LoadStepResultsAsync("plan-concurrent");
        Assert.Equal(20, loaded.Count);
        Assert.Equal(Enumerable.Range(0, 20), loaded.Select(r => r.StepIndex).OrderBy(i => i));

        var planWrites = Enumerable.Range(0, 10).Select(i =>
            persistence.SaveAsync(SensitivePlan($"plan-parallel-{i}"), PlanExecutionState.Executing));
        await Task.WhenAll(planWrites);
        foreach (var i in Enumerable.Range(0, 10))
        {
            var path = Path.Combine(PlansDir, $"plan-parallel-{i}.plan.meta.json");
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            Assert.Equal($"plan-parallel-{i}", doc.RootElement.GetProperty("PlanId").GetString());
        }
        AssertNoSentinelsOnDisk();
        AssertNoTemporaryFiles();
    }

    // ── Retention and cleanup restrictions ───────────────────────────────────

    [Fact]
    public async Task RetentionCleanup_RemovesOnlyExpiredOwnArtifacts_AndNeverTouchesLegacyOrForeignFiles()
    {
        var persistence = CreatePersistence(retentionDays: 1, maxFiles: 100);
        var oldPlan = Path.Combine(PlansDir, "old-plan.plan.meta.json");
        var oldSteps = Path.Combine(PlansDir, "old-plan.steps.meta.jsonl");
        var oldTemp = Path.Combine(PlansDir, "old-plan.plan.meta.json.abcdef.tmp");
        var freshPlan = Path.Combine(PlansDir, "fresh-plan.plan.meta.json");
        var legacyPlan = Path.Combine(PlansDir, "legacy-plan.json");
        var legacySteps = Path.Combine(PlansDir, "legacy-plan.steps.json");
        var foreign = Path.Combine(PlansDir, "important.txt");
        Directory.CreateDirectory(PlansDir);
        foreach (var path in new[] { oldPlan, oldSteps, oldTemp, freshPlan, legacyPlan, legacySteps, foreign })
            await File.WriteAllTextAsync(path, "legacy-or-foreign-content");
        File.SetLastWriteTimeUtc(oldPlan, DateTime.UtcNow.AddDays(-10));
        File.SetLastWriteTimeUtc(oldSteps, DateTime.UtcNow.AddDays(-10));
        File.SetLastWriteTimeUtc(oldTemp, DateTime.UtcNow.AddDays(-10));
        File.SetLastWriteTimeUtc(legacyPlan, DateTime.UtcNow.AddDays(-10));
        File.SetLastWriteTimeUtc(legacySteps, DateTime.UtcNow.AddDays(-10));
        var sibling = Path.Combine(_root, "outside.txt");
        await File.WriteAllTextAsync(sibling, "outside-content");
        File.SetLastWriteTimeUtc(sibling, DateTime.UtcNow.AddDays(-10));

        await persistence.SaveAsync(SensitivePlan("current-plan"), PlanExecutionState.Completed);

        Assert.False(File.Exists(oldPlan));
        Assert.False(File.Exists(oldSteps));
        Assert.False(File.Exists(oldTemp));
        Assert.True(File.Exists(freshPlan));
        Assert.True(File.Exists(legacyPlan));
        Assert.True(File.Exists(legacySteps));
        Assert.True(File.Exists(foreign));
        Assert.True(File.Exists(sibling));
        Assert.Equal("legacy-or-foreign-content", await File.ReadAllTextAsync(legacyPlan));
        Assert.Equal("legacy-or-foreign-content", await File.ReadAllTextAsync(legacySteps));
        Assert.Equal("outside-content", await File.ReadAllTextAsync(sibling));
    }

    [Fact]
    public async Task RetentionCleanup_EnforcesMaxFileBound_KeepingNewestArtifacts()
    {
        var persistence = CreatePersistence(retentionDays: 30, maxFiles: 3);
        var baseTime = DateTime.UtcNow.AddMinutes(-20);
        for (var i = 0; i < 6; i++)
        {
            var planId = $"plan-cap-{i}";
            await persistence.SaveAsync(SensitivePlan(planId), PlanExecutionState.Executing);
            File.SetLastWriteTimeUtc(Path.Combine(PlansDir, $"{planId}.plan.meta.json"), baseTime.AddMinutes(i));
        }

        await persistence.SaveAsync(SensitivePlan("plan-cap-final"), PlanExecutionState.Completed);

        var remaining = Directory.GetFiles(PlansDir).Select(Path.GetFileName).ToList();
        Assert.Equal(3, remaining.Count);
        Assert.Contains("plan-cap-final.plan.meta.json", remaining);
        Assert.Contains("plan-cap-5.plan.meta.json", remaining);
        Assert.Contains("plan-cap-4.plan.meta.json", remaining);
    }

    [Fact]
    public async Task LegacyOnlyRecords_AreNotInspectedOrDeleted()
    {
        var persistence = CreatePersistence(retentionDays: 1);
        Directory.CreateDirectory(PlansDir);
        var legacyPlan = Path.Combine(PlansDir, "legacy.json");
        var legacySteps = Path.Combine(PlansDir, "legacy.steps.json");
        await File.WriteAllTextAsync(legacyPlan, "{\"Plan\":{\"OriginalRequest\":\"private\"}}");
        await File.WriteAllTextAsync(legacySteps, "{\"Error\":\"private\"}");
        File.SetLastWriteTimeUtc(legacyPlan, DateTime.UtcNow.AddDays(-30));
        File.SetLastWriteTimeUtc(legacySteps, DateTime.UtcNow.AddDays(-30));

        Assert.Null(await persistence.LoadAsync("legacy"));
        Assert.Empty(await persistence.LoadStepResultsAsync("legacy"));
        await persistence.SaveAsync(SensitivePlan("new-plan"), PlanExecutionState.Completed);

        Assert.True(File.Exists(legacyPlan));
        Assert.True(File.Exists(legacySteps));
        Assert.Equal("{\"Plan\":{\"OriginalRequest\":\"private\"}}", await File.ReadAllTextAsync(legacyPlan));
    }

    // ── Orchestrator integration, bindings, failure non-gating ───────────────

    private sealed record Harness(
        LocalTaskOrchestrator Orchestrator,
        FakeInvoker Invoker,
        ListLogger<LocalTaskOrchestrator> Logger,
        IPlanPersistence Persistence);

    private static Harness BuildHarness(IPlanPersistence persistence, params CapabilityId[] capabilities)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var registry = new FakeRegistry();
        var policy = new ScriptedPolicy();
        foreach (var capability in capabilities)
        {
            registry.Register(FakeRegistry.Metadata(capability, RiskTier.Low));
            policy.Set(capability, ScriptedPolicy.Mode.AlwaysAuthorized);
        }
        services.AddSingleton<ICapabilityRegistry>(registry);
        services.AddSingleton<IAuthorizeExecution>(policy);
        services.AddSingleton<IAuthorizationGate>(sp => new DefaultAuthorizationGate(
            NullLogger<DefaultAuthorizationGate>.Instance,
            sp.GetRequiredService<ICapabilityRegistry>(),
            sp.GetRequiredService<IAuthorizeExecution>()));
        services.AddSingleton<IActionPlanValidation, ActionPlanValidator>();
        services.AddSingleton<IExecutionPlanValidator>(sp => new ExecutionPlanValidator(
            sp.GetRequiredService<ICapabilityRegistry>(),
            sp.GetRequiredService<IActionPlanValidation>(),
            NullLogger<ExecutionPlanValidator>.Instance));
        services.AddSingleton(persistence);
        services.AddSingleton<IVerificationEngine, DefaultVerificationEngine>();
        var invoker = new FakeInvoker();
        services.AddSingleton<IInvokeCapability>(invoker);
        var logger = new ListLogger<LocalTaskOrchestrator>();
        services.AddSingleton<ILogger<LocalTaskOrchestrator>>(logger);
        services.AddSingleton<ITaskOrchestrator, LocalTaskOrchestrator>();

        var provider = services.BuildServiceProvider();
        return new Harness(
            (LocalTaskOrchestrator)provider.GetRequiredService<ITaskOrchestrator>(),
            invoker, logger, persistence);
    }

    private static async Task<ExecutionPlanResult> RunToEnd(LocalTaskOrchestrator orchestrator, ExecutionPlan plan)
    {
        ExecutionPlanResult? final = null;
        await foreach (var update in orchestrator.ExecuteAsync(plan, Guid.NewGuid(), CorrelationId.New(), true))
            if (update.FinalResult is not null) final = update.FinalResult;
        Assert.NotNull(final);
        return final!;
    }

    private static ExecutionPlan BoundPlan(string planId) => new()
    {
        PlanId = planId,
        OriginalRequest = $"{Sentinels.Request} {Sentinels.Credential}",
        Goal = Sentinels.Goal,
        Version = 1,
        Steps =
        [
            new ExecutionStep
            {
                StepIndex = 0,
                StepId = "read-step",
                CapabilityId = CapabilityId.ReadFileContent,
                Arguments = new Dictionary<string, object> { ["path"] = Sentinels.Path },
                DeclaredRiskTier = RiskTier.Low,
                IdempotencyClass = IdempotencyClass.Idempotent,
                Timeout = TimeSpan.FromSeconds(30),
                IdempotencyKey = "idem-0",
                Description = Sentinels.StepDescription,
                DependsOnOutputsFrom = [],
                ProducesOutputs =
                [
                    new OutputReference { Name = "text", Type = "string", Description = Sentinels.OutputDescription }
                ],
                FailurePolicy = StepFailurePolicy.StopOnFailure
            },
            new ExecutionStep
            {
                StepIndex = 1,
                StepId = "note-step",
                CapabilityId = CapabilityId.CreateQuickNote,
                Arguments = new Dictionary<string, object> { ["text"] = "placeholder" },
                DeclaredRiskTier = RiskTier.Low,
                IdempotencyClass = IdempotencyClass.NonIdempotent,
                Timeout = TimeSpan.FromSeconds(30),
                IdempotencyKey = "idem-1",
                Description = Sentinels.StepDescription,
                DependsOnOutputsFrom = ["read-step"],
                InputBindings = [new StepInputBinding("text", "read-step", "text")],
                ProducesOutputs = [],
                FailurePolicy = StepFailurePolicy.StopOnFailure
            }
        ],
        MaxStepBudget = 5,
        TimeBudget = TimeSpan.FromSeconds(60),
        MaxRiskTier = RiskTier.Low,
        RequiresConfirmation = false,
        IsAiGenerated = true
    };

    [Fact]
    public async Task Execution_PreservesInMemoryPayloadsAndBindings_WhileDiskRetainsOnlyMetadata()
    {
        var persistence = CreatePersistence();
        var harness = BuildHarness(persistence, CapabilityId.ReadFileContent, CapabilityId.CreateQuickNote);
        var boundArguments = new List<object>();
        harness.Invoker.InvokeFixtureAsync = (capability, arguments, _) =>
        {
            boundArguments.Add(arguments);
            return Task.FromResult(capability == CapabilityId.ReadFileContent
                ? CapabilityResult.Success(new
                {
                    path = Sentinels.Path,
                    truncated = false,
                    text = Sentinels.FileContent,
                    credential = Sentinels.Credential
                }, TimeSpan.FromMilliseconds(17))
                : CapabilityResult.Success(new { note = Sentinels.ProviderOutput }, TimeSpan.FromMilliseconds(9)));
        };

        var result = await RunToEnd(harness.Orchestrator, BoundPlan("plan-integration"));

        Assert.Equal(ExecutionPlanStatus.Completed, result.Status);
        Assert.Equal(2, result.StepResults.Count);
        Assert.Equal(2, harness.Invoker.Invocations.Count);

        var secondArguments = (IReadOnlyDictionary<string, object>)harness.Invoker.Invocations[1].Arguments;
        Assert.Equal(Sentinels.FileContent, secondArguments["text"]);
        Assert.Equal(Sentinels.Path,
            ((IReadOnlyDictionary<string, object>)harness.Invoker.Invocations[0].Arguments)["path"]);

        var firstPayload = JsonSerializer.Serialize(result.StepResults[0].CapabilityResult!.OutputPayload);
        Assert.Contains(Sentinels.FileContent, firstPayload);
        Assert.Contains(Sentinels.Credential, firstPayload);
        var secondPayload = JsonSerializer.Serialize(result.StepResults[1].CapabilityResult!.OutputPayload);
        Assert.Contains(Sentinels.ProviderOutput, secondPayload);
        Assert.Equal(Sentinels.FileContent,
            ((IReadOnlyDictionary<string, object>)result.StepResults[1].ResolvedArguments!)["text"]);

        var files = Directory.GetFiles(PlansDir).Select(Path.GetFileName).ToList();
        Assert.Contains("plan-integration.plan.meta.json", files);
        Assert.Contains("plan-integration.steps.meta.jsonl", files);
        AssertNoSentinelsOnDisk();
        AssertNoTemporaryFiles();

        var disk = string.Join('\n', files.Select(f => File.ReadAllText(Path.Combine(PlansDir, f!))));
        Assert.Contains("plan-integration", disk);
        Assert.Contains(CapabilityId.ReadFileContent.Value, disk);
        Assert.Contains(CapabilityId.CreateQuickNote.Value, disk);
        Assert.Contains("\"Status\":\"Completed\"", disk);
        Assert.Equal(2, (await persistence.LoadStepResultsAsync("plan-integration")).Count);
    }

    [Fact]
    public async Task PersistenceFailure_IsNonGating_DoesNotChangeExecution_AndLogsNoSensitiveDetail()
    {
        var persistence = CreatePersistence();
        var harness = BuildHarness(persistence, CapabilityId.ReadFileContent);
        harness.Invoker.ResultToReturn = CapabilityResult.Success(new
        {
            path = Sentinels.Path,
            text = Sentinels.FileContent
        });

        var plan = BoundPlan("plan-failure").Steps.Take(1).ToList();
        var oneStep = BoundPlan("plan-failure") with { Steps = plan };
        Directory.CreateDirectory(Path.Combine(PlansDir, "plan-failure.plan.meta.json"));
        Directory.CreateDirectory(Path.Combine(PlansDir, "plan-failure.steps.meta.jsonl"));

        var result = await RunToEnd(harness.Orchestrator, oneStep);

        Assert.Equal(ExecutionPlanStatus.Completed, result.Status);
        Assert.Equal(StepExecutionStatus.Completed, result.StepResults[0].Status);
        Assert.Contains(Sentinels.FileContent,
            JsonSerializer.Serialize(result.StepResults[0].CapabilityResult!.OutputPayload));
        Assert.Single(harness.Invoker.Invocations);

        Assert.Contains(harness.Logger.Messages,
            message => message.Contains("Could not persist", StringComparison.Ordinal));
        var combinedLogs = string.Join('\n', harness.Logger.Messages);
        foreach (var sentinel in Sentinels.All)
            Assert.DoesNotContain(sentinel, combinedLogs);
        AssertNoTemporaryFiles();
    }

    [Fact]
    public async Task DeniedAuthorization_StillFailsClosed_AndPersistsOnlyErrorClassification()
    {
        var persistence = CreatePersistence();
        var services = new ServiceCollection();
        services.AddLogging();
        var registry = new FakeRegistry();
        registry.Register(FakeRegistry.Metadata(CapabilityId.ReadFileContent, RiskTier.Low));
        var policy = new ScriptedPolicy().Set(CapabilityId.ReadFileContent, ScriptedPolicy.Mode.AlwaysDenied);
        services.AddSingleton<ICapabilityRegistry>(registry);
        services.AddSingleton<IAuthorizeExecution>(policy);
        services.AddSingleton<IAuthorizationGate>(sp => new DefaultAuthorizationGate(
            NullLogger<DefaultAuthorizationGate>.Instance,
            sp.GetRequiredService<ICapabilityRegistry>(),
            sp.GetRequiredService<IAuthorizeExecution>()));
        services.AddSingleton<IActionPlanValidation, ActionPlanValidator>();
        services.AddSingleton<IExecutionPlanValidator>(sp => new ExecutionPlanValidator(
            sp.GetRequiredService<ICapabilityRegistry>(),
            sp.GetRequiredService<IActionPlanValidation>(),
            NullLogger<ExecutionPlanValidator>.Instance));
        services.AddSingleton<IPlanPersistence>(persistence);
        services.AddSingleton<IVerificationEngine, DefaultVerificationEngine>();
        var invoker = new FakeInvoker();
        services.AddSingleton<IInvokeCapability>(invoker);
        services.AddSingleton<ILogger<LocalTaskOrchestrator>>(NullLogger<LocalTaskOrchestrator>.Instance);
        services.AddSingleton<ITaskOrchestrator, LocalTaskOrchestrator>();
        var provider = services.BuildServiceProvider();
        var orchestrator = (LocalTaskOrchestrator)provider.GetRequiredService<ITaskOrchestrator>();

        var plan = BoundPlan("plan-denied") with { Steps = [BoundPlan("plan-denied").Steps[0]] };
        var result = await RunToEnd(orchestrator, plan);

        Assert.Equal(ExecutionPlanStatus.Failed, result.Status);
        Assert.Empty(result.StepResults);
        Assert.Empty(invoker.Invocations);
        AssertNoSentinelsOnDisk();
        Assert.Empty(await persistence.LoadStepResultsAsync("plan-denied"));
    }

    // ── Performance and storage measurement ──────────────────────────────────

    [Fact]
    public async Task Performance_SerializationAndStorageOverhead_IsBoundedAndReported()
    {
        var persistence = CreatePersistence(retentionDays: 30, maxFiles: 2000);
        var plan = SensitivePlan("plan-perf");
        var result = SensitiveSuccessResult();

        await persistence.SaveAsync(plan, PlanExecutionState.Executing);
        await persistence.SaveStepResultAsync("plan-perf", result);
        var planSize = new FileInfo(Path.Combine(PlansDir, "plan-perf.plan.meta.json")).Length;
        var stepSize = new FileInfo(Path.Combine(PlansDir, "plan-perf.steps.meta.jsonl")).Length;

        const int planWrites = 50;
        const int stepWrites = 200;
        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < planWrites; i++)
            await persistence.SaveAsync(plan with { PlanId = $"plan-perf-{i}" }, PlanExecutionState.Executing);
        var planElapsed = stopwatch.Elapsed;
        stopwatch.Restart();
        for (var i = 0; i < stepWrites; i++)
            await persistence.SaveStepResultAsync("plan-perf-steps", result with { StepIndex = i });
        var stepElapsed = stopwatch.Elapsed;

        var totalBytes = Directory.GetFiles(PlansDir).Sum(file => new FileInfo(file).Length);
        _output.WriteLine($"plan record bytes: {planSize}");
        _output.WriteLine($"step record bytes: {stepSize}");
        _output.WriteLine($"plan writes: {planWrites} in {planElapsed.TotalMilliseconds:F1} ms ({planElapsed.TotalMilliseconds / planWrites:F3} ms/write)");
        _output.WriteLine($"step writes: {stepWrites} in {stepElapsed.TotalMilliseconds:F1} ms ({stepElapsed.TotalMilliseconds / stepWrites:F3} ms/write)");
        _output.WriteLine($"files on disk after measurement: {Directory.GetFiles(PlansDir).Length}, total bytes: {totalBytes}");

        Assert.True(planSize < 4096, $"Plan metadata record unexpectedly large: {planSize} bytes");
        Assert.True(stepSize < 1024, $"Step metadata record unexpectedly large: {stepSize} bytes");
        Assert.True(planElapsed < TimeSpan.FromSeconds(30));
        Assert.True(stepElapsed < TimeSpan.FromSeconds(30));
        AssertNoSentinelsOnDisk();
    }

    private sealed class ThrowingPayload
    {
        public string Secret => throw new InvalidOperationException(Sentinels.Error);
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
