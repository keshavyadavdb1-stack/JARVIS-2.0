using System.Runtime.CompilerServices;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

public sealed class AIIntentClassifierAvailabilityTests
{
    private sealed class RecordingGenerate(string json) : IGenerate
    {
        public string? LastPrompt { get; private set; }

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
                {
                    FullText = json, ProviderUsed = "fake", TotalTokensConsumed = 1
                }
            };
        }
    }

    private sealed class TwoCapabilityRegistry : ICapabilityRegistry
    {
        private static readonly IReadOnlyList<CapabilityMetadata> All =
        [
            Meta(CapabilityId.ExtractPageContent, "Extract Page Content", "BROW"),
            Meta(CapabilityId.OpenUrl, "Open URL", "NET")
        ];

        private static CapabilityMetadata Meta(CapabilityId id, string name, string category) => new()
        {
            CapabilityId = id, Version = SemanticVersion.V1, DisplayName = name,
            Description = "Test capability " + name, CategoryCode = category,
            OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
            RiskTier = RiskTier.Low, PermissionScope = "TEST." + id.Value,
            IdempotencyClass = IdempotencyClass.Idempotent,
            DefaultTimeout = TimeSpan.FromSeconds(5), MaxTimeout = TimeSpan.FromSeconds(10),
            SupportsCancellation = false, SupportsCompensation = false,
            FullOfflineSupport = false, Visibility = CapabilityVisibility.UserInvocable,
            StabilityLevel = CapabilityStabilityLevel.Stable
        };

        public IReadOnlyList<CapabilityMetadata> Discover(string? c = null, CapabilityVisibility? v = null, bool d = false) => All;
        public CapabilityMetadata GetMetadata(CapabilityId id) => All.First(m => m.CapabilityId == id);
        public bool TryGetMetadata(CapabilityId id, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CapabilityMetadata? m)
        {
            m = All.FirstOrDefault(x => x.CapabilityId == id);
            return m is not null;
        }
        public void Register(CapabilityMetadata m) { }
    }

    private sealed class BrowserDisabled : ICapabilityAvailability
    {
        public bool IsAvailable(CapabilityId capabilityId) => capabilityId != CapabilityId.ExtractPageContent;
        public string? UnavailableReason(CapabilityId capabilityId) =>
            IsAvailable(capabilityId) ? null : "Advanced browser integration is disabled.";
    }

    [Fact]
    public async Task DisabledBrowserCapability_IsNotAdvertisedToClassifierPrompt()
    {
        var gen = new RecordingGenerate("""{"intent":null,"confidence":0.9,"args":{},"reasoning":"chat"}""");
        var classifier = new AIIntentClassifier(gen, new TwoCapabilityRegistry(),
            NullLogger<AIIntentClassifier>.Instance, null, new BrowserDisabled());

        await classifier.ClassifyAsync("read this page");

        Assert.NotNull(gen.LastPrompt);
        Assert.DoesNotContain("Extract Page Content", gen.LastPrompt);
        Assert.Contains("Open URL", gen.LastPrompt);
    }
}
