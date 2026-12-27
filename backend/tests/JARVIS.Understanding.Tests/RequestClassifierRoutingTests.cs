using System.Runtime.CompilerServices;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// Tests for the Phase 1 AI-first routing change in RequestClassifier.ClassifyAsync().
///
/// Routing order after change:
///   1. Pure conversational pre-filter (greetings / acknowledgements)
///   2. AI semantic classification (primary)
///   3. Deterministic matcher (offline / fallback)
///   4. Question detection / actionable-verb / default (unchanged)
///
/// All tests use fake IGenerate and ICapabilityRegistry — no real AI calls.
/// </summary>
public sealed class RequestClassifierRoutingTests
{
    // ── Shared fakes ──────────────────────────────────────────────────────

    private sealed class FakeRegistry : ICapabilityRegistry
    {
        private readonly IReadOnlyList<CapabilityMetadata> _caps;
        public FakeRegistry(IReadOnlyList<CapabilityMetadata> caps) => _caps = caps;

        public IReadOnlyList<CapabilityMetadata> Discover(
            string? categoryCode = null,
            CapabilityVisibility? visibility = null,
            bool includeDeprecated = false)
        {
            var q = _caps.AsEnumerable();
            if (categoryCode is not null) q = q.Where(m => m.CategoryCode == categoryCode);
            if (visibility is not null)   q = q.Where(m => m.Visibility == visibility);
            return q.ToList();
        }

        public CapabilityMetadata GetMetadata(CapabilityId id) =>
            _caps.First(m => m.CapabilityId == id);

        public bool TryGetMetadata(CapabilityId id, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CapabilityMetadata? metadata)
        {
            metadata = _caps.FirstOrDefault(m => m.CapabilityId == id);
            return metadata is not null;
        }

        public void Register(CapabilityMetadata metadata) { }
    }

    /// <summary>Yields a single canned JSON FinalResult fragment.</summary>
    private sealed class FakeGenerate : IGenerate
    {
        private readonly string _json;
        public int CallCount { get; private set; }

        public FakeGenerate(string json) => _json = json;

        public async IAsyncEnumerable<GenerationFragment> GenerateStreamAsync(
            GenerationRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            CallCount++;
            await Task.CompletedTask;
            yield return new GenerationFragment
            {
                Kind = GenerationFragmentKind.FinalResult,
                FinalResult = new GenerationResult
                {
                    FullText            = _json,
                    ProviderUsed        = "fake",
                    TotalTokensConsumed = 1
                }
            };
        }
    }

    /// <summary>Always throws, simulating a network failure.</summary>
    private sealed class ThrowingGenerate : IGenerate
    {
        public async IAsyncEnumerable<GenerationFragment> GenerateStreamAsync(
            GenerationRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            throw new HttpRequestException("simulated provider failure");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }

    // ── Capability fixtures ───────────────────────────────────────────────

    private static CapabilityMetadata Meta(CapabilityId id, string displayName,
        string category = "SYS", RiskTier risk = RiskTier.Low) => new()
    {
        CapabilityId          = id,
        Version               = SemanticVersion.V1,
        DisplayName           = displayName,
        Description           = $"Test: {displayName}",
        CategoryCode          = category,
        OwnerModuleIdentity   = ModuleIdentity.CapabilityPlatform,
        RiskTier              = risk,
        PermissionScope       = $"TEST.{id.Value}",
        IdempotencyClass      = IdempotencyClass.Idempotent,
        DefaultTimeout        = TimeSpan.FromSeconds(10),
        MaxTimeout            = TimeSpan.FromSeconds(20),
        SupportsCancellation  = true,
        SupportsCompensation  = false,
        FullOfflineSupport    = false,
        Visibility            = CapabilityVisibility.UserInvocable,
        StabilityLevel        = CapabilityStabilityLevel.Stable
    };

    private static readonly IReadOnlyList<CapabilityMetadata> StandardCaps = new[]
    {
        Meta(CapabilityId.SetSystemVolume,    "Set System Volume"),
        Meta(CapabilityId.SetDisplayBrightness, "Set Display Brightness"),
        Meta(CapabilityId.LaunchApplication,  "Launch Application"),
        Meta(CapabilityId.GetCpuInfo,         "Get Cpu Info"),
        Meta(CapabilityId.CheckInternetConnection, "Check Internet Connection", "NET"),
    };

    // Helper: build a RequestClassifier with a given IGenerate fake (or null for no AI)
    private static RequestClassifier MakeClassifier(IGenerate? generate) =>
        new(NullLogger<RequestClassifier>.Instance,
            generate is null
                ? null
                : new AIIntentClassifier(
                    generate,
                    new FakeRegistry(StandardCaps),
                    NullLogger<AIIntentClassifier>.Instance));

    // Helper: high-confidence AI JSON for a given capability display name
    private static string HighConf(string displayName, string argsJson = "{}") =>
        $$$"""{"intent":"{{{displayName}}}","confidence":0.92,"args":{{{argsJson}}},"reasoning":"test"}""";

    private static string LowConf(string displayName) =>
        $$$"""{"intent":"{{{displayName}}}","confidence":0.50,"args":{},"reasoning":"low"}""";

    private static string Conversational() =>
        """{"intent":null,"confidence":0.95,"args":{},"reasoning":"conversational"}""";

    [Fact]
    public async Task FilteredFileCopyGoesToPlanningWhileNamedCopyStaysLocal()
    {
        var classifier = MakeClassifier(null);
        var batch = await classifier.ClassifyAsync(
            """Copy each .txt file from "C:\Users\Test\Input" to "C:\Users\Test\Output", leaving the originals untouched.""");
        var single = await classifier.ClassifyAsync("copy file notes.txt to archive.txt");

        Assert.Equal(RequestType.ActionableAmbiguous, batch.RequestType);
        Assert.Equal(CapabilityId.CopyFile, single.CapabilityId);
    }

    [Theory]
    [InlineData("Find every .txt file in the folder, create the archive folder, then copy each found file into that new folder.")]
    [InlineData("Read this computer's live processor, memory and storage readings and write all those results as a readable report.")]
    public async Task ImperativeWithExplicitOutputReferenceGoesDirectlyToPlanning(string command)
    {
        var classifier = MakeClassifier(new FakeGenerate(HighConf("Get Cpu Info")));

        var result = await classifier.ClassifyAsync(command);

        Assert.Equal(RequestType.ActionableAmbiguous, result.RequestType);
    }

    [Fact]
    public async Task InformationalQuestionWithAnExclusionDoesNotBecomeAnActionPlan()
    {
        var classifier = MakeClassifier(new FakeGenerate(Conversational()));

        var result = await classifier.ClassifyAsync("What are the prime numbers below 10 except 2?");

        Assert.Equal(RequestType.Conversational, result.RequestType);
    }

    [Fact]
    public async Task QuotedOutputReferenceStaysLiteralInLocalCompound()
    {
        var classifier = MakeClassifier(null);

        var result = await classifier.ClassifyAsync(
            """Open Notepad and type "read the clock and write those results".""");

        Assert.True(result.IsLocalCompound);
    }

    // ── 1. AI classifies a command that has no deterministic pattern ──────

    [Fact]
    public async Task AI_ClassifiesNaturalLanguage_NoDeterministicMatch()
    {
        // "it's too loud" has no keyword pattern → AI must handle it
        var gen = new FakeGenerate(HighConf("Set System Volume", """{"delta":-10}"""));
        var clf = MakeClassifier(gen);

        var result = await clf.ClassifyAsync("it's too loud");

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.SetSystemVolume, result.CapabilityId);
        Assert.Equal(1, gen.CallCount); // AI was actually called
    }

    // ── 2. Polite action requests ("can you…") are handled deterministically after stripping ──────────────────

    [Fact]
    public async Task Deterministic_HandlesPoliteRequest_CanYouOpen()
    {
        var gen = new FakeGenerate(HighConf("Launch Application", """{"appName":"brave"}"""));
        var clf = MakeClassifier(gen);

        var result = await clf.ClassifyAsync("Can you open Brave?");

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.LaunchApplication, result.CapabilityId);
        Assert.Equal(0, gen.CallCount); // AI NOT called - deterministic handles it
    }

    [Fact]
    public async Task Deterministic_HandlesPoliteRequest_CouldYouTurnVolumeDown()
    {
        var gen = new FakeGenerate(HighConf("Set System Volume", """{"delta":-10}"""));
        var clf = MakeClassifier(gen);

        var result = await clf.ClassifyAsync("Could you turn the volume down?");

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.SetSystemVolume, result.CapabilityId);
        Assert.Equal(0, gen.CallCount); // AI NOT called - deterministic handles it
    }

    // ── 3. Natural-language volume command ────────────────────────────────

    [Fact]
    public async Task AI_ClassifiesVolumeCommand_MakeItQuieter()
    {
        var gen = new FakeGenerate(HighConf("Set System Volume", """{"delta":-10}"""));
        var clf = MakeClassifier(gen);

        var result = await clf.ClassifyAsync("make the sound quieter");

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.SetSystemVolume, result.CapabilityId);
    }

    // ── 4. Natural-language brightness command ────────────────────────────

    [Fact]
    public async Task AI_ClassifiesBrightnessCommand_EasierOnEyes()
    {
        var gen = new FakeGenerate(HighConf("Set Display Brightness", """{"delta":-10}"""));
        var clf = MakeClassifier(gen);

        var result = await clf.ClassifyAsync("make my screen easier on my eyes");

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.SetDisplayBrightness, result.CapabilityId);
    }

    // ── 5. Genuine conversational input → Conversational ─────────────────

    [Fact]
    public async Task AI_ReturnsConversational_InputTreatedAsConversational()
    {
        // AI explicitly says conversational; result must not be DeterministicCommand
        var gen = new FakeGenerate(Conversational());
        var clf = MakeClassifier(gen);

        var result = await clf.ClassifyAsync("what is the capital of France");

        Assert.NotEqual(RequestType.DeterministicCommand, result.RequestType);
    }

    [Fact]
    public async Task ConversationalPrefilter_Greeting_NeverCallsAI()
    {
        // "hi" is in _conversationalSignals — AI must not be called at all
        var gen = new FakeGenerate(HighConf("Launch Application"));
        var clf = MakeClassifier(gen);

        var result = await clf.ClassifyAsync("hi");

        Assert.Equal(RequestType.Conversational, result.RequestType);
        Assert.Equal(0, gen.CallCount); // pre-filter fired before AI
    }

    [Fact]
    public async Task ConversationalPrefilter_Thanks_NeverCallsAI()
    {
        var gen = new FakeGenerate(HighConf("Set System Volume"));
        var clf = MakeClassifier(gen);

        var result = await clf.ClassifyAsync("thanks");

        Assert.Equal(RequestType.Conversational, result.RequestType);
        Assert.Equal(0, gen.CallCount);
    }

    [Fact]
    public async Task ConversationalPrefilter_TrailingTimeOfDay_IsNotAGreeting()
    {
        // "… tomorrow morning" is a command, not the greeting "morning".
        var gen = new FakeGenerate(HighConf("Set System Volume"));
        var clf = MakeClassifier(gen);

        var result = await clf.ClassifyAsync("remind me to stretch tomorrow morning");

        Assert.NotEqual(RequestType.Conversational, result.RequestType);
    }

    [Fact]
    public async Task ConversationalPrefilter_MorningAlone_IsStillAGreeting()
    {
        var gen = new FakeGenerate(HighConf("Set System Volume"));
        var clf = MakeClassifier(gen);

        var result = await clf.ClassifyAsync("morning");

        Assert.Equal(RequestType.Conversational, result.RequestType);
        Assert.Equal(0, gen.CallCount);
    }

    // ── 6. AI unavailable → deterministic fallback works ─────────────────

    [Fact]
    public async Task AIUnavailable_KnownDeterministicCommand_Succeeds()
    {
        // No AIIntentClassifier registered (_aiIntent == null)
        var clf = MakeClassifier(null);

        var result = await clf.ClassifyAsync("set volume to 50");

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.SetSystemVolume, result.CapabilityId);
    }

    [Fact]
    public async Task AIUnavailable_AnotherKnownCommand_Succeeds()
    {
        var clf = MakeClassifier(null);

        var result = await clf.ClassifyAsync("lock screen");

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
    }

    // ── 7. AI throws → deterministic fallback works ───────────────────────

    [Fact]
    public async Task AIThrows_KnownDeterministicCommand_Succeeds()
    {
        // "make it louder" is in the deterministic pattern list
        var clf = MakeClassifier(new ThrowingGenerate());

        var result = await clf.ClassifyAsync("make it louder");

        // Must NOT throw; deterministic fallback must handle this
        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.SetSystemVolume, result.CapabilityId);
    }

    [Fact]
    public async Task AIThrows_NoDeterministicMatch_DoesNotThrow()
    {
        // A novel phrase with no deterministic match — still must not throw
        var clf = MakeClassifier(new ThrowingGenerate());

        var result = await clf.ClassifyAsync("do something completely novel xyz");

        // Should fall through to actionable/conversational — must never throw
        Assert.NotNull(result);
    }

    [Fact]
    public async Task AIProviderOutage_IsMarkedSoTheReplyDoesNotRetryProviders()   // F6
    {
        var clf = MakeClassifier(new OutageGenerate());

        var result = await clf.ClassifyAsync("what do you think about the history of rome");

        Assert.Equal(RequestType.Conversational, result.RequestType);
        Assert.True(result.ExtractedEntities?.TryGetValue(RequestClassifier.AiUnavailableEntity, out var v) == true && v is true);
        Assert.Equal("Groq rejected the configured credentials. Update the API key in JARVIS setup. Direct commands still work.",
            result.ExtractedEntities[RequestClassifier.AiFailureMessageEntity]);
    }

    /// <summary>The gateway's outage result: in-band text plus Error.</summary>
    private sealed class OutageGenerate : IGenerate
    {
        public async IAsyncEnumerable<GenerationFragment> GenerateStreamAsync(
            GenerationRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield return new GenerationFragment
            {
                Kind = GenerationFragmentKind.FinalResult,
                FinalResult = new GenerationResult
                {
                    FullText = "I'm unable to reach any AI provider right now.",
                    ProviderUsed = "none", TotalTokensConsumed = 0,
                    Error = AIGatewayError.AllProvidersUnavailable,
                    ProviderFailures = [new("groq", AIProviderFailureKind.CredentialsRejected)]
                }
            };
        }
    }

    // ── 8. AI returns malformed / empty JSON → safe fallback ──────────────

    [Fact]
    public async Task AI_ReturnsGarbage_FallsBackSafely()
    {
        var gen = new FakeGenerate("not valid json at all %%%");
        var clf = MakeClassifier(gen);

        // Must not throw
        var result = await clf.ClassifyAsync("make it louder");

        Assert.NotNull(result);
        // Deterministic "make it louder" / "louder" pattern should catch this
        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
    }

    [Fact]
    public async Task AI_ReturnsEmptyString_FallsBackSafely()
    {
        var gen = new FakeGenerate("");
        var clf = MakeClassifier(gen);

        var result = await clf.ClassifyAsync("set volume to 75");

        Assert.NotNull(result);
        // Deterministic pattern exists for "set volume to X"
        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.SetSystemVolume, result.CapabilityId);
    }

    // ── 9. AI low-confidence → existing fallback behavior ────────────────

    [Fact]
    public async Task AI_LowConfidence_FallsThrough_DeterministicHandlesKnownPattern()
    {
        var gen = new FakeGenerate(LowConf("Set System Volume"));
        var clf = MakeClassifier(gen);

        // "volume up" is in the deterministic patterns — it must still match
        var result = await clf.ClassifyAsync("volume up");

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.SetSystemVolume, result.CapabilityId);
    }

    [Fact]
    public async Task AI_LowConfidence_NoDeterministicMatch_FallsToConversationalOrActionable()
    {
        var gen = new FakeGenerate(LowConf("Get Cpu Info"));
        var clf = MakeClassifier(gen);

        // This phrase has no deterministic pattern and AI returned low confidence
        var result = await clf.ClassifyAsync("perhaps something about cpu");

        Assert.NotEqual(RequestType.DeterministicCommand, result.RequestType);
    }

    // ── 10. Unknown capability → cannot execute ───────────────────────────

    [Fact]
    public async Task AI_UnknownCapabilityName_DoesNotExecute()
    {
        // AI returns a name that doesn't match any registered capability
        var gen = new FakeGenerate(
            """{"intent":"CapabilityThatDoesNotExist","confidence":0.95,"args":{},"reasoning":"test"}""");
        var clf = MakeClassifier(gen);

        var result = await clf.ClassifyAsync("do the impossible thing");

        // Must NOT be a DeterministicCommand with an empty CapabilityId
        // Either it falls through to deterministic (which also won't match)
        // or becomes conversational/actionable. Never an empty-CapabilityId execute.
        if (result.RequestType == RequestType.DeterministicCommand)
        {
            Assert.False(result.CapabilityId.GetValueOrDefault().IsEmpty,
                "A DeterministicCommand result must never have an empty CapabilityId");
        }
    }

    // ── 11. Existing deterministic patterns unaffected ────────────────────

    [Fact]
    public async Task Deterministic_VolumePattern_StillWorksWithAIPresent()
    {
        // "set volume to 50" hits the AI-first path, but let's verify
        // the deterministic path works when AI returns low confidence
        var gen = new FakeGenerate(LowConf("Set System Volume"));
        var clf = MakeClassifier(gen);

        var result = await clf.ClassifyAsync("set volume to 50");

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.SetSystemVolume, result.CapabilityId);
    }

    [Fact]
    public void Classify_Sync_DeterministicFirst_Unchanged()
    {
        // The sync Classify() method must remain deterministic-first (no AI)
        var clf = MakeClassifier(null); // AI not available

        var result = clf.Classify("set volume to 75");

        Assert.Equal(RequestType.DeterministicCommand, result.RequestType);
        Assert.Equal(CapabilityId.SetSystemVolume, result.CapabilityId);
    }

    [Fact]
    public void Classify_Sync_NoMatch_FallsToConversationalOrActionable()
    {
        var clf = MakeClassifier(null);

        var result = clf.Classify("make my screen easier on my eyes");

        // No deterministic pattern → not DeterministicCommand
        Assert.NotEqual(RequestType.DeterministicCommand, result.RequestType);
    }

    // ── 12. Actionable-ambiguous and conversational behavior preserved ────

    [Fact]
    public async Task AI_Conversational_QuestionWithNoAI_FallsToConversational()
    {
        var clf = MakeClassifier(null); // no AI

        // "who invented the transistor" has no deterministic pattern and starts with
        // a _questionPrefixes entry ("who ") — should fall through to question detection
        var result = await clf.ClassifyAsync("who invented the transistor");

        // With no AI and no deterministic match, falls through to question detection
        Assert.NotEqual(RequestType.DeterministicCommand, result.RequestType);
    }

    [Fact]
    public async Task ActionableAmbiguous_PreservedWhenAIUnavailableAndNoDeterministicMatch()
    {
        var clf = MakeClassifier(null);

        // "write a report about JARVIS" — has actionable verb "write", no deterministic match
        var result = await clf.ClassifyAsync("write a report about JARVIS");

        Assert.Equal(RequestType.ActionableAmbiguous, result.RequestType);
    }
}
