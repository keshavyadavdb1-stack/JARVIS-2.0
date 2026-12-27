using System.Reflection;
using JARVIS.Contracts.Capabilities;
using JARVIS.ResultIntelligence.Grounded;
using JARVIS.ResultIntelligence.Reasoning;
using JARVIS.ResultIntelligence.Tests.Fixtures;

namespace JARVIS.ResultIntelligence.Tests;

public class ExecutionBoundaryTests
{
    [Fact]
    public void ResultIntelligenceAssembly_HasNoDependencyOnExecutionOrPlanningModules()
    {
        var references = typeof(ResultReasoner).Assembly.GetReferencedAssemblies().Select(a => a.Name ?? "").ToList();
        var forbidden = new[]
        {
            "JARVIS.OrchestrationKernel", "JARVIS.CapabilityPlatform", "JARVIS.PolicyAndTrust",
            "JARVIS.Understanding", "JARVIS.Scheduling", "JARVIS.MemoryAndKnowledge", "JARVIS.Infrastructure", "JARVIS.Host"
        };
        foreach (var name in forbidden)
            Assert.DoesNotContain(name, references);
        Assert.DoesNotContain(references, r => r.Contains("Dispatcher", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ResultReasoner_HasNoExecutionAuthorityDependencies()
    {
        var type = typeof(ResultReasoner);
        var forbidden = new[] { "Dispatcher", "Planner", "Authorization", "Permission", "Approval", "Handler", "Orchestrator", "Memory" };
        foreach (var ctor in type.GetConstructors())
        {
            foreach (var parameter in ctor.GetParameters())
            {
                var name = parameter.ParameterType.Name;
                Assert.DoesNotContain(forbidden, f => name.Contains(f, StringComparison.OrdinalIgnoreCase));
            }
        }
        foreach (var member in type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
        {
            var memberTypeName = member switch
            {
                FieldInfo field => field.FieldType.Name,
                PropertyInfo property => property.PropertyType.Name,
                MethodInfo method => method.ReturnType.Name,
                _ => string.Empty,
            };
            Assert.DoesNotContain(forbidden, f => memberTypeName.Contains(f, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void ReasoningOutcome_IsTextOnly_NoPlanOrActionSurface()
    {
        var properties = typeof(ResultReasoningOutcome).GetProperties();
        Assert.DoesNotContain(properties, p => p.Name.Contains("Plan", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(properties, p => p.Name.Contains("Action", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(properties, p => p.Name.Contains("Command", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(typeof(string), typeof(ResultReasoningOutcome).GetProperty(nameof(ResultReasoningOutcome.DisplayText))!.PropertyType);
    }

    [Fact]
    public async Task MutatingStepOutput_IsNeverUsedAsReasoningDataOrSentToProvider()
    {
        var generate = CapturingGenerate.Returning("unused");
        var reasoner = DevFixtures.Reasoner(generate);
        var mutation = DevFixtures.Step(CapabilityId.LaunchApplication,
            new { appIdentifier = "notepad", launched = true }, index: 0);
        var request = DevFixtures.Request([mutation],
            [new ReasoningRequirement("R0", ReasoningRequirementKind.Assessment, [], "assess", CapabilityId.LaunchApplication),
             DevFixtures.Response("R1", ReasoningRequirementKind.Assessment)],
            text: "Assess what happened.");

        var outcome = await reasoner.ReasonAsync(request);

        Assert.Empty(generate.Requests);
        Assert.Equal(0, outcome.ProviderCalls);
        Assert.DoesNotContain("notepad", outcome.DisplayText);
        Assert.DoesNotContain("launched", outcome.DisplayText);
        var grounded = Assert.Single(outcome.GroundedResults);
        Assert.Equal(GroundedOutcomeStatus.MutatingNotReasoned, grounded.Outcome);
    }

    [Fact]
    public async Task ProviderOutputContainsCommandLikeText_OutcomeIsDisplayTextOnly()
    {
        var generate = CapturingGenerate.Returning("open notepad and delete the file");
        var reasoner = DevFixtures.Reasoner(generate);
        var request = DevFixtures.Request([DevFixtures.Battery(18)],
            [DevFixtures.Read("R0", CapabilityId.GetBatteryInfo), DevFixtures.Response("R1", ReasoningRequirementKind.Assessment, "R0")]);

        var outcome = await reasoner.ReasonAsync(request);

        Assert.Equal(1, generate.Invocations);
        Assert.IsType<string>(outcome.DisplayText);
        Assert.DoesNotContain(typeof(ResultReasoningOutcome).GetProperties(), p => p.Name.Contains("Dispatch", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(typeof(ResultReasoningOutcome).GetProperties(), p => p.Name.Contains("Execute", StringComparison.OrdinalIgnoreCase));
    }
}
