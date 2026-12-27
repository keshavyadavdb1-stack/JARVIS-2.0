using System.Runtime.CompilerServices;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// Integration tests for AIIntentClassifier that verify the e225e04 intent-name
/// fix (space-normalization) resolves all six external capability DisplayNames
/// whether the AI returns them spaced ("Web Search") or non-spaced ("GetWeather").
/// Uses hand-rolled fakes for ICapabilityRegistry and IGenerate — no real AI call.
/// </summary>
public sealed class AIIntentClassifierExternalTests
{
    // ── Fakes ─────────────────────────────────────────────────────────────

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

        public CapabilityMetadata GetMetadata(CapabilityId capabilityId) =>
            _caps.First(m => m.CapabilityId == capabilityId);

        public bool TryGetMetadata(CapabilityId capabilityId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CapabilityMetadata? metadata)
        {
            metadata = _caps.FirstOrDefault(m => m.CapabilityId == capabilityId);
            return metadata is not null;
        }

        public void Register(CapabilityMetadata metadata) { }
    }

    private sealed class FakeGenerate : IGenerate
    {
        private readonly string _cannedJson;
        public FakeGenerate(string cannedJson) => _cannedJson = cannedJson;

        public async IAsyncEnumerable<GenerationFragment> GenerateStreamAsync(
            GenerationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return new GenerationFragment
            {
                Kind = GenerationFragmentKind.FinalResult,
                FinalResult = new GenerationResult
                {
                    FullText = _cannedJson,
                    ProviderUsed = "fake",
                    TotalTokensConsumed = 1
                }
            };
        }
    }

    // ── Capability fixtures ───────────────────────────────────────────────

    private static CapabilityMetadata Meta(CapabilityId id, string displayName, string category) => new()
    {
        CapabilityId          = id,
        Version               = SemanticVersion.V1,
        DisplayName           = displayName,
        Description           = $"Test capability {displayName}",
        CategoryCode          = category,
        OwnerModuleIdentity   = ModuleIdentity.CapabilityPlatform,
        RiskTier              = RiskTier.Low,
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

    // The six external capabilities, with their exact (spaced) DisplayNames.
    private static IReadOnlyList<CapabilityMetadata> ExternalCapabilities => new[]
    {
        Meta(CapabilityId.WebSearch,          "Web Search",          "SRCH"),
        Meta(CapabilityId.GetWeather,          "Get Weather",         "EXT"),
        Meta(CapabilityId.NavigateBrowser,     "Navigate Browser",    "BROW"),
        Meta(CapabilityId.ExtractPageContent,  "Extract Page Content", "BROW"),
        Meta(CapabilityId.FillWebForm,         "Fill Web Form",       "BROW"),
        Meta(CapabilityId.SubmitWebForm,       "Submit Web Form",     "BROW"),
    };

    private static AIIntentClassifier MakeClassifier(string cannedJson) =>
        new(new FakeGenerate(cannedJson),
            new FakeRegistry(ExternalCapabilities),
            NullLogger<AIIntentClassifier>.Instance);

    // ── Tests ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Intent_WebSearch_Spaced_MapsToWebSearch()
    {
        var clf = MakeClassifier("""{"intent":"Web Search","confidence":0.95,"args":{},"reasoning":"search"}""");
        var r = await clf.ClassifyAsync("search the web", CancellationToken.None);
        Assert.Equal(CapabilityId.WebSearch, r.CapabilityId);
        Assert.False(r.IsConversational);
    }

    [Fact]
    public async Task Intent_GetWeather_NonSpaced_MapsToGetWeather()
    {
        var clf = MakeClassifier("""{"intent":"GetWeather","confidence":0.95,"args":{},"reasoning":"weather"}""");
        var r = await clf.ClassifyAsync("look up the weather", CancellationToken.None);
        Assert.Equal(CapabilityId.GetWeather, r.CapabilityId);
        Assert.False(r.IsConversational);
    }

    [Fact]
    public async Task Intent_NavigateBrowser_MapsToNavigateBrowser()
    {
        var clf = MakeClassifier("""{"intent":"Navigate Browser","confidence":0.95,"args":{},"reasoning":"browse"}""");
        var r = await clf.ClassifyAsync("go to google", CancellationToken.None);
        Assert.Equal(CapabilityId.NavigateBrowser, r.CapabilityId);
    }

    [Fact]
    public async Task Intent_ExtractPageContent_MapsToExtractPageContent()
    {
        var clf = MakeClassifier("""{"intent":"Extract Page Content","confidence":0.95,"args":{},"reasoning":"extract"}""");
        var r = await clf.ClassifyAsync("read the page", CancellationToken.None);
        Assert.Equal(CapabilityId.ExtractPageContent, r.CapabilityId);
    }

    [Fact]
    public async Task Intent_FillWebForm_MapsToFillWebForm()
    {
        var clf = MakeClassifier("""{"intent":"Fill Web Form","confidence":0.95,"args":{},"reasoning":"fill"}""");
        var r = await clf.ClassifyAsync("fill the form", CancellationToken.None);
        Assert.Equal(CapabilityId.FillWebForm, r.CapabilityId);
    }

    [Fact]
    public async Task Intent_SubmitWebForm_MapsToSubmitWebForm()
    {
        var clf = MakeClassifier("""{"intent":"Submit Web Form","confidence":0.95,"args":{},"reasoning":"submit"}""");
        var r = await clf.ClassifyAsync("submit the form", CancellationToken.None);
        Assert.Equal(CapabilityId.SubmitWebForm, r.CapabilityId);
    }

    [Fact]
    public async Task Intent_Null_IsConversationalWithEmptyCapabilityId()
    {
        var clf = MakeClassifier("""{"intent":null,"confidence":0.95,"args":{},"reasoning":"chat"}""");
        var r = await clf.ClassifyAsync("hello there", CancellationToken.None);
        Assert.True(r.IsConversational);
        Assert.True(r.CapabilityId.IsEmpty);
    }
}
