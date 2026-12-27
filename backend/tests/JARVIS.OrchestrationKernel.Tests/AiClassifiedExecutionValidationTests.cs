using JARVIS.CapabilityPlatform;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using static JARVIS.OrchestrationKernel.Tests.Batch7F6Harness;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// Phase 2 RC-3: an AI-classified single command is a free-form model choice. It must pass
/// the shared argument contract, AI plan validation and review gate before dispatch,
/// while deterministic local commands keep their prompt-free path.
/// </summary>
public sealed class AiClassifiedExecutionValidationTests
{
    private const string AiInput = "I need to see what is eating my CPU right now";
    private const string CreateInput = "Put together a fresh document for me.";

    private static string ClassifyJson(string intent, string args = "{}", double confidence = 0.92) =>
        $$"""{"intent":"{{intent}}","confidence":{{confidence.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"args":{{args}}}""";

    private static string Escaped(string path) => path.Replace("\\", "\\\\");

    [Fact]
    public async Task DeterministicLocalCommand_RemainsProviderFreeAndPromptFree()
    {
        var h = Build();
        var obs = await RunTurnAsync(h, "What time is it?");

        Assert.Equal(TurnOutcomeKind.Success, obs.Outcome!.Kind);
        Assert.Equal(0, obs.ProviderCalls);
        Assert.Equal(0, h.PromptSurface.CallCount);
        Assert.False(obs.Classification.IsAiClassified);
    }

    [Fact]
    public async Task AiClassified_ValidCapability_AtThreshold_ReviewedThenExecutes()
    {
        var h = Build();
        h.Provider.IntentResponses.Enqueue(ClassifyJson("Get CPU Info", "{}", 0.65));

        var obs = await RunTurnAsync(h, AiInput, attended: true);

        Assert.Equal(TurnOutcomeKind.Success, obs.Outcome!.Kind);
        Assert.True(obs.Classification.IsAiClassified);
        Assert.Equal(1, h.PromptSurface.CallCount);
        Assert.Equal("CAP-SYS-012", Assert.Single(obs.Invocations).CapabilityId);
    }

    [Fact]
    public async Task AiClassified_BelowThreshold_DoesNotExecute()
    {
        var h = Build();
        h.Provider.IntentResponses.Enqueue(ClassifyJson("Get CPU Info", "{}", 0.64));

        var obs = await RunTurnAsync(h, AiInput, attended: true);

        Assert.False(obs.Classification.IsAiClassified);
        Assert.Empty(obs.Invocations);
    }

    [Fact]
    public async Task AiClassified_Unattended_NeedsApprovalAndDispatchesNothing()
    {
        var h = Build();
        h.Provider.IntentResponses.Enqueue(ClassifyJson("Get CPU Info"));

        var obs = await RunTurnAsync(h, AiInput, attended: false);

        Assert.Equal(TurnOutcomeKind.Denied, obs.Outcome!.Kind);
        Assert.Empty(obs.Invocations);
        Assert.Equal(0, h.PromptSurface.CallCount);
    }

    [Fact]
    public async Task AiClassified_UnrelatedValidCapability_ShownForReview_NotDispatchedWhenDenied()
    {
        var h = Build();
        h.PromptSurface.Result = PermissionGrantScope.DenyOnce;
        h.Provider.IntentResponses.Enqueue(ClassifyJson("Get CPU Info", "{}", 0.95));

        var obs = await RunTurnAsync(h, "what is the capital of France", attended: true);

        Assert.Equal(TurnOutcomeKind.Denied, obs.Outcome!.Kind);
        Assert.Empty(obs.Invocations);
        var prompt = Assert.Single(h.PromptSurface.Prompts);
        Assert.Contains("Get CPU Info", prompt.ScopeDescription);
        Assert.Contains("Get CPU Info", prompt.CapabilityDisplayName);
    }

    [Fact]
    public async Task AiClassified_MissingRequiredArgument_ClarifiesBeforeDispatch()
    {
        var h = Build();
        h.Provider.IntentResponses.Enqueue(ClassifyJson("Create File", "{}"));

        var obs = await RunTurnAsync(h, CreateInput, attended: true);

        Assert.Equal(TurnOutcomeKind.Clarify, obs.Outcome!.Kind);
        Assert.Contains("path", obs.Outcome.AssistantText ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Empty(obs.Invocations);
        Assert.Equal(0, h.PromptSurface.CallCount);
    }

    [Theory]
    [InlineData("""{"path":"C:\\Temp\\phase2.txt","unexpected":"value"}""")]
    [InlineData("""{"path":123,"content":"x"}""")]
    public async Task AiClassified_SchemaViolatingArgument_RejectedBeforeDispatch(string args)
    {
        var h = Build();
        h.Provider.IntentResponses.Enqueue(ClassifyJson("Create File", args));

        var obs = await RunTurnAsync(h, CreateInput, attended: true);

        Assert.NotEqual(TurnOutcomeKind.Success, obs.Outcome!.Kind);
        Assert.Empty(obs.Invocations);
        Assert.Equal(0, h.PromptSurface.CallCount);
    }

    [Fact]
    public async Task AiClassified_IncorrectTarget_ReviewedWithTargetAndNotDispatchedWhenDenied()
    {
        var path = Path.Combine(Path.GetTempPath(), $"jarvis-phase2-{Guid.NewGuid():N}.txt");
        var h = Build();
        h.PromptSurface.Result = PermissionGrantScope.DenyOnce;
        h.Provider.IntentResponses.Enqueue(ClassifyJson("Create File",
            $$"""{"path":"{{Escaped(path)}}","content":"should not exist"}"""));

        var obs = await RunTurnAsync(h, CreateInput, attended: true);

        Assert.Equal(TurnOutcomeKind.Denied, obs.Outcome!.Kind);
        Assert.Empty(obs.Invocations);
        Assert.False(File.Exists(path));
        var prompt = Assert.Single(h.PromptSurface.Prompts);
        Assert.Contains(Path.GetFileName(path), prompt.ScopeDescription);
    }

    [Fact]
    public async Task AiClassified_PolicyConfirmation_IsStillRequiredAfterReviewApproval()
    {
        var h = Build();
        h.Policy.Set(CapabilityId.GetCpuInfo, ScriptedPolicy.Mode.PromptThenAuthorize);
        h.PromptSurface.Result = PermissionGrantScope.AllowOnce;
        h.Provider.IntentResponses.Enqueue(ClassifyJson("Get CPU Info"));

        var obs = await RunTurnAsync(h, AiInput, attended: true);

        Assert.Equal(TurnOutcomeKind.Success, obs.Outcome!.Kind);
        Assert.Equal(2, h.PromptSurface.CallCount);
        Assert.Contains(h.Policy.Requests, request => request.UserConfirmation is not null);
        Assert.Equal("CAP-SYS-012", Assert.Single(obs.Invocations).CapabilityId);
    }

    [Fact]
    public async Task AiClassified_PolicyDenial_IsUnchangedAndStopsDispatch()
    {
        var h = Build();
        h.Policy.Set(CapabilityId.GetCpuInfo, ScriptedPolicy.Mode.AlwaysDenied);
        h.PromptSurface.Result = PermissionGrantScope.AllowOnce;
        h.Provider.IntentResponses.Enqueue(ClassifyJson("Get CPU Info"));

        var obs = await RunTurnAsync(h, AiInput, attended: true);

        Assert.Equal(TurnOutcomeKind.Denied, obs.Outcome!.Kind);
        Assert.Empty(obs.Invocations);
        Assert.Equal(1, h.PromptSurface.CallCount);
    }

    [Fact]
    public async Task AiClassified_DisabledCapability_IsNeverSelectedOrInvoked()
    {
        var h = Build(browserEnabled: false);
        h.Planner.FailureReason = "The proposal used an unsupported capability or step count.";
        h.Provider.IntentResponses.Enqueue(ClassifyJson("Extract Page Content"));

        var obs = await RunTurnAsync(h, "Analyze the readable text on the active browser tab", attended: true);

        Assert.False(obs.Classification.IsAiClassified);
        Assert.Empty(obs.Invocations);
        Assert.False(h.Availability.IsAvailable(CapabilityId.ExtractPageContent));
    }
}
