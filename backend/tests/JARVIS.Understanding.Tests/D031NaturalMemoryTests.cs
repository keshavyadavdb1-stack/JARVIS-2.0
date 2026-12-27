using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// D031 natural system-memory understanding: physical RAM paraphrases in English, Hindi and
/// Hinglish classify to GetMemoryInfo without a provider; conversational memory never does;
/// sufficiency questions share the request structure and bind an assessment to the memory read.
/// </summary>
public sealed class D031NaturalMemoryTests
{
    private static RequestClassifier Classifier() =>
        new(NullLogger<RequestClassifier>.Instance, aiIntent: null);

    private static Task<ClassificationResult> Classify(string text, Guid session) =>
        Classifier().ClassifyAsync(text, new SessionContextReference(session, CorrelationId.New()));

    [Theory]
    [InlineData("Check my memory")]
    [InlineData("How much memory do I have free?")]
    [InlineData("How much memory is left?")]
    [InlineData("Mujhe batao mere laptop mein abhi kitni memory available hai.")]
    [InlineData("kitni memory bachi hai")]
    [InlineData("mere laptop mein kitni memory hai")]
    [InlineData("कितनी मेमोरी है")]
    [InlineData("मेरे लैपटॉप में कितनी मेमोरी उपलब्ध है")]
    public async Task PhysicalMemoryParaphrases_ClassifyLocallyToGetMemoryInfo(string text)
    {
        var result = await Classify(text, Guid.NewGuid());

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.GetMemoryInfo, result.CapabilityId);
        Assert.False(result.IsAiClassified);
    }

    [Theory]
    [InlineData("what did I ask you earlier")]
    [InlineData("do you remember what I said")]
    [InlineData("what is memory")]
    public async Task ConversationalMemory_IsNotReadAsPhysicalMemory(string text)
    {
        var result = await Classify(text, Guid.NewGuid());

        Assert.NotEqual(CapabilityId.GetMemoryInfo, result.CapabilityId);
    }

    [Fact]
    public async Task RememberRequest_IsNotPhysicalMemory()
    {
        var result = await Classify("Remember, for this session, that the test code is blue.", Guid.NewGuid());

        Assert.Equal(CapabilityId.CreateQuickNote, result.CapabilityId);
    }

    [Fact]
    public void CheckMyMemoryAndEnoughRam_BuildsReadThenAssessmentBinding()
    {
        var structure = CompoundCommandParser.ParseStructure("Check my memory and tell me if I have enough RAM");

        var read = Assert.Single(structure.RequiredReads);
        Assert.Equal(CapabilityId.GetMemoryInfo, read.CapabilityId);
        Assert.False(read.Unresolved);
        var assessment = Assert.Single(structure.ResponseRequirements, r => r.Kind == RequestRequirementKind.Assessment);
        Assert.Equal([read.Id], assessment.InputRequirementIds);
        Assert.False(assessment.Unresolved);
        Assert.False(structure.HasUnresolvedClause);
    }

    [Theory]
    [InlineData("Do I have enough RAM?")]
    [InlineData("Is my RAM sufficient for multitasking?")]
    [InlineData("Kya RAM kaafi hai multitasking ke liye?")]
    public void SufficiencyQuestions_BindAssessmentToMemoryRead(string text)
    {
        var structure = CompoundCommandParser.ParseStructure(text);

        var assessment = Assert.Single(structure.ResponseRequirements, r => r.Kind == RequestRequirementKind.Assessment);
        Assert.False(assessment.Unresolved);
        var read = Assert.Single(structure.RequiredReads);
        Assert.Equal(CapabilityId.GetMemoryInfo, read.CapabilityId);
        Assert.Equal([read.Id], assessment.InputRequirementIds);
    }

    [Theory]
    [InlineData("Do I have enough RAM?")]
    [InlineData("Check my memory and tell me if I have enough RAM")]
    public async Task SufficiencyRequests_ClassifyAsLocalCompoundMemoryRead(string text)
    {
        var result = await Classify(text, Guid.NewGuid());

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.GetMemoryInfo, result.CapabilityId);
        Assert.True(result.IsLocalCompound);
    }

    [Fact]
    public void PlainMemoryRead_IsNotAssessment()
    {
        var structure = CompoundCommandParser.ParseStructure("Kitni RAM hai");

        Assert.DoesNotContain(structure.Requirements, r => r.IsResponseRequirement);
        Assert.Equal(CapabilityId.GetMemoryInfo, Assert.Single(structure.RequiredReads).CapabilityId);
    }
}
