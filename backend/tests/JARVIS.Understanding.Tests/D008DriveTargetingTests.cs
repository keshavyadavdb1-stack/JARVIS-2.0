using JARVIS.Contracts.Capabilities;
using JARVIS.Understanding;

namespace JARVIS.Understanding.Tests;

public sealed class D008DriveTargetingTests
{
    private static Dictionary<string, object> GetDiskArgs(string text)
    {
        var match = DeterministicCommandMatcher.TryMatch(text);
        Assert.NotNull(match);
        Assert.Equal("GetDiskInfo", match!.IntentName);
        Assert.Equal(CapabilityId.GetDiskInfo, match.CapabilityId);
        return match.Entities;
    }

    [Theory]
    [InlineData("How much space is available on D drive?", "D:")]
    [InlineData("D drive mein kitni space hai?", "D:")]
    [InlineData("Show storage usage for drive D only.", "D:")]
    [InlineData("D: drive free space", "D:")]
    [InlineData("space on d:", "D:")]
    [InlineData("डी ड्राइव में कितनी जगह है?", "D:")]
    [InlineData("Check disk space on Z drive", "Z:")]
    public void SingleDrive_IsExtractedAcrossEnglishHindiHinglish(string text, string expected)
    {
        var args = GetDiskArgs(text);
        Assert.Equal(expected, args["drive"]);
        Assert.False(args.ContainsKey("drives"));
    }

    [Theory]
    [InlineData("Check C and D drive storage.", new[] { "C:", "D:" })]
    [InlineData("C aur D drive space", new[] { "C:", "D:" })]
    [InlineData("Show drives C: and D:", new[] { "C:", "D:" })]
    public void MultipleDrives_AreExtractedInRequestedOrder(string text, string[] expected)
    {
        var args = GetDiskArgs(text);
        Assert.False(args.ContainsKey("drive"));
        Assert.Equal(expected, Assert.IsType<string[]>(args["drives"]));
    }

    [Fact]
    public void Exclusion_AllDrivesExceptC_IsExtracted()
    {
        var args = GetDiskArgs("Show all drives except C.");
        Assert.Equal(["C:"], Assert.IsType<string[]>(args["excludeDrives"]));
        Assert.False(args.ContainsKey("drive"));
        Assert.False(args.ContainsKey("drives"));
    }

    [Fact]
    public void Exclusion_HinglishPostposition_IsExtracted()
    {
        var args = GetDiskArgs("C ke alawa sabhi drives dikhao");
        Assert.Equal(["C:"], Assert.IsType<string[]>(args["excludeDrives"]));
    }

    [Theory]
    [InlineData("show my disk space")]
    [InlineData("disk usage")]
    [InlineData("Show all drives")]
    [InlineData("give me storage info")]
    public void UnrestrictedDiskRequest_KeepsEmptyArguments(string text)
    {
        var args = GetDiskArgs(text);
        Assert.Empty(args);
    }

    [Fact]
    public void ExistingIndirectAiPhrase_RemainsNonDeterministic()
    {
        Assert.Null(DeterministicCommandMatcher.TryMatch("Show me how full my C drive is"));
    }

    [Theory]
    [InlineData("How much space is on the first drive?")]
    [InlineData("Show space on drive 1")]
    [InlineData("How much space is on the drive?")]
    public void AmbiguousDriveReference_RequestsClarificationWithoutDispatch(string text)
    {
        var match = DeterministicCommandMatcher.TryMatch(text);
        Assert.NotNull(match);
        Assert.Equal("DriveReferenceAmbiguous", match!.IntentName);
        Assert.True(match.CapabilityId.IsEmpty);
        Assert.False(string.IsNullOrWhiteSpace(match.Entities["message"]?.ToString()));
    }

    [Theory]
    [InlineData("d", "D:")]
    [InlineData("D", "D:")]
    [InlineData("D:", "D:")]
    [InlineData("D:\\", "D:")]
    [InlineData("D:/", "D:")]
    [InlineData("D drive", "D:")]
    [InlineData("drive D", "D:")]
    public void DriveLabels_AreNormalized(string input, string expected)
    {
        Assert.Equal(expected, DriveLabel.Normalize(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData("AB")]
    [InlineData("D:\\folder")]
    [InlineData("not a drive")]
    public void NonDriveLabels_DoNotNormalize(string input)
    {
        Assert.Null(DriveLabel.Normalize(input));
    }

    [Fact]
    public void DriveList_IsNotSplitAsACompoundCommand()
    {
        Assert.False(CompoundCommandParser.IsCompoundCommand("Check C and D drive storage."));
        Assert.Null(CompoundCommandParser.TrySplitActionable("Check C and D drive storage."));
    }

    [Fact]
    public void Comparison_OfExplicitDrives_ProducesTwoScopedReads()
    {
        var structure = CompoundCommandParser.ParseStructure("C aur D mein kis drive mein zyada free space hai?");
        var comparison = Assert.Single(structure.Requirements, r => r.Kind == RequestRequirementKind.Comparison);
        Assert.False(comparison.Unresolved);
        Assert.Equal(2, comparison.InputRequirementIds.Count);
        var reads = structure.Requirements.Where(r => r.Kind == RequestRequirementKind.InformationRead).ToArray();
        Assert.Equal(2, reads.Length);
        Assert.All(reads, read => Assert.Equal(CapabilityId.GetDiskInfo, read.Match!.CapabilityId));
        Assert.Contains(reads, read => Equals(read.Match!.Entities["drive"], "C:"));
        Assert.Contains(reads, read => Equals(read.Match!.Entities["drive"], "D:"));
    }

    [Fact]
    public void Ranking_AllDrives_IsEvaluatedByResultReasoning()
    {
        var structure = CompoundCommandParser.ParseStructure("Which available drive has the most free space?");
        var ranking = Assert.Single(structure.Requirements, r => r.Kind == RequestRequirementKind.Ranking);
        Assert.False(ranking.HandledByCapability);
        Assert.NotEmpty(ranking.InputRequirementIds);
    }

    [Fact]
    public void Ranking_Subset_KeepsRequestedDriveScopeOnTheRead()
    {
        var structure = CompoundCommandParser.ParseStructure("Which of C and D has the most free space?");
        var ranking = Assert.Single(structure.Requirements, r => r.Kind == RequestRequirementKind.Ranking);
        Assert.False(ranking.HandledByCapability);
        var read = Assert.Single(structure.Requirements, r => r.Kind == RequestRequirementKind.InformationRead);
        Assert.Equal(["C:", "D:"], Assert.IsType<string[]>(read.Match!.Entities["drives"]));
    }

    [Fact]
    public void Filtering_DriveThreshold_ProducesResolvedRead()
    {
        var structure = CompoundCommandParser.ParseStructure("Show drives with free space over 100 GB");
        var filtering = Assert.Single(structure.Requirements, r => r.Kind == RequestRequirementKind.Filtering);
        Assert.False(filtering.Unresolved);
        var read = Assert.Single(structure.Requirements, r => r.Kind == RequestRequirementKind.InformationRead);
        Assert.Equal(CapabilityId.GetDiskInfo, read.Match!.CapabilityId);
    }

    [Fact]
    public void Filtering_DriveLabel_ProducesScopedRead()
    {
        var structure = CompoundCommandParser.ParseStructure("filter drives to only D");
        var read = Assert.Single(structure.Requirements, r => r.Kind == RequestRequirementKind.InformationRead);
        Assert.Equal("D:", read.Match!.Entities["drive"]);
        Assert.Contains(structure.Requirements, r => r.Kind == RequestRequirementKind.Filtering && !r.Unresolved);
    }
}
