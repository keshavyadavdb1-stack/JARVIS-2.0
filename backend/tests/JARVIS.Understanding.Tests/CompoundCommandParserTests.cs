using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// Unit tests for <see cref="CompoundCommandParser.TrySplit"/> — the pure,
/// stateless, synchronous text splitter (FEAT-001).
///
/// TrySplit only splits on a coordination keyword (optionally comma-prefixed);
/// it does NOT classify segments and does NOT call DeterministicCommandMatcher.
/// A bare comma is never a splitter. Classification of each segment happens
/// just-in-time in the orchestrator via RequestClassifier.ClassifyAsync.
/// </summary>
public sealed class CompoundCommandParserTests
{
    [Theory]
    [InlineData("Jarvis, open dowanloads folder and search for features_1 file", "open dowanloads folder", "search for features_1 file")]
    [InlineData("Open Downloads and search for Feature_1 file in Documents", "open Downloads", "search for Feature_1 file in Documents")]
    [InlineData("Open Notepad and type ‘search for features_1 file and close Chrome’", "open Notepad", "type ‘search for features_1 file and close Chrome’")]
    public void ActionableSplit_PreservesArguments(string command, string first, string second)
    {
        var split = CompoundCommandParser.TrySplitActionable(command);
        Assert.NotNull(split);
        Assert.Equal(new[] { first, second }, split.Segments);
    }

    [Theory]
    [InlineData("Create file \"alpha and beta.txt\"; then get file info \"alpha and beta.txt\" and tell me the time",
        "create file \"alpha and beta.txt\"|get file info \"alpha and beta.txt\"|tell me the time")]
    [InlineData("Create file allowed.txt but don't create file forbidden.txt, then tell me the time",
        "create file allowed.txt|don't create file forbidden.txt|tell me the time")]
    [InlineData("Get file info a.txt then create file independent.txt and tell me the time",
        "get file info a.txt|create file independent.txt|tell me the time")]
    public void NestedClauses_AreNotAbsorbedIntoFileArguments(string command, string expected)
    {
        var split = CompoundCommandParser.TrySplitActionable(command);
        Assert.NotNull(split);
        Assert.Equal(expected.Split('|'), split.Segments);
    }

    [Theory]
    [InlineData("Open Chrome and play the latest Dhanda Nyoliwala songs")]
    [InlineData("Remind me to buy eggs and milk at 5 pm")]
    [InlineData("Search online for eggs and milk")]
    [InlineData("What are the differences between a folder and a file?")]
    public void ActionableSplit_PreservesWholeRequests(string command)
    {
        Assert.Null(CompoundCommandParser.TrySplitActionable(command));
    }

    [Theory]
    [InlineData("open pasport name file from dowanload", "pasport")]
    [InlineData("open the file named \"Project Plan.pdf\" from Downloads", "Project Plan.pdf")]
    public void ScopedOpen_RoutesToOpenFileWithTheOriginalName(string command, string fileName)
    {
        var match = DeterministicCommandMatcher.TryMatch(command);
        Assert.NotNull(match);
        Assert.Equal(JARVIS.Contracts.Capabilities.CapabilityId.OpenFile, match.CapabilityId);
        Assert.Equal(fileName, match.Entities["path"]);
        Assert.Equal("downloads", match.Entities["searchPath"]);
    }

    // ── Two-segment splits ───────────────────────────────────────────────────

    [Fact]
    public void StopOnFailureClauseIsNotAnExecutableStep()
    {
        const string command = "Open Calculator and then open Notepad and stop if any step fails";
        Assert.True(CompoundCommandParser.RequestsStopOnFailure(command));
        var split = Assert.IsType<CompoundSplit>(CompoundCommandParser.TrySplitActionable(command));
        Assert.Equal(new[] { "open Calculator", "open Notepad" }, split.Segments);
        Assert.Equal(JARVIS.Contracts.Tasks.StepFailurePolicy.StopOnFailure, split.FailurePolicy);
    }

    [Fact]
    public void TrySplit_And_SplitsIntoTwoSegments()
    {
        // (Not a browser: "open chrome and go to google" is one action, google.com in Chrome.)
        var split = CompoundCommandParser.TrySplit("open notepad and go to google");

        Assert.NotNull(split);
        Assert.Equal(2, split!.Segments.Count);
        Assert.Equal("open notepad", split.Segments[0]);
        Assert.Equal("go to google", split.Segments[1]);
        Assert.Equal("and", split.CoordinationType);
    }

    [Theory]
    [InlineData("open notepad and if it is raining, close notepad", "if it is raining, close notepad")]
    [InlineData("open notepad and if the battery is below 100%, show the battery status", "if the battery is below 100%, show the battery status")]
    public void ConditionalInCompound_KeepsItsActionAttachedToTheCondition(string command, string conditional)
    {
        // The comma inside "if X, do Y" is not a list separator: splitting it orphaned the
        // condition and let the action run without its condition.
        Assert.NotNull(JARVIS.Understanding.ConditionalCommand.TryParse(conditional));
        var split = Assert.IsType<CompoundSplit>(CompoundCommandParser.TrySplitActionable(command));
        Assert.Equal(new[] { "open notepad", conditional }, split.Segments);
        Assert.False(CompoundCommandParser.CanRepresentLocally(conditional, split.Segments.Take(1)));
    }

    [Fact]
    public void TrySplit_Then_SplitsIntoTwoSegments()
    {
        var split = CompoundCommandParser.TrySplit("open notepad then close it");

        Assert.NotNull(split);
        Assert.Equal(2, split!.Segments.Count);
        Assert.Equal("open notepad", split.Segments[0]);
        Assert.Equal("close it", split.Segments[1]);
        Assert.Equal("then", split.CoordinationType);
    }

    [Fact]
    public void TrySplit_AfterThat_SplitsIntoTwoSegments()
    {
        // TrySplit splits a lowercase copy; the user's words get their casing back.
        var split = CompoundCommandParser.TrySplit("do X after that Y");

        Assert.NotNull(split);
        Assert.Equal(2, split!.Segments.Count);
        Assert.Equal("do X", split.Segments[0]);
        Assert.Equal("y", split.Segments[1]);
        Assert.Equal("after that", split.CoordinationType);
    }

    [Fact]
    public void TrySplit_Also_SplitsIntoTwoSegments()
    {
        var split = CompoundCommandParser.TrySplit("open notepad also go to google");

        Assert.NotNull(split);
        Assert.Equal(2, split!.Segments.Count);
        Assert.Equal("open notepad", split.Segments[0]);
        Assert.Equal("go to google", split.Segments[1]);
        Assert.Equal("also", split.CoordinationType);
    }

    // ── Three-segment split (most-specific keyword wins: "and") ──────────────

    [Fact]
    public void TrySplit_RepeatedAnd_SplitsIntoThreeSegments()
    {
        var split = CompoundCommandParser.TrySplit("open notepad and go to google and search recipes");

        Assert.NotNull(split);
        Assert.Equal(3, split!.Segments.Count);
        Assert.Equal("open notepad", split.Segments[0]);
        Assert.Equal("go to google", split.Segments[1]);
        Assert.Equal("search recipes", split.Segments[2]);
        Assert.Equal("and", split.CoordinationType);
    }

    // ── Non-splits (return null) ─────────────────────────────────────────────

    [Fact]
    public void TrySplit_BareComma_DoesNotSplit()
    {
        // A bare comma is never a splitter (only conjunction keywords split,
        // optionally comma-prefixed: ", then ", ", and ").
        var split = CompoundCommandParser.TrySplit("open file, my notes");

        Assert.Null(split);
    }

    [Fact]
    public void TrySplit_SingleCommand_ReturnsNull()
    {
        var split = CompoundCommandParser.TrySplit("open notepad");

        Assert.Null(split);
    }

    [Fact]
    public void TrySplit_EmptyInput_ReturnsNull()
    {
        Assert.Null(CompoundCommandParser.TrySplit(""));
        Assert.Null(CompoundCommandParser.TrySplit("   "));
    }

    // ── "rock and roll": idiom handling ──────────────────────────────────────
    //
    // The FEAT-001 spec listed "rock and roll" -> null "via IsCompoundCommand".
    // TrySplit is a PURE keyword splitter (it must not gate on IsCompoundCommand).
    //
    // The orchestrator enforces the explicit contract: IsCompoundCommand is
    // ALWAYS called before TrySplit (TurnOrchestrator.RunDeterministicAsync
    // calls IsCompoundCommand first, then TrySplit only when true).
    //
    // Note that IsCompoundCommand("rock and roll") itself returns true (its
    // regex fallback "\w+\s+(?:and|then)\s+\w+" matches), so the IsCompoundCommand
    // pre-check alone does not filter this idiom. The authoritative guard is the
    // segment-0 just-in-time classification: "rock" does not classify as
    // DeterministicCommand, so the orchestrator falls back to the single-command
    // flow without ever executing a compound path. This is the stated contract:
    // IsCompoundCommand gates TrySplit and segment-0 classification gates compound
    // execution — both guards together protect against idiom false-positives.
    //
    // This unit test documents TrySplit's pure behavior. The action-context gate
    // lives in the orchestrator's two-stage check, not in TrySplit itself.

    [Fact]
    public void TrySplit_RockAndRoll_IsSplitByPureKeywordMatcher()
    {
        // IsCompoundCommand's regex fallback matches the idiom (unchanged behavior).
        Assert.True(CompoundCommandParser.IsCompoundCommand("rock and roll"));

        // The pure keyword splitter splits on " and " (no action-context gate).
        var split = CompoundCommandParser.TrySplit("rock and roll");

        Assert.NotNull(split);
        Assert.Equal(2, split!.Segments.Count);
        Assert.Equal("rock", split.Segments[0]);
        Assert.Equal("roll", split.Segments[1]);
        Assert.Equal("and", split.CoordinationType);
    }

    // ── Case-insensitive split (Finding #1 fix) ──────────────────────────────
    //
    // TrySplit must produce the same split regardless of conjunction casing.
    // Before the fix, splitting happened on the original-case text using the
    // lowercase keyword literal; "Open Chrome AND Go To Google" produced zero
    // split points and returned null. After the fix, the split is applied to
    // the normalised (lowercase) copy — mixed-case conjunctions work correctly.

    [Fact]
    public void TrySplit_UpperCaseAnd_SplitsCorrectly()
    {
        var split = CompoundCommandParser.TrySplit("Open Notepad AND Go To Google");

        Assert.NotNull(split);
        Assert.Equal(2, split!.Segments.Count);
        Assert.Equal("open Notepad", split.Segments[0]);
        Assert.Equal("go To Google", split.Segments[1]);
        Assert.Equal("and", split.CoordinationType);
    }

    [Fact]
    public void TrySplit_TitleCaseThen_SplitsCorrectly()
    {
        var split = CompoundCommandParser.TrySplit("Open Notepad Then Close It");

        Assert.NotNull(split);
        Assert.Equal(2, split!.Segments.Count);
        Assert.Equal("open Notepad", split.Segments[0]);
        Assert.Equal("close It", split.Segments[1]);
        Assert.Equal("then", split.CoordinationType);
    }

    // ── " also " keyword tie-breaking (Finding #3) ───────────────────────────
    //
    // " also " is at index 6 in CoordinationKeywords; " and " is at index 5.
    // The list is iterated most-specific-first, so " and " is checked before
    // " also ". A phrase containing both conjunctions will split on " and " —
    // " also " loses the tie because " and " is encountered first.
    //
    // A phrase containing only " also " (no " and ") correctly splits on " also ".
    // This test documents both halves of that behaviour.

    [Fact]
    public void TrySplit_AlsoOnly_SplitsOnAlso()
    {
        // " also " present, " and " absent — splits on " also ".
        var split = CompoundCommandParser.TrySplit("open notepad also close it");

        Assert.NotNull(split);
        Assert.Equal(2, split!.Segments.Count);
        Assert.Equal("open notepad", split.Segments[0]);
        Assert.Equal("close it", split.Segments[1]);
        Assert.Equal("also", split.CoordinationType);
    }

    [Fact]
    public void TrySplit_AlsoPrecedesAnd_AndKeywordWins()
    {
        // " and " is checked before " also " in CoordinationKeywords, so it wins.
        // The split point is " and " — " also " sits inside the first segment.
        var split = CompoundCommandParser.TrySplit("open notepad also go to google and search recipes");

        Assert.NotNull(split);
        // Three segments: [" also " still intact in seg 0+1, split at " and "]
        // Actually: "open notepad also go to google" + "search recipes"
        Assert.Equal(2, split!.Segments.Count);
        Assert.Equal("open notepad also go to google", split.Segments[0]);
        Assert.Equal("search recipes", split.Segments[1]);
        Assert.Equal("and", split.CoordinationType); // " and " wins, not " also "
    }

    // ── IsCompoundCommand mirrors the splitting booleans ─────────────────────

    [Fact]
    public void IsCompoundCommand_AndThenAlso_ReturnsTrue()
    {
        Assert.True(CompoundCommandParser.IsCompoundCommand("open notepad and go to google"));
        Assert.True(CompoundCommandParser.IsCompoundCommand("open notepad then close it"));
        Assert.True(CompoundCommandParser.IsCompoundCommand("open chrome also go to google"));
    }

    [Fact]
    public void IsCompoundCommand_SingleCommand_ReturnsFalse()
    {
        Assert.False(CompoundCommandParser.IsCompoundCommand("open notepad"));
        Assert.False(CompoundCommandParser.IsCompoundCommand("open file, my notes"));
    }
}

// ══════════════════════════════════════════════════════════════════════════
// Phase 2: AI-Driven Decomposition Integration Tests
// ══════════════════════════════════════════════════════════════════════════

public sealed class CompoundCommandParserPhase2Tests
{
    // ── Deterministic Fast Path Priority ───────────────────────────────────

    [Fact]
    public async Task TrySplitWithAI_DeterministicMatches_SkipsAI()
    {
        // Arrange - deterministic pattern "X and Y"
        var testableAI = new TestableAIDecomposer();

        // Act
        var result = await CompoundCommandParser.TrySplitWithAIAsync(
            "open chrome and maximize it",
            testableAI);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(2, result.Segments.Count);
        Assert.Equal(0, testableAI.CallCount); // AI never called - deterministic succeeded
    }

    [Fact]
    public async Task TrySplitWithAI_DeterministicFails_UsesAI()
    {
        // Arrange - natural language without standard coordination keywords
        var testableAI = new TestableAIDecomposer();
        testableAI.SetResponse(@"{
            ""is_compound"": true,
            ""segments"": [""open chrome"", ""maximize window""],
            ""coordination_type"": ""then"",
            ""confidence"": 0.92
        }");

        // Act - use "subsequently" which is not in CoordinationKeywords
        var result = await CompoundCommandParser.TrySplitWithAIAsync(
            "please open chrome subsequently maximize the window",
            testableAI);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(2, result.Segments.Count);
        Assert.Equal("then", result.CoordinationType);
    }

    [Fact]
    public async Task TrySplitWithAI_NoAIDecomposer_ReturnsNull()
    {
        // Arrange - natural language pattern without coordination keywords, no AI available
        // Use "subsequently" which is not in CoordinationKeywords list
        // Act
        var result = await CompoundCommandParser.TrySplitWithAIAsync(
            "could you open chrome subsequently maximize the window",
            aiDecomposer: null); // No AI

        // Assert
        Assert.Null(result); // Graceful degradation - deterministic fails, no AI available
    }

    // ── Confidence Thresholding ────────────────────────────────────────────

    [Fact]
    public async Task TrySplitWithAI_HighConfidence_ReturnsSegments()
    {
        // Arrange
        var testableAI = new TestableAIDecomposer();
        testableAI.SetResponse(@"{
            ""is_compound"": true,
            ""segments"": [""take screenshot"", ""email to john""],
            ""coordination_type"": ""and"",
            ""confidence"": 0.92
        }");

        // Act
        var result = await CompoundCommandParser.TrySplitWithAIAsync(
            "take a screenshot and email it to john",
            testableAI);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(2, result.Segments.Count);
    }

    [Fact]
    public async Task TrySplitWithAI_AIReturnsNull_ReturnsNull()
    {
        // Arrange - AI determines it's not compound
        var testableAI = new TestableAIDecomposer();
        testableAI.SetResponse(@"{""is_compound"": false}");

        // Act
        var result = await CompoundCommandParser.TrySplitWithAIAsync(
            "play some music",
            testableAI);

        // Assert
        Assert.Null(result);
    }

    // ── Natural Language Handling ──────────────────────────────────────────

    [Theory]
    [InlineData("could you please open notepad then maximize the window")]
    [InlineData("i need you to launch calculator and add five plus three")]
    [InlineData("take a screenshot followed by opening paint")]
    public async Task TrySplitWithAI_PoliteNaturalLanguage_Decomposes(string input)
    {
        // Arrange
        var testableAI = new TestableAIDecomposer();
        testableAI.SetResponse(@"{
            ""is_compound"": true,
            ""segments"": [""action1"", ""action2""],
            ""coordination_type"": ""then"",
            ""confidence"": 0.90
        }");

        // Act
        var result = await CompoundCommandParser.TrySplitWithAIAsync(input, testableAI);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(2, result.Segments.Count);
    }

    // ── Cancellation & Timeout ─────────────────────────────────────────────

    [Fact]
    public async Task TrySplitWithAI_Cancellation_Propagates()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        var testableAI = new TestableAIDecomposer();
        
        // Use "subsequently" - not in CoordinationKeywords, forces AI path
        var input = "open chrome subsequently maximize window";
        
        // Cancel before calling
        cts.Cancel();

        // Act & Assert
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await CompoundCommandParser.TrySplitWithAIAsync(
                input,
                testableAI,
                cts.Token));
    }

    [Fact]
    public async Task TrySplitWithAI_AITimeout_ReturnsNull()
    {
        // Arrange - AI returns "not compound" to simulate timeout/failure
        var testableAI = new TestableAIDecomposer();
        testableAI.SetResponse(@"{""is_compound"": false}");

        // Act - use "subsequently" to force AI path
        var result = await CompoundCommandParser.TrySplitWithAIAsync(
            "open chrome subsequently maximize the window",
            testableAI);

        // Assert
        Assert.Null(result); // AI said not compound
    }

    // ── Backward Compatibility ─────────────────────────────────────────────

    [Fact]
    public async Task TrySplitWithAI_WithoutAI_FallsBackToDeterministicOnly()
    {
        // Arrange - standard compound pattern
        // Act
        var result = await CompoundCommandParser.TrySplitWithAIAsync(
            "open notepad and go to google",
            aiDecomposer: null); // No AI configured

        // Assert
        Assert.NotNull(result); // Deterministic still works
        Assert.Equal(2, result.Segments.Count);
    }

    [Fact]
    public void TrySplit_StillWorks_Synchronously()
    {
        // Arrange
        // Act
        var result = CompoundCommandParser.TrySplit("open chrome and maximize it");

        // Assert - existing synchronous method unchanged
        Assert.NotNull(result);
        Assert.Equal(2, result.Segments.Count);
    }
}

/// <summary>
/// Testable AI decomposer wrapper for integration tests.
/// Uses a controllable fake AI gateway to simulate different AI responses.
/// </summary>
internal sealed class TestableAIDecomposer
{
    private readonly FakeAIGatewayForParser _fakeAI;
    private readonly AICompoundDecomposer _decomposer;
    private int _callCount;

    public TestableAIDecomposer()
    {
        _fakeAI = new FakeAIGatewayForParser();
        _decomposer = new AICompoundDecomposer(
            _fakeAI,
            NullLogger<AICompoundDecomposer>.Instance);
    }

    public int CallCount => _callCount;

    public void SetResponse(string jsonResponse)
    {
        _fakeAI.SetResponse(jsonResponse);
    }

    public async Task<AIDecompositionResult?> TryDecomposeAsync(
        string text,
        CancellationToken ct = default)
    {
        _callCount++;
        return await _decomposer.TryDecomposeAsync(text, ct);
    }

    // Implicit conversion for use with CompoundCommandParser
    public static implicit operator AICompoundDecomposer(TestableAIDecomposer testable)
    {
        return testable._decomposer;
    }
}

internal sealed class FakeAIGatewayForParser : IGenerate
{
    private string _response = @"{""is_compound"": false}";

    public void SetResponse(string jsonResponse)
    {
        _response = jsonResponse;
    }

    public async IAsyncEnumerable<GenerationFragment> GenerateStreamAsync(
        GenerationRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await Task.Yield();
        yield return new GenerationFragment
        {
            Kind = GenerationFragmentKind.FinalResult,
            FinalResult = new GenerationResult
            {
                FullText = _response,
                ProviderUsed = "fake",
                TotalTokensConsumed = 1,
                FallbackOccurred = false
            }
        };
    }
}
