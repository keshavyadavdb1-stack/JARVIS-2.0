using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

/// <summary>Phase 4B: one shared reading of clauses, roles, negation, ordering and modifiers.</summary>
public class Phase4BRequestStructureTests
{
    private static readonly RequestClassifier Classifier = new(NullLogger<RequestClassifier>.Instance);

    private static string[] Intents(string text) =>
        CompoundCommandParser.TrySplitActionable(text)?.Segments
            .Select(segment => DeterministicCommandMatcher.TryMatch(segment)?.IntentName ?? $"?{segment}")
            .ToArray() ?? [];

    [Fact]
    public void SharedModifierDoesNotBecomeATarget()
    {
        const string text = "Tell me the time, CPU usage and available RAM together.";
        RequestStructure structure = CompoundCommandParser.ParseStructure(text);
        Assert.Contains("together", structure.Modifiers);
        Assert.Equal(["GetCurrentTime", "GetCpuInfo", "GetMemoryInfo"], Intents(text));
        var classified = Classifier.Classify(text);
        Assert.Equal((RequestType.DeterministicCommand, true), (classified.RequestType, classified.IsLocalCompound));
    }

    [Fact]
    public void BeforeOrderingRunsTheMainActionFirst()
    {
        const string text = "Before opening Notepad, tell me the current time.";
        RequestStructure structure = CompoundCommandParser.ParseStructure(text);
        var ordering = Assert.Single(structure.Ordering);
        Assert.Equal((0, 1, "before"), (ordering.EarlierIndex, ordering.LaterIndex, ordering.Kind));
        Assert.Equal(["GetCurrentTime", "LaunchApplication"],
            structure.Clauses.Select(clause => clause.Match?.IntentName ?? "?").ToArray());
        Assert.Equal(["GetCurrentTime", "LaunchApplication"], Intents(text));
    }

    [Fact]
    public void DiscourseMarkerIsNotAnActionOrATarget()
    {
        const string text = "Actually, open Notepad instead.";
        RequestStructure structure = CompoundCommandParser.ParseStructure(text);
        Assert.NotNull(structure.DiscoursePrefix);
        Assert.Null(CompoundCommandParser.TrySplitActionable(text));
        var classified = Classifier.Classify(text);
        Assert.Equal((RequestType.DeterministicCommand, "LaunchApplication"),
            (classified.RequestType, classified.IntentName));
    }

    [Fact]
    public void WithoutClauseIsAScopedConstraintNotAnAction()
    {
        const string text = "Tell me the time without launching any application.";
        RequestStructure structure = CompoundCommandParser.ParseStructure(text);
        var constraint = Assert.Single(structure.NegativeConstraints);
        Assert.True(constraint.Prohibits(CapabilityId.LaunchApplication,
            new Dictionary<string, object> { ["appIdentifier"] = "Calculator" }));
        Assert.False(constraint.Prohibits(CapabilityId.GetCurrentTime, null));
        Assert.False(CompoundCommandParser.HasConditionalLimit(text));
        var segments = CompoundCommandParser.TrySplitActionable(text)!.Segments;
        Assert.Equal(2, segments.Count);
        Assert.Equal("GetCurrentTime", DeterministicCommandMatcher.TryMatch(segments[0])?.IntentName);
        var classified = Classifier.Classify(text);
        Assert.Equal((RequestType.DeterministicCommand, true),
            (classified.RequestType, classified.IsLocalCompound));
    }

    [Fact]
    public void HindiCoordinationKeepsTheNegativeClauseSeparate()
    {
        const string text = "Calculator kholo, lekin Notepad mat kholna.";
        RequestStructure structure = CompoundCommandParser.ParseStructure(text);
        Assert.Equal(2, structure.Clauses.Count);
        Assert.Equal(RequestClauseRole.NegativeConstraint, structure.Clauses[1].Role);
        var constraint = Assert.Single(structure.NegativeConstraints);
        Assert.True(constraint.Prohibits(CapabilityId.LaunchApplication,
            new Dictionary<string, object> { ["appIdentifier"] = "Notepad" }));
        Assert.False(constraint.Prohibits(CapabilityId.LaunchApplication,
            new Dictionary<string, object> { ["appIdentifier"] = "Calculator" }));
        var classified = Classifier.Classify(text);
        Assert.Equal((RequestType.DeterministicCommand, "LaunchApplication", true),
            (classified.RequestType, classified.IntentName, classified.IsLocalCompound));
    }

    [Fact]
    public void ConditionalQueryResolvesItsPronounConstraint()
    {
        const string text = "Check whether Notepad is running without opening it.";
        RequestStructure structure = CompoundCommandParser.ParseStructure(text);
        Assert.Equal(RequestClauseRole.Condition, structure.Clauses[0].Role);
        var constraint = Assert.Single(structure.NegativeConstraints);
        Assert.True(constraint.Prohibits(CapabilityId.LaunchApplication,
            new Dictionary<string, object> { ["appIdentifier"] = "Notepad" }));
        var query = ConditionalCommand.TryParseConditionQuery("Check whether Notepad is running");
        Assert.NotNull(query);
        Assert.True(query!.ReportsCondition);
        Assert.Equal((ConditionKind.AppOpen, false), (query.Condition.Kind, query.Condition.Negated));
        var classified = Classifier.Classify(text);
        Assert.Equal((RequestType.DeterministicCommand, RequestClassifier.ConditionalIntent),
            (classified.RequestType, classified.IntentName));
        string requestText = Assert.IsType<string>(classified.ExtractedEntities["requestText"]!);
        Assert.Equal("check whether notepad is running", requestText.ToLowerInvariant());
    }

    [Fact]
    public void ThenCoordinationRecordsOrdering()
    {
        RequestStructure structure = CompoundCommandParser.ParseStructure("Open Calculator and then minimize it.");
        var ordering = Assert.Single(structure.Ordering);
        Assert.Equal((0, 1, "then"), (ordering.EarlierIndex, ordering.LaterIndex, ordering.Kind));
        var classified = Classifier.Classify("Open Calculator and then minimize it.");
        Assert.Equal((RequestType.DeterministicCommand, true),
            (classified.RequestType, classified.IsLocalCompound));
    }

    [Fact]
    public void QuotedContentIsNotSplitOrTreatedAsNegation()
    {
        const string text = "create a file \"C:\\tmp\\a, b.txt\" with text \"actually, don't open it\"";
        RequestStructure structure = CompoundCommandParser.ParseStructure(text);
        Assert.Single(structure.Clauses);
        Assert.Empty(structure.NegativeConstraints);
        Assert.Null(structure.DiscoursePrefix);
        var classified = Classifier.Classify(text);
        Assert.Equal((RequestType.DeterministicCommand, "CreateFile"),
            (classified.RequestType, classified.IntentName));
        Assert.Equal("C:\\tmp\\a, b.txt", classified.ExtractedEntities["path"]);
        Assert.Equal("actually, don't open it", classified.ExtractedEntities["content"]);
    }

    [Fact]
    public void UnresolvableProhibitionFailsClosed()
    {
        const string text = "copy each of the files from \"C:\\src\" to \"C:\\dst\" without deleting it";
        RequestStructure structure = CompoundCommandParser.ParseStructure(text);
        var constraint = Assert.Single(structure.NegativeConstraints);
        Assert.True(constraint.Unresolved);
        Assert.True(structure.HasUnresolvedNegativeConstraint);
        Assert.True(constraint.Prohibits(CapabilityId.DeleteFile,
            new Dictionary<string, object> { ["path"] = "C:\\src\\file.txt" }));
    }
}
