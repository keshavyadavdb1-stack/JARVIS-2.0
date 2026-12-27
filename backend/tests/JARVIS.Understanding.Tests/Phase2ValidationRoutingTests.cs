using System.Runtime.CompilerServices;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// Phase 2: AI-classified results carry provenance and the routing repairs for the
/// previously misrouted requests (health recall hijack, YouTube browser phrase,
/// explicit executable path, Hindi 'ab usko' reference).
/// </summary>
public sealed class Phase2ValidationRoutingTests
{
    private sealed class FakeRegistry : ICapabilityRegistry
    {
        private readonly IReadOnlyList<CapabilityMetadata> _caps;
        public FakeRegistry(IReadOnlyList<CapabilityMetadata> caps) => _caps = caps;

        public IReadOnlyList<CapabilityMetadata> Discover(string? categoryCode = null,
            CapabilityVisibility? visibility = null, bool includeDeprecated = false) => _caps;
        public CapabilityMetadata GetMetadata(CapabilityId id) => _caps.First(m => m.CapabilityId == id);
        public bool TryGetMetadata(CapabilityId id, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CapabilityMetadata? metadata)
        {
            metadata = _caps.FirstOrDefault(m => m.CapabilityId == id);
            return metadata is not null;
        }
        public void Register(CapabilityMetadata metadata) { }
    }

    private sealed class FakeGenerate(string json) : IGenerate
    {
        public int CallCount { get; private set; }

        public async IAsyncEnumerable<GenerationFragment> GenerateStreamAsync(GenerationRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            CallCount++;
            await Task.CompletedTask;
            yield return new GenerationFragment
            {
                Kind = GenerationFragmentKind.FinalResult,
                FinalResult = new GenerationResult { FullText = json, ProviderUsed = "fake", TotalTokensConsumed = 1 }
            };
        }
    }

    private sealed class Unavailable(CapabilityId disabled) : ICapabilityAvailability
    {
        public bool IsAvailable(CapabilityId capabilityId) => capabilityId != disabled;
        public string? UnavailableReason(CapabilityId capabilityId) => capabilityId == disabled ? "disabled for test" : null;
    }

    private sealed class Tracked(Guid session, params EntityReference[] entities) : IEntityContextTracker
    {
        public IReadOnlyList<EntityReference> Query(Guid sessionId, EntityType? typeFilter = null, int limit = 5) =>
            sessionId != session ? [] :
            entities.Where(e => typeFilter is null || e.Type == typeFilter).Take(limit).ToArray();

        public Task TrackEntityAsync(Guid sessionId, CapabilityId capabilityId, object? outputPayload,
            CorrelationId correlationId, CancellationToken ct = default) => Task.CompletedTask;
        public void ClearSession(Guid sessionId) { }
    }

    private static CapabilityMetadata Meta(CapabilityId id, string displayName, RiskTier risk = RiskTier.Low) => new()
    {
        CapabilityId = id,
        Version = SemanticVersion.V1,
        DisplayName = displayName,
        Description = $"Test: {displayName}",
        CategoryCode = "SYS",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = risk,
        PermissionScope = $"TEST.{id.Value}",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(10),
        MaxTimeout = TimeSpan.FromSeconds(20),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = false,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };

    private static readonly IReadOnlyList<CapabilityMetadata> Caps =
    [
        Meta(CapabilityId.SetSystemVolume, "Set System Volume"),
        Meta(CapabilityId.LaunchApplication, "Launch Application", RiskTier.High),
        Meta(CapabilityId.GetCpuInfo, "Get Cpu Info")
    ];

    private static RequestClassifier Make(IGenerate? generate, ICapabilityAvailability? availability = null) =>
        new(NullLogger<RequestClassifier>.Instance,
            generate is null ? null : new AIIntentClassifier(generate, new FakeRegistry(Caps),
                NullLogger<AIIntentClassifier>.Instance, null, availability));

    private static string AiJson(string intent, string args = "{}", double confidence = 0.92) =>
        $$"""{"intent":"{{intent}}","confidence":{{confidence.ToString(System.Globalization.CultureInfo.InvariantCulture)}},"args":{{args}}}""";

    [Fact]
    public async Task AiThreshold_BelowDoesNotExecute_AtThresholdIsMarkedAiClassified()
    {
        var below = await Make(new FakeGenerate(AiJson("Set System Volume", """{"delta":-10}""", 0.64)))
            .ClassifyAsync("it's too loud");
        Assert.NotEqual(RequestType.DeterministicCommand, below.RequestType);
        Assert.False(below.IsAiClassified);

        var at = await Make(new FakeGenerate(AiJson("Set System Volume", """{"delta":-10}""", 0.65)))
            .ClassifyAsync("it's too loud");
        Assert.Equal(RequestType.DeterministicCommand, at.RequestType);
        Assert.Equal(CapabilityId.SetSystemVolume, at.CapabilityId);
        Assert.True(at.IsAiClassified);
    }

    [Fact]
    public async Task AiUnknownCapability_NeverBecomesExecutableClassification()
    {
        var result = await Make(new FakeGenerate(AiJson("No Such Capability", "{}", 0.95)))
            .ClassifyAsync("do the impossible thing");

        Assert.False(result.IsAiClassified);
        Assert.True(result.RequestType != RequestType.DeterministicCommand || result.CapabilityId.GetValueOrDefault().IsEmpty);
    }

    [Theory]
    [InlineData("don't open calculator")]
    [InlineData("calculator mat kholo")]
    public async Task ExplicitNegation_StopsBeforeAiClassification(string text)
    {
        var gen = new FakeGenerate(AiJson("Launch Application", """{"appIdentifier":"calculator"}""", 0.95));
        var result = await Make(gen).ClassifyAsync(text);

        Assert.Equal("NegatedCommand", result.IntentName);
        Assert.False(result.IsAiClassified);
        Assert.Equal(0, gen.CallCount);
    }

    [Fact]
    public async Task DisabledCapability_IsNotOfferedOrSelectedByAi()
    {
        var gen = new FakeGenerate(AiJson("Launch Application", """{"appIdentifier":"calculator"}""", 0.95));
        var classifier = Make(gen, new Unavailable(CapabilityId.LaunchApplication));

        var result = await classifier.ClassifyAsync("make the machine lively please");

        Assert.False(result.IsAiClassified);
        Assert.True(result.CapabilityId is null || result.CapabilityId.Value.IsEmpty);
    }

    [Fact]
    public void LaptopHealthQuestion_RoutesToSystemHealthInsteadOfRecallMemory()
    {
        var match = DeterministicCommandMatcher.TryMatch("Tell me about my laptop's current health");

        Assert.NotNull(match);
        Assert.Equal(CapabilityId.GetSystemHealthReport, match!.CapabilityId);
    }

    [Theory]
    [InlineData("Open YouTube in my browser", "https://www.youtube.com/")]
    [InlineData("open youtube in my browser.", "https://www.youtube.com/")]
    public void YouTubeInMyBrowser_RoutesToOpenUrlNotLaunchApplication(string text, string url)
    {
        var match = DeterministicCommandMatcher.TryMatch(text);

        Assert.NotNull(match);
        Assert.NotEqual(CapabilityId.LaunchApplication, match!.CapabilityId);
        Assert.Equal(CapabilityId.OpenUrl, match.CapabilityId);
        Assert.Equal(url, match.Entities["url"]);
    }

    [Fact]
    public void ExplicitExecutablePath_RemainsLaunchable()
    {
        var match = DeterministicCommandMatcher.TryMatch(@"open C:\Tools\sample.exe");

        Assert.NotNull(match);
        Assert.Equal(CapabilityId.LaunchApplication, match!.CapabilityId);
        Assert.Equal(@"C:\Tools\sample.exe", match.Entities["appIdentifier"]);
    }

    [Fact]
    public void KnownApplicationWithRelationalWord_IsPreserved()
    {
        var match = DeterministicCommandMatcher.TryMatch("Open Microsoft To Do");

        Assert.NotNull(match);
        Assert.Equal(CapabilityId.LaunchApplication, match!.CapabilityId);
        Assert.Equal("microsoft to do", match.Entities["appIdentifier"]);
    }

    [Theory]
    [InlineData("open Chrome Projects folder")]
    [InlineData("open that folder")]
    [InlineData(@"open C:\Projects\newproject")]
    [InlineData("open the file in notepad")]
    public void NonExecutableTargets_StillRejected(string text) =>
        Assert.NotEqual(CapabilityId.LaunchApplication, DeterministicCommandMatcher.TryMatch(text)?.CapabilityId);

    [Fact]
    public void HindiLeadingAb_ReferenceResolvesAndClosesCalculator()
    {
        var session = Guid.NewGuid();
        var resolver = new PronounResolver(NullLogger<PronounResolver>.Instance);
        var tracker = new Tracked(session, new EntityReference
        {
            SessionId = session, Type = EntityType.Window, Identifier = "Calculator",
            CapabilityId = CapabilityId.LaunchApplication, PrivacyTier = PrivacyTier.Internal,
            TrackedAt = DateTimeOffset.UtcNow, CorrelationId = CorrelationId.New()
        });

        var resolved = resolver.TryResolve("Ab usko band kar do", session, tracker);

        Assert.Equal("Calculator band kar do", resolved);
        var match = DeterministicCommandMatcher.TryMatch(resolved);
        Assert.NotNull(match);
        Assert.Equal(CapabilityId.CloseWindow, match!.CapabilityId);
        Assert.Equal("Calculator", match.Entities["windowPattern"]);
    }
}
