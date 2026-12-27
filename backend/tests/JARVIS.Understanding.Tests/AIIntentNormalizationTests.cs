using System.Runtime.CompilerServices;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// Tests for the SetDisplayBrightness argument-normalization fix in AIIntentClassifier.
///
/// When the AI returns SetDisplayBrightness with no level or delta, the original
/// user sentence determines whether to inject delta:-10 (dimming), delta:+10
/// (brightening), or nothing (ambiguous).  Explicit values from the AI are always
/// preserved unchanged.
/// </summary>
public sealed class AIIntentNormalizationTests
{
    // ── Fakes ──────────────────────────────────────────────────────────────

    private sealed class FakeRegistry : ICapabilityRegistry
    {
        private static readonly CapabilityMetadata BrightnessMeta = new()
        {
            CapabilityId          = CapabilityId.SetDisplayBrightness,
            Version               = SemanticVersion.V1,
            DisplayName           = "Set Display Brightness",
            Description           = "Sets brightness",
            CategoryCode          = "SYS",
            OwnerModuleIdentity   = ModuleIdentity.CapabilityPlatform,
            RiskTier              = RiskTier.Low,
            PermissionScope       = "SYS.Display.Write",
            IdempotencyClass      = IdempotencyClass.Idempotent,
            DefaultTimeout        = TimeSpan.FromSeconds(3),
            MaxTimeout            = TimeSpan.FromSeconds(10),
            SupportsCancellation  = false,
            SupportsCompensation  = false,
            FullOfflineSupport    = true,
            Visibility            = CapabilityVisibility.UserInvocable,
            StabilityLevel        = CapabilityStabilityLevel.Stable
        };
        private static readonly CapabilityMetadata DarkModeMeta = new()
        {
            CapabilityId          = CapabilityId.ToggleSystemSetting,
            Version               = SemanticVersion.V1,
            DisplayName           = "Toggle System Setting",
            Description           = "Toggles settings",
            CategoryCode          = "SYS",
            OwnerModuleIdentity   = ModuleIdentity.CapabilityPlatform,
            RiskTier              = RiskTier.Medium,
            PermissionScope       = "SYS.Settings",
            IdempotencyClass      = IdempotencyClass.Idempotent,
            DefaultTimeout        = TimeSpan.FromSeconds(3),
            MaxTimeout            = TimeSpan.FromSeconds(10),
            SupportsCancellation  = false,
            SupportsCompensation  = false,
            FullOfflineSupport    = true,
            Visibility            = CapabilityVisibility.UserInvocable,
            StabilityLevel        = CapabilityStabilityLevel.Stable
        };
        private static readonly CapabilityMetadata LaunchMeta = new()
        {
            CapabilityId          = CapabilityId.LaunchApplication,
            Version               = SemanticVersion.V1,
            DisplayName           = "Launch Application",
            Description           = "Launches an app",
            CategoryCode          = "PROC",
            OwnerModuleIdentity   = ModuleIdentity.CapabilityPlatform,
            RiskTier              = RiskTier.Low,
            PermissionScope       = "PROC.Launch",
            IdempotencyClass      = IdempotencyClass.Idempotent,
            DefaultTimeout        = TimeSpan.FromSeconds(5),
            MaxTimeout            = TimeSpan.FromSeconds(15),
            SupportsCancellation  = false,
            SupportsCompensation  = false,
            FullOfflineSupport    = true,
            Visibility            = CapabilityVisibility.UserInvocable,
            StabilityLevel        = CapabilityStabilityLevel.Stable
        };
        private static readonly IReadOnlyList<CapabilityMetadata> All = new[]
            { BrightnessMeta, DarkModeMeta, LaunchMeta };

        public IReadOnlyList<CapabilityMetadata> All2 => All;
        public IReadOnlyList<CapabilityMetadata> Discover(
            string? categoryCode = null, CapabilityVisibility? visibility = null, bool includeDeprecated = false)
            => All;
        public CapabilityMetadata GetMetadata(CapabilityId id) =>
            All.First(m => m.CapabilityId == id);
        public bool TryGetMetadata(CapabilityId id, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CapabilityMetadata? m)
        {
            m = All.FirstOrDefault(x => x.CapabilityId == id);
            return m is not null;
        }
        public void Register(CapabilityMetadata m) { }
    }

    private sealed class FakeGenerate : IGenerate
    {
        private readonly string _json;
        public FakeGenerate(string json) => _json = json;
        public async IAsyncEnumerable<GenerationFragment> GenerateStreamAsync(
            GenerationRequest req, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield return new GenerationFragment
            {
                Kind = GenerationFragmentKind.FinalResult,
                FinalResult = new GenerationResult
                    { FullText = _json, ProviderUsed = "fake", TotalTokensConsumed = 1 }
            };
        }
    }

    // ── Helper ─────────────────────────────────────────────────────────────

    private static AIIntentClassifier Make(string json) =>
        new(new FakeGenerate(json), new FakeRegistry(),
            NullLogger<AIIntentClassifier>.Instance);

    /// AI returns SetDisplayBrightness with no args.
    private static string Brightness(string argsJson = "{}") =>
        $$$"""{"intent":"SetDisplayBrightness","confidence":0.90,"args":{{{argsJson}}},"reasoning":"brightness"}""";

    // ── Tests ─────────────────────────────────────────────────────────────

    // 1. "easier on my eyes" → dimming signal → delta -10
    [Fact]
    public async Task EasierOnMyEyes_InjectsDeltaMinus10()
    {
        var clf = Make(Brightness());
        var r = await clf.ClassifyAsync("make my screen easier on my eyes");
        Assert.Equal(CapabilityId.SetDisplayBrightness, r.CapabilityId);
        Assert.True(r.ExtractedArgs.TryGetValue("delta", out var delta));
        Assert.Equal(-10.0, Convert.ToDouble(delta));
    }

    // 2. "dimmer" → delta -10
    [Fact]
    public async Task Dimmer_InjectsDeltaMinus10()
    {
        var clf = Make(Brightness());
        var r = await clf.ClassifyAsync("make it dimmer");
        Assert.True(r.ExtractedArgs.TryGetValue("delta", out var delta));
        Assert.Equal(-10.0, Convert.ToDouble(delta));
    }

    // 3. "it's too bright" → delta -10
    [Fact]
    public async Task TooBright_InjectsDeltaMinus10()
    {
        var clf = Make(Brightness());
        var r = await clf.ClassifyAsync("it's too bright in here");
        Assert.True(r.ExtractedArgs.TryGetValue("delta", out var delta));
        Assert.Equal(-10.0, Convert.ToDouble(delta));
    }

    // 4. "brighter" → delta +10
    [Fact]
    public async Task Brighter_InjectsDeltaPlus10()
    {
        var clf = Make(Brightness());
        var r = await clf.ClassifyAsync("make my screen brighter");
        Assert.True(r.ExtractedArgs.TryGetValue("delta", out var delta));
        Assert.Equal(10.0, Convert.ToDouble(delta));
    }

    // 5. Explicit level 40 from AI → preserved, no delta added
    [Fact]
    public async Task ExplicitLevel40_Preserved()
    {
        var clf = Make(Brightness("""{"level":40}"""));
        var r = await clf.ClassifyAsync("reduce brightness to 40%");
        Assert.True(r.ExtractedArgs.TryGetValue("level", out var level));
        Assert.Equal(40.0, Convert.ToDouble(level));
        Assert.False(r.ExtractedArgs.ContainsKey("delta"));
    }

    // 6. Explicit delta -15 from AI → preserved unchanged
    [Fact]
    public async Task ExplicitDeltaMinus15_Preserved()
    {
        var clf = Make(Brightness("""{"delta":-15}"""));
        var r = await clf.ClassifyAsync("dim the screen by 15");
        Assert.True(r.ExtractedArgs.TryGetValue("delta", out var delta));
        Assert.Equal(-15.0, Convert.ToDouble(delta));
    }

    // 7. "easier to read" → ambiguous, no default injected
    [Fact]
    public async Task EasierToRead_NoDefaultInjected()
    {
        var clf = Make(Brightness());
        var r = await clf.ClassifyAsync("make my screen easier to read");
        // Neither delta nor level should be present — ambiguous phrase
        Assert.False(r.ExtractedArgs.ContainsKey("delta"));
        Assert.False(r.ExtractedArgs.ContainsKey("level"));
    }

    // 8. Dark Mode request → ToggleSystemSetting, no brightness args
    [Fact]
    public async Task DarkModeOn_RemainsDistinct()
    {
        var json = """{"intent":"ToggleSystemSetting","confidence":0.92,"args":{"setting":"darkmode","enable":true},"reasoning":"dark mode"}""";
        var clf = Make(json);
        var r = await clf.ClassifyAsync("turn on dark mode");
        Assert.Equal(CapabilityId.ToggleSystemSetting, r.CapabilityId);
        Assert.False(r.ExtractedArgs.ContainsKey("delta"));
        Assert.False(r.ExtractedArgs.ContainsKey("level"));
        Assert.Equal("darkmode", r.ExtractedArgs["setting"].ToString());
    }

    // 9. Unrelated intent (LaunchApplication) → no brightness args added
    [Fact]
    public async Task UnrelatedIntent_Unchanged()
    {
        var json = """{"intent":"LaunchApplication","confidence":0.94,"args":{"appIdentifier":"calculator"},"reasoning":"launch"}""";
        var clf = Make(json);
        var r = await clf.ClassifyAsync("open calculator");
        Assert.Equal(CapabilityId.LaunchApplication, r.CapabilityId);
        Assert.False(r.ExtractedArgs.ContainsKey("delta"));
        Assert.Equal("calculator", r.ExtractedArgs["appIdentifier"].ToString());
    }

    // 10. Empty input → no crash, conversational result
    [Fact]
    public async Task EmptyInput_IsConversational()
    {
        // AIIntentClassifier still calls the AI for empty string;
        // the canned response returns null intent (conversational).
        var json = """{"intent":null,"confidence":0.95,"args":{},"reasoning":"empty"}""";
        var clf = Make(json);
        var r = await clf.ClassifyAsync("");
        Assert.True(r.IsConversational);
        Assert.False(r.ExtractedArgs.ContainsKey("delta"));
    }

    // 11. "dim the screen" → delta -10
    [Fact]
    public async Task DimTheScreen_InjectsDeltaMinus10()
    {
        var clf = Make(Brightness());
        var r = await clf.ClassifyAsync("dim the screen please");
        Assert.True(r.ExtractedArgs.TryGetValue("delta", out var delta));
        Assert.Equal(-10.0, Convert.ToDouble(delta));
    }

    // 12. "increase brightness" → delta +10
    [Fact]
    public async Task IncreaseBrightness_InjectsDeltaPlus10()
    {
        var clf = Make(Brightness());
        var r = await clf.ClassifyAsync("increase brightness");
        Assert.True(r.ExtractedArgs.TryGetValue("delta", out var delta));
        Assert.Equal(10.0, Convert.ToDouble(delta));
    }
}