using System.Runtime.CompilerServices;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// Unit tests for AICompoundDecomposer - Phase 2 AI-powered compound command decomposition.
/// Tests AI integration, confidence thresholding, timeout handling, and error recovery.
/// </summary>
public sealed class AICompoundDecomposerTests
{
    private readonly FakeAIGateway _fakeAI;
    private readonly AICompoundDecomposer _decomposer;

    public AICompoundDecomposerTests()
    {
        _fakeAI = new FakeAIGateway();
        _decomposer = new AICompoundDecomposer(
            _fakeAI,
            NullLogger<AICompoundDecomposer>.Instance,
            timeout: TimeSpan.FromSeconds(5)); // Longer timeout for tests
    }

    // ── Basic Functionality ────────────────────────────────────────────────

    [Fact]
    public async Task SimpleCompound_ReturnsSegments()
    {
        // Arrange
        _fakeAI.SetResponse(@"{
            ""is_compound"": true,
            ""segments"": [""open chrome"", ""maximize it""],
            ""coordination_type"": ""and"",
            ""confidence"": 0.95,
            ""reasoning"": ""Two distinct actions""
        }");

        // Act
        var result = await _decomposer.TryDecomposeAsync("open chrome and maximize it");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(2, result.Segments.Length);
        Assert.Equal("open chrome", result.Segments[0]);
        Assert.Equal("maximize it", result.Segments[1]);
        Assert.Equal("and", result.CoordinationType);
        Assert.Equal(0.95, result.Confidence);
    }

    [Fact]
    public async Task SingleCommand_ReturnsNull()
    {
        // Arrange
        _fakeAI.SetResponse(@"{
            ""is_compound"": false,
            ""segments"": [],
            ""coordination_type"": """",
            ""confidence"": 0.98,
            ""reasoning"": ""Single action request""
        }");

        // Act
        var result = await _decomposer.TryDecomposeAsync("open chrome");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task EmptyInput_ReturnsNull()
    {
        // Act
        var result1 = await _decomposer.TryDecomposeAsync("");
        var result2 = await _decomposer.TryDecomposeAsync("   ");
        var result3 = await _decomposer.TryDecomposeAsync(null!);

        // Assert
        Assert.Null(result1);
        Assert.Null(result2);
        Assert.Null(result3);
    }

    // ── Confidence Thresholding ────────────────────────────────────────────

    [Fact]
    public async Task LowConfidence_ReturnsNull()
    {
        // Arrange - confidence 0.70 (below 0.85 threshold)
        _fakeAI.SetResponse(@"{
            ""is_compound"": true,
            ""segments"": [""open chrome"", ""go to google""],
            ""coordination_type"": ""and"",
            ""confidence"": 0.70,
            ""reasoning"": ""Uncertain decomposition""
        }");

        // Act
        var result = await _decomposer.TryDecomposeAsync("open chrome and go to google");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task ExactThresholdConfidence_ReturnsSegments()
    {
        // Arrange - confidence exactly 0.85
        _fakeAI.SetResponse(@"{
            ""is_compound"": true,
            ""segments"": [""open notepad"", ""save file""],
            ""coordination_type"": ""then"",
            ""confidence"": 0.85,
            ""reasoning"": ""Threshold confidence""
        }");

        // Act
        var result = await _decomposer.TryDecomposeAsync("open notepad then save file");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(2, result.Segments.Length);
    }

    [Fact]
    public async Task HighConfidence_ReturnsSegments()
    {
        // Arrange - confidence 0.99
        _fakeAI.SetResponse(@"{
            ""is_compound"": true,
            ""segments"": [""launch calculator"", ""maximize window""],
            ""coordination_type"": ""and"",
            ""confidence"": 0.99,
            ""reasoning"": ""Very confident decomposition""
        }");

        // Act
        var result = await _decomposer.TryDecomposeAsync("launch calculator and maximize window");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(0.99, result.Confidence);
    }

    // ── Segment Count Validation ───────────────────────────────────────────

    [Fact]
    public async Task TwoSegments_Valid()
    {
        // Arrange
        _fakeAI.SetResponse(@"{
            ""is_compound"": true,
            ""segments"": [""open chrome"", ""go to google""],
            ""coordination_type"": ""and"",
            ""confidence"": 0.90
        }");

        // Act
        var result = await _decomposer.TryDecomposeAsync("open chrome and go to google");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(2, result.Segments.Length);
    }

    [Fact]
    public async Task FiveSegments_Valid()
    {
        // Arrange
        _fakeAI.SetResponse(@"{
            ""is_compound"": true,
            ""segments"": [""open chrome"", ""maximize it"", ""go to google"", ""search cats"", ""click first result""],
            ""coordination_type"": ""and"",
            ""confidence"": 0.92
        }");

        // Act
        var result = await _decomposer.TryDecomposeAsync("complex command");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(5, result.Segments.Length);
    }

    [Fact]
    public async Task OneSegment_Invalid()
    {
        // Arrange - only 1 segment (invalid, need 2-5)
        _fakeAI.SetResponse(@"{
            ""is_compound"": true,
            ""segments"": [""open chrome""],
            ""coordination_type"": ""and"",
            ""confidence"": 0.95
        }");

        // Act
        var result = await _decomposer.TryDecomposeAsync("open chrome");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task SixSegments_Invalid()
    {
        // Arrange - 6 segments (exceeds max of 5)
        _fakeAI.SetResponse(@"{
            ""is_compound"": true,
            ""segments"": [""a"", ""b"", ""c"", ""d"", ""e"", ""f""],
            ""coordination_type"": ""and"",
            ""confidence"": 0.95
        }");

        // Act
        var result = await _decomposer.TryDecomposeAsync("complex command");

        // Assert
        Assert.Null(result);
    }

    // ── JSON Parsing & Error Handling ──────────────────────────────────────

    [Fact]
    public async Task InvalidJSON_HandlesGracefully()
    {
        // Arrange
        _fakeAI.SetResponse("This is not JSON at all!");

        // Act
        var result = await _decomposer.TryDecomposeAsync("open chrome and maximize it");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task MalformedJSON_HandlesGracefully()
    {
        // Arrange
        _fakeAI.SetResponse(@"{""is_compound"": true, ""segments"": [""incomplete");

        // Act
        var result = await _decomposer.TryDecomposeAsync("open chrome and maximize it");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task MarkdownCodeBlock_ExtractsJSON()
    {
        // Arrange - AI wraps JSON in markdown code block
        _fakeAI.SetResponse(@"```json
{
    ""is_compound"": true,
    ""segments"": [""open chrome"", ""maximize it""],
    ""coordination_type"": ""and"",
    ""confidence"": 0.95,
    ""reasoning"": ""Two actions""
}
```");

        // Act
        var result = await _decomposer.TryDecomposeAsync("open chrome and maximize it");

        // Assert
        Assert.NotNull(result);
        Assert.Equal(2, result.Segments.Length);
    }

    [Fact]
    public async Task MissingIsCompound_ReturnsNull()
    {
        // Arrange
        _fakeAI.SetResponse(@"{
            ""segments"": [""open chrome"", ""maximize it""],
            ""confidence"": 0.95
        }");

        // Act
        var result = await _decomposer.TryDecomposeAsync("open chrome and maximize it");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task MissingSegments_ReturnsNull()
    {
        // Arrange
        _fakeAI.SetResponse(@"{
            ""is_compound"": true,
            ""confidence"": 0.95
        }");

        // Act
        var result = await _decomposer.TryDecomposeAsync("open chrome and maximize it");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task MissingConfidence_ReturnsNull()
    {
        // Arrange
        _fakeAI.SetResponse(@"{
            ""is_compound"": true,
            ""segments"": [""open chrome"", ""maximize it""]
        }");

        // Act
        var result = await _decomposer.TryDecomposeAsync("open chrome and maximize it");

        // Assert
        Assert.Null(result);
    }

    // ── Timeout Handling ───────────────────────────────────────────────────

    [Fact]
    public async Task Timeout_ReturnsNull()
    {
        // Arrange
        var shortTimeoutDecomposer = new AICompoundDecomposer(
            _fakeAI,
            NullLogger<AICompoundDecomposer>.Instance,
            timeout: TimeSpan.FromMilliseconds(50));

        _fakeAI.SetDelay(TimeSpan.FromSeconds(10)); // Delay exceeds timeout

        // Act
        var result = await shortTimeoutDecomposer.TryDecomposeAsync("open chrome and maximize it");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        // Arrange
        using var cts = new CancellationTokenSource();
        cts.Cancel(); // Pre-cancelled

        // Act & Assert
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await _decomposer.TryDecomposeAsync("open chrome", cts.Token));
    }

    // ── Natural Language Variations ────────────────────────────────────────

    [Theory]
    [InlineData("open notepad then maximize the window")]
    [InlineData("could you please open chrome and go to google")]
    [InlineData("take a screenshot and email it to john")]
    [InlineData("launch calculator then add five plus three")]
    [InlineData("show desktop and then open file explorer")]
    public async Task NaturalLanguageVariations_Decomposes(string input)
    {
        // Arrange
        _fakeAI.SetResponse(@"{
            ""is_compound"": true,
            ""segments"": [""action 1"", ""action 2""],
            ""coordination_type"": ""then"",
            ""confidence"": 0.92,
            ""reasoning"": ""Natural language compound""
        }");

        // Act
        var result = await _decomposer.TryDecomposeAsync(input);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(2, result.Segments.Length);
        Assert.True(result.Confidence >= 0.85);
    }

    // ── Optional Fields ────────────────────────────────────────────────────

    [Fact]
    public async Task MissingCoordinationType_DefaultsToAnd()
    {
        // Arrange
        _fakeAI.SetResponse(@"{
            ""is_compound"": true,
            ""segments"": [""open chrome"", ""maximize it""],
            ""confidence"": 0.95
        }");

        // Act
        var result = await _decomposer.TryDecomposeAsync("open chrome and maximize it");

        // Assert
        Assert.NotNull(result);
        Assert.Equal("and", result.CoordinationType);
    }

    [Fact]
    public async Task MissingReasoning_IsNull()
    {
        // Arrange
        _fakeAI.SetResponse(@"{
            ""is_compound"": true,
            ""segments"": [""open chrome"", ""maximize it""],
            ""coordination_type"": ""and"",
            ""confidence"": 0.95
        }");

        // Act
        var result = await _decomposer.TryDecomposeAsync("open chrome and maximize it");

        // Assert
        Assert.NotNull(result);
        Assert.Null(result.Reasoning);
    }

    [Fact]
    public async Task WithReasoning_Preserved()
    {
        // Arrange
        _fakeAI.SetResponse(@"{
            ""is_compound"": true,
            ""segments"": [""open chrome"", ""maximize it""],
            ""coordination_type"": ""and"",
            ""confidence"": 0.95,
            ""reasoning"": ""Clear sequential actions with coordination""
        }");

        // Act
        var result = await _decomposer.TryDecomposeAsync("open chrome and maximize it");

        // Assert
        Assert.NotNull(result);
        Assert.Equal("Clear sequential actions with coordination", result.Reasoning);
    }
}

/// <summary>
/// Fake AI gateway for testing AICompoundDecomposer without real AI calls.
/// </summary>
internal sealed class FakeAIGateway : IGenerate
{
    private string _response = "{}";
    private TimeSpan _delay = TimeSpan.Zero;

    public void SetResponse(string jsonResponse)
    {
        _response = jsonResponse;
    }

    public void SetDelay(TimeSpan delay)
    {
        _delay = delay;
    }

    public async IAsyncEnumerable<GenerationFragment> GenerateStreamAsync(
        GenerationRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested(); // Check cancellation immediately
        
        if (_delay > TimeSpan.Zero)
            await Task.Delay(_delay, ct);

        yield return new GenerationFragment
        {
            Kind = GenerationFragmentKind.FinalResult,
            FinalResult = new GenerationResult
            {
                FullText = _response,
                ProviderUsed = "fake-provider",
                TotalTokensConsumed = 50,
                FallbackOccurred = false
            }
        };
    }
}
