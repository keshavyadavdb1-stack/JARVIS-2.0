using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using JARVIS.ResultIntelligence.Grounded;
using JARVIS.ResultIntelligence.Reasoning;
using JARVIS.ResultIntelligence.Tests.Fixtures;

namespace JARVIS.ResultIntelligence.Tests;

public class ProviderSynthesisTests
{
    private static ResultReasoningRequest BatteryRequest(string text = "Check my battery and tell me whether I should charge it now.") =>
        DevFixtures.Request(
            [DevFixtures.Battery(18, false, false)],
            [DevFixtures.Read("R0", CapabilityId.GetBatteryInfo), DevFixtures.Response("R1", ReasoningRequirementKind.Assessment, "R0")],
            text: text);

    [Fact]
    public async Task ContradictoryProviderResponse_IsDiscardedAndFactFallbackReturned()
    {
        var generate = CapturingGenerate.Returning("Battery charge is 95% and it is charging, so you are fine.");
        var reasoner = DevFixtures.Reasoner(generate);
        var outcome = await reasoner.ReasonAsync(BatteryRequest());

        Assert.Equal(1, generate.Invocations);
        Assert.Equal(1, outcome.ProviderCalls);
        Assert.Equal(ReasoningStrategy.LocalFallbackAfterSynthesisFailure, outcome.Strategy);
        Assert.Equal(ResultReasoningStatus.CompletedWithFallback, outcome.Status);
        Assert.Contains("Battery charge: 18 %", outcome.DisplayText);
        Assert.Contains("could not be verified", outcome.DisplayText);
        Assert.DoesNotContain("95%", outcome.DisplayText);
        Assert.DoesNotContain("you are fine", outcome.DisplayText);
        Assert.NotNull(outcome.SynthesisFallbackReason);
    }

    [Fact]
    public async Task InventedMeasurement_IsRejected()
    {
        var generate = CapturingGenerate.Returning("Battery charge is 18%; it will last about 420 minutes.");
        var reasoner = DevFixtures.Reasoner(generate);
        var outcome = await reasoner.ReasonAsync(BatteryRequest());

        Assert.DoesNotContain("420", outcome.DisplayText);
        Assert.Equal(ReasoningStrategy.LocalFallbackAfterSynthesisFailure, outcome.Strategy);
    }

    [Fact]
    public async Task ProviderErrorAllProvidersUnavailable_FallsBackDeterministically()
    {
        var generate = CapturingGenerate.ReturningError(AIGatewayError.AllProvidersUnavailable);
        var reasoner = DevFixtures.Reasoner(generate);
        var outcome = await reasoner.ReasonAsync(BatteryRequest());

        Assert.Equal(1, generate.Invocations);
        Assert.Equal(1, outcome.ProviderCalls);
        Assert.False(outcome.UsedProvider);
        Assert.Equal(ReasoningStrategy.LocalFallbackAfterSynthesisFailure, outcome.Strategy);
        Assert.Contains("Battery charge: 18 %", outcome.DisplayText);
        Assert.Contains("explanation is unavailable right now", outcome.DisplayText);
    }

    [Fact]
    public async Task ProviderErrorBudgetExceeded_FallsBackWithBudgetNote()
    {
        var generate = CapturingGenerate.ReturningError(AIGatewayError.BudgetExceeded);
        var reasoner = DevFixtures.Reasoner(generate);
        var outcome = await reasoner.ReasonAsync(BatteryRequest());

        Assert.Equal(1, generate.Invocations);
        Assert.Contains("No AI budget was available", outcome.DisplayText);
        Assert.Contains("Battery charge: 18 %", outcome.DisplayText);
        Assert.Equal(ReasoningStrategy.LocalFallbackAfterSynthesisFailure, outcome.Strategy);
    }

    [Fact]
    public async Task ProviderErrorTimeout_FallsBackWithTimeoutNote()
    {
        var generate = CapturingGenerate.ReturningError(AIGatewayError.Timeout);
        var reasoner = DevFixtures.Reasoner(generate);
        var outcome = await reasoner.ReasonAsync(BatteryRequest());

        Assert.Contains("timed out", outcome.DisplayText);
        Assert.Contains("Battery charge: 18 %", outcome.DisplayText);
    }

    [Fact]
    public async Task ProviderErrorContentPolicyRejected_IsPrivacyBlockedFallback()
    {
        var generate = CapturingGenerate.ReturningError(AIGatewayError.ContentPolicyRejected);
        var reasoner = DevFixtures.Reasoner(generate);
        var outcome = await reasoner.ReasonAsync(BatteryRequest());

        Assert.Contains("blocked by the provider privacy policy", outcome.DisplayText);
        Assert.Contains("PrivacyBlocked", outcome.SynthesisFallbackReason!);
    }

    [Fact]
    public async Task ProviderThrows_FallsBackWithoutEscapingError()
    {
        var generate = CapturingGenerate.Throwing();
        var reasoner = DevFixtures.Reasoner(generate);
        var outcome = await reasoner.ReasonAsync(BatteryRequest());

        Assert.Equal(1, generate.Invocations);
        Assert.Contains("Battery charge: 18 %", outcome.DisplayText);
        Assert.Contains("explanation is unavailable right now", outcome.DisplayText);
    }

    [Fact]
    public async Task ProviderTimeout_EnforcesBoundedDeadline()
    {
        var generate = CapturingGenerate.Hanging();
        var options = new ResultReasoningOptions { SynthesisDeadline = TimeSpan.FromMilliseconds(150) };
        var reasoner = DevFixtures.Reasoner(generate, options: options);
        var sw = Stopwatch.StartNew();
        var outcome = await reasoner.ReasonAsync(BatteryRequest());
        sw.Stop();

        Assert.Equal(1, generate.Invocations);
        Assert.Contains("timed out", outcome.DisplayText);
        Assert.Contains("Battery charge: 18 %", outcome.DisplayText);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"elapsed {sw.Elapsed}");
    }

    [Fact]
    public async Task MalformedOrEmptyProviderOutput_IsInvalidResponseFallback()
    {
        var generate = CapturingGenerate.Returning("   \n  ");
        var reasoner = DevFixtures.Reasoner(generate);
        var outcome = await reasoner.ReasonAsync(BatteryRequest());

        Assert.Equal(ReasoningStrategy.LocalFallbackAfterSynthesisFailure, outcome.Strategy);
        Assert.Contains("was not usable", outcome.DisplayText);
        Assert.Contains("Battery charge: 18 %", outcome.DisplayText);
    }

    [Fact]
    public async Task ExhaustedPlanningBudget_PreventsProviderInvocation()
    {
        var generate = CapturingGenerate.Returning("should not be invoked");
        var reasoner = DevFixtures.Reasoner(generate);
        var budget = new TaskPlanningBudget(TimeSpan.FromSeconds(-1), 1);
        var request = BatteryRequest() with { PlanningBudget = budget };

        var outcome = await reasoner.ReasonAsync(request);

        Assert.Equal(0, generate.Invocations);
        Assert.Equal(0, outcome.ProviderCalls);
        Assert.Equal(ReasoningStrategy.LocalFallbackAfterSynthesisFailure, outcome.Strategy);
        Assert.Contains("No AI budget was available", outcome.DisplayText);
        Assert.Contains("Battery charge: 18 %", outcome.DisplayText);
    }

    [Fact]
    public async Task ChunkedProviderOutput_IsAssembledAndSingleInvocationOnly()
    {
        var generate = CapturingGenerate.Chunked("Battery charge is 18%.", " It is not charging, so charge it soon.");
        var reasoner = DevFixtures.Reasoner(generate);
        var outcome = await reasoner.ReasonAsync(BatteryRequest());

        Assert.Equal(1, generate.Invocations);
        Assert.Equal(1, outcome.ProviderCalls);
        Assert.Contains("Assessment:", outcome.DisplayText);
        Assert.Contains("charge it soon", outcome.DisplayText);
        Assert.Equal("chunked-fake", outcome.ProviderUsed);
        Assert.Equal(10, outcome.ProviderTokensConsumed);
    }

    [Fact]
    public async Task ProviderUnavailable_NullGenerate_HonestDeterministicFallback()
    {
        var reasoner = DevFixtures.Reasoner(null);
        var outcome = await reasoner.ReasonAsync(BatteryRequest());

        Assert.Equal(0, outcome.ProviderCalls);
        Assert.False(outcome.UsedProvider);
        Assert.Contains("Battery charge: 18 %", outcome.DisplayText);
        Assert.Contains("explanation is unavailable right now", outcome.DisplayText);
        Assert.DoesNotContain("Assessment:", outcome.DisplayText);
    }
}
