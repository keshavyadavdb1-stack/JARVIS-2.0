using System.Runtime.CompilerServices;
using System.Text.Json;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// Prompt-content and behavior tests for the eye-comfort disambiguation
/// rule (rule 12) in AIIntentClassifier.BuildPrompt.
///
/// The recording fake captures the full prompt text (sent as the
/// CurrentTurn context item) so the disambiguation rule's presence and
/// its key phrases can be asserted. Behavior tests verify routing via
/// the public ClassifyAsync API with canned AI responses.
/// </summary>
public sealed class AIIntentClassifierPromptContentTests
{
    // ── Fakes ──────────────────────────────────────────────────────────────

    private sealed class RecordingGenerate : IGenerate
    {
        public string? LastPrompt { get; private set; }
        private readonly string _json;
        public RecordingGenerate(string json) => _json = json;

        public async IAsyncEnumerable<GenerationFragment> GenerateStreamAsync(
            GenerationRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            LastPrompt = request.Context.Items
                .FirstOrDefault(i => i.Source == ContextItemSource.CurrentTurn)?.Content;
            await Task.CompletedTask;
            yield return new GenerationFragment
            {
                Kind = GenerationFragmentKind.FinalResult,
                FinalResult = new GenerationResult
                    { FullText = _json, ProviderUsed = "fake", TotalTokensConsumed = 1 }
            };
        }
    }

    private sealed class FakeRegistry : ICapabilityRegistry
    {
        private static readonly IReadOnlyList<CapabilityMetadata> All = new[]
        {
            Meta(CapabilityId.SetDisplayBrightness, "Set Display Brightness"),
            Meta(CapabilityId.ToggleSystemSetting,  "Toggle System Setting"),
            Meta(CapabilityId.LaunchApplication,     "Launch Application"),
            Meta(CapabilityId.SendApplicationCommand, "Send Application Command"),
        };
        private static CapabilityMetadata Meta(CapabilityId id, string name) => new()
        {
            CapabilityId = id, Version = SemanticVersion.V1, DisplayName = name,
            Description = "Test capability " + name, CategoryCode = "SYS",
            OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
            RiskTier = RiskTier.Low, PermissionScope = "TEST." + id.Value,
            IdempotencyClass = IdempotencyClass.Idempotent,
            DefaultTimeout = TimeSpan.FromSeconds(5), MaxTimeout = TimeSpan.FromSeconds(10),
            SupportsCancellation = false, SupportsCompensation = false,
            FullOfflineSupport = true, Visibility = CapabilityVisibility.UserInvocable,
            StabilityLevel = CapabilityStabilityLevel.Stable
        };
        public IReadOnlyList<CapabilityMetadata> Discover(
            string? c = null, CapabilityVisibility? v = null, bool d = false) => All;
        public CapabilityMetadata GetMetadata(CapabilityId id) => All.First(m => m.CapabilityId == id);
        public bool TryGetMetadata(CapabilityId id, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CapabilityMetadata? m)
        { m = All.FirstOrDefault(x => x.CapabilityId == id); return m is not null; }
        public void Register(CapabilityMetadata m) { }
    }

    private static (AIIntentClassifier clf, RecordingGenerate gen) Make(string json)
    {
        var gen = new RecordingGenerate(json);
        return (new AIIntentClassifier(gen, new FakeRegistry(),
            NullLogger<AIIntentClassifier>.Instance), gen);
    }

    [Fact]
    public async Task ApplicationCommandParametersRemainStructured()
    {
        var (clf, _) = Make(
            """{"intent":"Send Application Command","confidence":0.96,"args":{"applicationIdentifier":"Test Window","command":"Test Button","parameters":{}}}""");

        var result = await clf.ClassifyAsync("Invoke the Test Button application command in Test Window");

        Assert.Equal(CapabilityId.SendApplicationCommand, result.CapabilityId);
        var parameters = Assert.IsType<JsonElement>(result.ExtractedArgs["parameters"]);
        Assert.Equal(JsonValueKind.Object, parameters.ValueKind);
        Assert.Equal("{}", parameters.GetRawText());
    }

    // ── 1. Prompt content: rule 12 present with key phrases ──────────────

    [Fact]
    public async Task ClassifierPrompt_ContainsEyeComfortDisambiguationRule()
    {
        var (clf, gen) = Make(
            """{"intent":"SetDisplayBrightness","confidence":0.90,"args":{},"reasoning":"brightness"}""");
        await clf.ClassifyAsync("make my screen easier on my eyes");

        var prompt = gen.LastPrompt;
        Assert.NotNull(prompt);
        Assert.Contains("Eye-Comfort vs Dark Mode", prompt);
        Assert.Contains("SetDisplayBrightness", prompt);
        Assert.Contains("NEVER dark mode", prompt);
        Assert.Contains("easier on my eyes", prompt);
        Assert.Contains("dim the screen", prompt);
        Assert.Contains("darker screen", prompt);
    }

    [Fact]
    public async Task ClassifierPrompt_PreservesExistingDarkModeGuidance()
    {
        var (clf, gen) = Make(
            """{"intent":null,"confidence":0.95,"args":{},"reasoning":"chat"}""");
        await clf.ClassifyAsync("hello");
        var prompt = gen.LastPrompt;
        Assert.NotNull(prompt);
        // Rule 4 dark-mode disambiguation and the dark-mode example remain present
        Assert.Contains("turn on dark mode", prompt);
        // Rule 3 brightness extraction remains present
        Assert.Contains("dimmer", prompt);
        // Existing examples preserved
        Assert.Contains("show desktop", prompt);
    }

    // ── 2. Behavior: eye-comfort classification ──────────────────────────

    [Fact]
    public async Task EyeComfortPhrase_ClassifiesAsBrightnessWithDelta()
    {
        var (clf, _) = Make(
            """{"intent":"Set Display Brightness","confidence":0.88,"args":{},"reasoning":"eye strain - reduce brightness"}""");
        var r = await clf.ClassifyAsync("make my screen easier on my eyes");
        Assert.Equal(CapabilityId.SetDisplayBrightness, r.CapabilityId);
        Assert.True(r.Confidence >= 0.65);
        Assert.True(r.ExtractedArgs.TryGetValue("delta", out var delta));
        Assert.Equal(-10.0, Convert.ToDouble(delta));
    }

    [Fact]
    public async Task DarkModePhrase_StillRoutesToToggleSystemSetting()
    {
        var (clf, _) = Make(
            """{"intent":"Toggle System Setting","confidence":0.92,"args":{"setting":"darkmode","enable":true},"reasoning":"dark mode"}""");
        var r = await clf.ClassifyAsync("turn on dark mode");
        Assert.Equal(CapabilityId.ToggleSystemSetting, r.CapabilityId);
        Assert.Equal("darkmode", r.ExtractedArgs["setting"].ToString());
        Assert.True((bool)r.ExtractedArgs["enable"]);
    }

    [Fact]
    public async Task ExplicitBrightnessLevel_PreservedInPromptGuidedFlow()
    {
        var (clf, _) = Make(
            """{"intent":"Set Display Brightness","confidence":0.95,"args":{"level":40},"reasoning":"explicit level"}""");
        var r = await clf.ClassifyAsync("set brightness to 40%");
        Assert.True(r.ExtractedArgs.TryGetValue("level", out var level));
        Assert.Equal(40.0, Convert.ToDouble(level));
        Assert.False(r.ExtractedArgs.ContainsKey("delta"));
    }

    [Fact]
    public async Task BrighteningPhrase_GetsPositiveDelta()
    {
        var (clf, _) = Make(
            """{"intent":"Set Display Brightness","confidence":0.87,"args":{},"reasoning":"brighten"}""");
        var r = await clf.ClassifyAsync("make my screen brighter");
        Assert.True(r.ExtractedArgs.TryGetValue("delta", out var delta));
        Assert.Equal(10.0, Convert.ToDouble(delta));
    }
}
