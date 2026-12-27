using System.Reflection;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using JARVIS.ResultIntelligence.Context;
using JARVIS.ResultIntelligence.Reasoning;
using JARVIS.ResultIntelligence.Tests.Fixtures;

namespace JARVIS.ResultIntelligence.Tests;

public class AdditionalSafetyTests
{
    [Fact]
    public async Task OnlineSynthesisDisabled_NeverInvokesProvider()
    {
        var generate = CapturingGenerate.Returning("should not be used");
        var options = new ResultReasoningOptions { EnableOnlineSynthesis = false };
        var reasoner = DevFixtures.Reasoner(generate, options: options);
        var request = DevFixtures.Request([DevFixtures.Battery(18)],
            [DevFixtures.Read("R0", CapabilityId.GetBatteryInfo), DevFixtures.Response("R1", ReasoningRequirementKind.Assessment, "R0")]);
        var outcome = await reasoner.ReasonAsync(request);
        Assert.Equal(0, generate.Invocations);
        Assert.Equal(0, outcome.ProviderCalls);
        Assert.Contains("Battery charge: 18 %", outcome.DisplayText);
    }

    [Fact]
    public void RecentResultStore_HasNoPersistenceSurface()
    {
        var type = typeof(RecentResultStore);
        Assert.DoesNotContain(type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static),
            m => m.Name.Contains("Save", StringComparison.OrdinalIgnoreCase) ||
                 m.Name.Contains("Load", StringComparison.OrdinalIgnoreCase) ||
                 m.Name.Contains("Persist", StringComparison.OrdinalIgnoreCase) ||
                 m.Name.Contains("File", StringComparison.OrdinalIgnoreCase));
        var forbidden = new[] { "System.IO.File", "System.IO.Directory", "Microsoft.Data.Sqlite" };
        foreach (var assemblyName in type.Assembly.GetReferencedAssemblies().Select(a => a.Name ?? ""))
            Assert.DoesNotContain(forbidden, f => assemblyName.Contains(f, StringComparison.OrdinalIgnoreCase));
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic))
            foreach (var parameter in method.GetParameters())
                Assert.False(parameter.ParameterType.Name.Contains("FileInfo", StringComparison.OrdinalIgnoreCase) ||
                             parameter.ParameterType.Name.Contains("Stream", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RepeatedReasoning_WithFixedSession_StaysWithinSnapshotCap()
    {
        var options = new ResultReasoningOptions { MaxSnapshotsPerSession = 4 };
        var clock = new FakeTimeProvider(DevFixtures.BaseTime);
        var reasoner = DevFixtures.Reasoner(time: clock, options: options);
        var session = Guid.NewGuid();
        for (var i = 0; i < 20; i++)
        {
            var request = DevFixtures.Request([DevFixtures.Cpu(40 + i % 10)],
                [DevFixtures.Read("R0", CapabilityId.GetCpuInfo), DevFixtures.Response("R1", ReasoningRequirementKind.Explanation, "R0")],
                sessionId: session);
            await reasoner.ReasonAsync(request);
        }
        Assert.Equal(4, reasoner.RecentResults.SnapshotCount);
        Assert.True(reasoner.RecentResults.EstimatedBytes < 50_000);
    }
}
