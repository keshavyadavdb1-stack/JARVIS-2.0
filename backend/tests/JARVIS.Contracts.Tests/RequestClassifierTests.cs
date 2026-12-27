using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Contracts.Tests;

/// <summary>
/// Fake IEntityContextTracker — returns empty context, no-ops for track/clear.
/// Allows RequestClassifier tests to run without a real entity tracking stack.
/// </summary>
internal sealed class FakeEntityContextTracker : IEntityContextTracker
{
    public Task TrackEntityAsync(
        Guid sessionId,
        JARVIS.Contracts.Capabilities.CapabilityId capabilityId,
        object? outputPayload,
        JARVIS.Contracts.Common.CorrelationId correlationId,
        CancellationToken ct = default) => Task.CompletedTask;

    public IReadOnlyList<EntityReference> Query(
        Guid sessionId,
        EntityType? typeFilter = null,
        int limit = 5) => Array.Empty<EntityReference>();

    public void ClearSession(Guid sessionId) { }
}

/// <summary>
/// Unit tests for RequestClassifier — stateless, ≤10ms deterministic classification.
/// </summary>
public sealed class RequestClassifierTests
{
    private readonly IRequestClassifier _classifier =
        new RequestClassifier(
            NullLogger<RequestClassifier>.Instance,
            aiIntent: null,
            entityContext: new FakeEntityContextTracker(),
            pronounResolver: new PronounResolver(NullLogger<PronounResolver>.Instance));

    // ── Deterministic commands ────────────────────────────────────────────────

    [Theory]
    [InlineData("set volume to 50")]
    [InlineData("volume to 80")]
    [InlineData("mute")]
    [InlineData("open notepad")]
    [InlineData("launch chrome")]
    [InlineData("set brightness to 70")]
    [InlineData("search for files report.docx")]
    [InlineData("focus chrome")]
    [InlineData("shut down")]
    [InlineData("restart")]
    [InlineData("lock screen")]
    [InlineData("remind me to call John in 30 minutes")]
    [InlineData("system health")]
    [InlineData("list windows")]
    [InlineData("kill notepad")]
    public void DeterministicCommands_ClassifyAsDeterministicCommand(string input)
    {
        var result = _classifier.Classify(input);

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.True(result.Confidence >= 0.9,
            $"Expected confidence >= 0.9 for '{input}', got {result.Confidence}");
    }

    [Theory]
    [InlineData("set volume to 50", "SetSystemVolume")]
    [InlineData("open notepad",     "LaunchApplication")]
    [InlineData("shut down",        "SetPowerState")]
    [InlineData("lock",             "SetPowerState")]
    [InlineData("restart",          "SetPowerState")]
    [InlineData("mute",             "SetSystemVolume")]
    [InlineData("list windows",     "ListOpenWindows")]
    [InlineData("system health",    "GetSystemHealthReport")]
    public void DeterministicCommands_HaveCorrectIntentName(string input, string expectedIntent)
    {
        var result = _classifier.Classify(input);

        Assert.Equal(expectedIntent, result.IntentName);
    }

    // ── Volume: entity extraction ─────────────────────────────────────────────

    [Fact]
    public void VolumeCommand_ExtractsLevelCorrectly()
    {
        var result = _classifier.Classify("set volume to 75");

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.NotNull(result.ExtractedEntities);
        Assert.True(result.ExtractedEntities!.ContainsKey("level"));
    }

    [Fact]
    public void VolumeUp_ExtractsDelta()
    {
        var result = _classifier.Classify("volume up");

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        // Should have a delta or a default level
        Assert.NotNull(result.ExtractedEntities);
    }

    // ── Conversational inputs ─────────────────────────────────────────────────

    [Theory]
    [InlineData("how do I write a Python function")]
    [InlineData("tell me a joke")]
    [InlineData("explain quantum computing")]
    [InlineData("why is the sky blue")]
    [InlineData("who invented electricity")]
    [InlineData("who invented the internet")]
    [InlineData("thanks")]
    [InlineData("hello")]
    public void ConversationalInputs_ClassifyAsConversational(string input)
    {
        var result = _classifier.Classify(input);

        Assert.Equal(RequestType.Conversational, result.RequestType);
    }

    // Weather and time queries are deterministic commands now
    [Theory]
    [InlineData("what is the weather today")]
    [InlineData("what time is it")]
    public void WeatherAndTimeQueries_ClassifyAsDeterministicCommand(string input)
    {
        var result = _classifier.Classify(input);

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
    }

    // ── Actionable ambiguous ──────────────────────────────────────────────────

    [Theory]
    [InlineData("summarize my emails from today")]
    [InlineData("draft a reply to John")]
    [InlineData("create a shopping list")]
    [InlineData("write a Python script to rename files")]
    [InlineData("translate this paragraph to Spanish")]
    public void ActionableInputs_ClassifyAsActionableAmbiguous(string input)
    {
        var result = _classifier.Classify(input);

        Assert.Equal(RequestType.ActionableAmbiguous, result.RequestType);
    }

    // ── Invariants ────────────────────────────────────────────────────────────

    [Fact]
    public void Classify_NeverThrows_OnAnyInput()
    {
        var inputs = new[]
        {
            "", " ", "!@#$%", "a", "the",
            new string('x', 1000),
            "open open open open open",
            "at"
        };

        foreach (var input in inputs)
        {
            var ex = Record.Exception(() => _classifier.Classify(input));
            Assert.Null(ex);
        }
    }

    [Fact]
    public void Classify_EmptyInput_ReturnsConversational()
    {
        var result = _classifier.Classify(string.Empty);
        Assert.Equal(RequestType.Conversational, result.RequestType);
    }

    [Fact]
    public void Classify_AlwaysReturnsCorrelationId()
    {
        var result = _classifier.Classify("set volume 50");
        Assert.NotEqual(default, result.CorrelationId);
    }

    [Fact]
    public void Classify_ConfidenceAlwaysBetweenZeroAndOne()
    {
        var inputs = new[] { "set volume 50", "hello", "write me a poem", "??" };
        foreach (var input in inputs)
        {
            var result = _classifier.Classify(input);
            Assert.InRange(result.Confidence, 0.0, 1.0);
        }
    }

    // ── Reminder extraction ───────────────────────────────────────────────────

    [Fact]
    public void ReminderCommand_ExtractsMessageAndTime()
    {
        var result = _classifier.Classify("remind me to take medicine in 30 minutes");

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal("CreateReminder", result.IntentName);
        Assert.NotNull(result.ExtractedEntities);

        // Should have either fireAtUtc or delayMinutes
        bool hasTime = result.ExtractedEntities!.ContainsKey("fireAtUtc") ||
                       result.ExtractedEntities.ContainsKey("delayMinutes");
        Assert.True(hasTime, "Reminder should have time argument");
    }

    // A command that merely starts or ends with a small-talk word is still a command
    // ("type hello" used to be treated as a greeting, so "open notepad and type hello" never typed).
    [Theory]
    [InlineData("type hello", "TypeText")]
    [InlineData("turn up the volume thanks", "SetSystemVolume")]
    [InlineData("type ok", "TypeText")]
    public async Task CommandEndingWithSmallTalkWord_IsStillACommand(string input, string intent)
    {
        var sessionRef = new SessionContextReference(Guid.NewGuid(), JARVIS.Contracts.Common.CorrelationId.New());
        var result = await _classifier.ClassifyAsync(input, sessionRef, CancellationToken.None);
        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(intent, result.IntentName);
    }

    [Theory]
    [InlineData("thanks")]
    [InlineData("ok")]
    [InlineData("hello there")]
    [InlineData("thank you so much")]
    public async Task SmallTalk_StaysConversational(string input)
    {
        var sessionRef = new SessionContextReference(Guid.NewGuid(), JARVIS.Contracts.Common.CorrelationId.New());
        var result = await _classifier.ClassifyAsync(input, sessionRef, CancellationToken.None);
        Assert.Equal(RequestType.Conversational, result.RequestType);
    }

    // A multi-step command whose whole text matches no pattern still runs step by step
    // (it went to the AI planner) when its first step is a known command.
    [Theory]
    [InlineData("turn off wifi and turn on bluetooth", "SetRadioState")]
    [InlineData("close notepad, calculator and paint", "CloseWindow")]
    [InlineData("press ctrl+c and then open notepad and press ctrl+v", "SendKeyboardShortcut")]
    public async Task CompoundWithKnownFirstStep_IsDeterministic(string input, string firstIntent)
    {
        var sessionRef = new SessionContextReference(Guid.NewGuid(), JARVIS.Contracts.Common.CorrelationId.New());
        var result = await _classifier.ClassifyAsync(input, sessionRef, CancellationToken.None);
        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(firstIntent, result.IntentName);
    }
}
