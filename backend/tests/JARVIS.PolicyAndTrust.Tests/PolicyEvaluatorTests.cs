using System.Security.Cryptography;
using JARVIS.CapabilityPlatform;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.PolicyAndTrust;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JARVIS.PolicyAndTrust.Tests;

/// <summary>
/// Unit tests for PolicyEvaluator — fail-closed IAuthorizeExecution.
/// Validates the core security invariants from Interface Spec §2.6.
/// </summary>
public sealed class PolicyEvaluatorTests
{
    private readonly IServiceProvider _sp;
    private readonly IAuthorizeExecution _evaluator;
    private readonly ICapabilityRegistry _registry;

    public PolicyEvaluatorTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        // In-memory test database using SQLite in-memory mode
        services.AddSingleton<JARVIS.Infrastructure.Database.JarvisDatabase>(sp =>
        {
            var db = new JARVIS.Infrastructure.Database.JarvisDatabase(
                ":memory:",
                sp.GetRequiredService<ILogger<JARVIS.Infrastructure.Database.JarvisDatabase>>());
            db.InitializeAsync().GetAwaiter().GetResult();
            return db;
        });

        services.AddSingleton<JARVIS.Contracts.Events.IEventBus, StubEventBus>();
        services.AddSingleton<JARVIS.Contracts.Interfaces.IJarvisLogger, StubJarvisLogger>();
        services.AddCapabilityPlatform();
        services.AddPolicyAndTrust(RandomNumberGenerator.GetBytes(32));
        services.AddSingleton<ITokenValidator>(sp =>
            new TestTokenValidatorBridge(sp.GetRequiredService<ITokenIssuer>()));

        _sp        = services.BuildServiceProvider();
        _evaluator = _sp.GetRequiredService<IAuthorizeExecution>();
        _registry  = _sp.GetRequiredService<ICapabilityRegistry>();

        // Register a Low-risk capability for basic tests
        _registry.Register(new CapabilityMetadata
        {
            CapabilityId     = CapabilityId.SetSystemVolume,
            Version          = SemanticVersion.V1,
            DisplayName      = "Set Volume",
            Description      = "Test",
            CategoryCode     = "SYS",
            OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
            RiskTier         = RiskTier.Low,
            PermissionScope  = "SYS.Audio.Write",
            IdempotencyClass = IdempotencyClass.Idempotent,
            DefaultTimeout   = TimeSpan.FromSeconds(2),
            MaxTimeout       = TimeSpan.FromSeconds(5),
            SupportsCancellation = false,
            CancellationUnsupportedReason = "Test",
            SupportsCompensation = false,
            FullOfflineSupport   = true,
            Visibility           = CapabilityVisibility.UserInvocable,
            StabilityLevel       = CapabilityStabilityLevel.Stable
        });

        // Register a High-risk capability
        _registry.Register(new CapabilityMetadata
        {
            CapabilityId     = CapabilityId.SetPowerState,
            Version          = SemanticVersion.V1,
            DisplayName      = "Set Power State",
            Description      = "Test",
            CategoryCode     = "SYS",
            OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
            RiskTier         = RiskTier.High,
            PermissionScope  = "SYS.Power.Write",
            IdempotencyClass = IdempotencyClass.NonIdempotent,
            DefaultTimeout   = TimeSpan.FromSeconds(30),
            MaxTimeout       = TimeSpan.FromSeconds(60),
            SupportsCancellation = true,
            SupportsCompensation = false,
            FullOfflineSupport   = true,
            Visibility           = CapabilityVisibility.UserInvocable,
            StabilityLevel       = CapabilityStabilityLevel.Stable
        });

        // Register a Critical-risk capability
        _registry.Register(new CapabilityMetadata
        {
            CapabilityId     = CapabilityId.DeleteFile,
            Version          = SemanticVersion.V1,
            DisplayName      = "Delete File",
            Description      = "Test",
            CategoryCode     = "FILE",
            OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
            RiskTier         = RiskTier.Critical,
            PermissionScope  = "FILE.Delete",
            IdempotencyClass = IdempotencyClass.NonIdempotent,
            DefaultTimeout   = TimeSpan.FromSeconds(10),
            MaxTimeout       = TimeSpan.FromSeconds(30),
            SupportsCancellation = true,
            SupportsCompensation = false,
            FullOfflineSupport   = true,
            Visibility           = CapabilityVisibility.UserInvocable,
            StabilityLevel       = CapabilityStabilityLevel.Stable
        });
    }

    // ── Low-risk: direct authorization ───────────────────────────────────────

    [Fact]
    public void Authorize_LowRisk_Attended_ReturnsAuthorized()
    {
        var request = MakeRequest(CapabilityId.SetSystemVolume, attended: true);
        var decision = _evaluator.Authorize(request);

        Assert.Equal(AuthorizationOutcome.Authorized, decision.Outcome);
        Assert.NotNull(decision.Token);
    }

    [Fact]
    public void Authorize_LowRisk_Token_HasCorrectCapabilityId()
    {
        var request  = MakeRequest(CapabilityId.SetSystemVolume, attended: true);
        var decision = _evaluator.Authorize(request);

        Assert.Equal(CapabilityId.SetSystemVolume.Value, decision.Token!.CapabilityId);
    }

    // ── High-risk: confirmation required ─────────────────────────────────────

    [Fact]
    public void Authorize_HighRisk_NoGrant_ReturnsRequiresConfirmation()
    {
        var request  = MakeRequest(CapabilityId.SetPowerState, attended: true);
        var decision = _evaluator.Authorize(request);

        Assert.Equal(AuthorizationOutcome.RequiresConfirmation, decision.Outcome);
        Assert.NotNull(decision.PromptSpec);
    }

    [Fact]
    public void Authorize_HighRisk_WithConfirmation_ReturnsAuthorized()
    {
        var request = MakeRequest(CapabilityId.SetPowerState, attended: true);
        var decision = Confirm(request, PermissionGrantScope.AllowOnce);
        Assert.Equal(AuthorizationOutcome.Authorized, decision.Outcome);
    }

    // ── Critical-risk: ALWAYS requires confirmation, no persistent grant bypass ──

    [Fact]
    public void Authorize_CriticalRisk_AlwaysRequiresConfirmation()
    {
        // Even with a fresh confirmation, Critical always prompts
        var requestWithoutConfirmation = MakeRequest(CapabilityId.DeleteFile, attended: true);
        var decision = _evaluator.Authorize(requestWithoutConfirmation);

        Assert.Equal(AuthorizationOutcome.RequiresConfirmation, decision.Outcome);
    }

    [Fact]
    public void Authorize_CriticalRisk_WithFreshConfirmation_ReturnsAuthorized()
    {
        var request = MakeRequest(CapabilityId.DeleteFile, attended: true);
        var decision = Confirm(request, PermissionGrantScope.AllowOnce);
        Assert.Equal(AuthorizationOutcome.Authorized, decision.Outcome);
    }

    [Fact]
    public void IssuePreApprovedToken_CriticalRisk_IsRefused()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            _evaluator.IssuePreApprovedToken(CapabilityId.DeleteFile, new { path = "x" },
                ModuleIdentity.OrchestrationKernel, CorrelationId.New()));
        Assert.Contains("confirmation", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IssuePreApprovedToken_ConfirmEachUse_IsRefused()
    {
        var capability = RegisterThrowaway(RiskTier.Medium, confirmEachUse: true);
        Assert.Throws<InvalidOperationException>(() =>
            _evaluator.IssuePreApprovedToken(capability, new { },
                ModuleIdentity.OrchestrationKernel, CorrelationId.New()));
    }

    // ── "Deny" in the prompt must stop the call it was asked for ─────────────
    // (It used to be recorded for later calls while this call was still authorized.)
    // Each test registers its own capability: the in-memory test database is shared, so a
    // recorded Deny would leak into other tests.

    private CapabilityId RegisterThrowaway(RiskTier tier, bool confirmEachUse = false)
    {
        var id = new CapabilityId($"CAP-TEST-{Guid.NewGuid():N}");
        _registry.Register(new CapabilityMetadata
        {
            CapabilityId        = id,
            Version             = SemanticVersion.V1,
            DisplayName         = "Throwaway",
            Description         = "Test",
            CategoryCode        = "TEST",
            OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
            RiskTier            = tier,
            ConfirmEachUse      = confirmEachUse,
            PermissionScope     = $"TEST.{id.Value}",
            IdempotencyClass    = IdempotencyClass.Idempotent,
            DefaultTimeout      = TimeSpan.FromSeconds(5),
            MaxTimeout          = TimeSpan.FromSeconds(10),
            SupportsCancellation = true,
            SupportsCompensation = false,
            FullOfflineSupport  = true,
            Visibility          = CapabilityVisibility.UserInvocable,
            StabilityLevel      = CapabilityStabilityLevel.Stable
        });
        return id;
    }

    private UserConfirmationDecision Answer(AuthorizationRequest request, PermissionGrantScope scope)
    {
        var decision = _evaluator.Authorize(request);
        Assert.Equal(AuthorizationOutcome.RequiresConfirmation, decision.Outcome);
        return new() { PromptId = decision.PromptSpec!.PromptId, Decision = scope, DecidedAt = DateTimeOffset.UtcNow };
    }

    private AuthorizationDecision Confirm(AuthorizationRequest request, PermissionGrantScope scope) =>
        _evaluator.Authorize(request with { UserConfirmation = Answer(request, scope) });

    [Fact]
    public void UnattendedApprovalRequired_DeniesWithoutPromptOrGrant()
    {
        var cap = RegisterThrowaway(RiskTier.Medium);
        var request = MakeRequest(cap, attended: false);
        var decision = _evaluator.Authorize(request);
        Assert.Equal(DenialCode.UnatendedContextForbidden, decision.Code);
        Assert.Null(decision.PromptSpec);
        Assert.Null(decision.Token);
        AssertNoStoredGrant(cap);
    }

    [Fact]
    public void SessionApproval_IsScopedToConversationAndRequiresAttendance()
    {
        var cap = RegisterThrowaway(RiskTier.High);
        var request = MakeRequest(cap, attended: true);
        var session = request.SessionId;
        Assert.Equal(AuthorizationOutcome.Authorized, Confirm(request, PermissionGrantScope.AllowForSession).Outcome);
        var next = MakeRequest(cap, attended: true);
        Assert.Equal(AuthorizationOutcome.RequiresConfirmation, _evaluator.Authorize(next).Outcome);
        Assert.Equal(AuthorizationOutcome.Authorized, _evaluator.Authorize(next with { SessionId = session }).Outcome);
        Assert.Equal(DenialCode.UnatendedContextForbidden,
            _evaluator.Authorize(next with { SessionId = session, IsAttendedSession = false }).Code);
        Assert.Equal(AuthorizationOutcome.RequiresConfirmation,
            _evaluator.Authorize(MakeRequest(RegisterThrowaway(RiskTier.High), attended: true) with { SessionId = session }).Outcome);
        AssertNoStoredGrant(cap);
    }

    [Fact]
    public void Approval_IsBoundToThePromptAndConsumedOnlyOnce()
    {
        var request = MakeRequest(RegisterThrowaway(RiskTier.High), attended: true);
        var answer = Answer(request, PermissionGrantScope.AllowOnce);
        var confirmed = request with { UserConfirmation = answer };
        Assert.Equal(AuthorizationOutcome.Denied, _evaluator.Authorize(confirmed with { SessionId = Guid.NewGuid() }).Outcome);
        Assert.Equal(AuthorizationOutcome.Denied, _evaluator.Authorize(confirmed with { Arguments = new { level = 75 } }).Outcome);
        Assert.Equal(AuthorizationOutcome.Denied, _evaluator.Authorize(confirmed with { IsAttendedSession = false }).Outcome);
        Assert.Equal(AuthorizationOutcome.Denied, _evaluator.Authorize(confirmed with
        {
            UserConfirmation = answer with { Decision = PermissionGrantScope.AllowPersistent }
        }).Outcome);
        Assert.Equal(AuthorizationOutcome.Authorized, _evaluator.Authorize(confirmed).Outcome);
        Assert.Equal(AuthorizationOutcome.Denied, _evaluator.Authorize(confirmed).Outcome);
        AssertNoStoredGrant(request.CapabilityId);
    }

    [Theory]
    [InlineData(RiskTier.Medium)]
    [InlineData(RiskTier.High)]
    [InlineData(RiskTier.Critical)]
    public void Authorize_UserAnswersDeny_ReturnsDenied(RiskTier tier)
    {
        var cap = RegisterThrowaway(tier);

        var decision = Confirm(MakeRequest(cap, attended: true), PermissionGrantScope.Deny);

        Assert.Equal(AuthorizationOutcome.Denied, decision.Outcome);
        Assert.Null(decision.Token);
    }

    [Theory]
    [InlineData(RiskTier.Medium)]
    [InlineData(RiskTier.Critical)]
    public void DenyOnce_StopsThisTaskWithoutAskingAgain_ButNotTheNextOne(RiskTier tier)
    {
        var cap = RegisterThrowaway(tier);
        var request = MakeRequest(cap, attended: true);
        Assert.Null(Confirm(request, PermissionGrantScope.DenyOnce).Token);

        // A retry or re-plan in the same task is refused without another prompt.
        var retry = _evaluator.Authorize(request);
        Assert.Equal(AuthorizationOutcome.Denied, retry.Outcome);
        Assert.Null(retry.PromptSpec);

        // The same conversation may ask again later, and nothing was stored.
        Assert.Equal(AuthorizationOutcome.RequiresConfirmation,
            _evaluator.Authorize(request with { CorrelationId = CorrelationId.New() }).Outcome);
        AssertNoStoredGrant(cap);
    }

    [Theory]
    [InlineData(RiskTier.Medium)]
    [InlineData(RiskTier.Critical)]
    public void DenyForSession_AppliesToThatConversationOnly(RiskTier tier)
    {
        var cap = RegisterThrowaway(tier);
        var request = MakeRequest(cap, attended: true);
        Assert.Null(Confirm(request, PermissionGrantScope.DenyForSession).Token);

        var later = _evaluator.Authorize(request with { CorrelationId = CorrelationId.New(), Arguments = new { level = 1 } });
        Assert.Equal(AuthorizationOutcome.Denied, later.Outcome);
        Assert.Equal(AuthorizationOutcome.RequiresConfirmation, _evaluator.Authorize(MakeRequest(cap, attended: true)).Outcome);
        AssertNoStoredGrant(cap);
    }

    [Fact]
    public void DenyForSession_ReplacesAnEarlierSessionApproval()
    {
        var cap = RegisterThrowaway(RiskTier.High);
        var request = MakeRequest(cap, attended: true);
        var waiting = Answer(request, PermissionGrantScope.DenyForSession);
        var other = request with { CorrelationId = CorrelationId.New() };
        Assert.NotNull(Confirm(other, PermissionGrantScope.AllowForSession).Token);

        Assert.Null(_evaluator.Authorize(request with { UserConfirmation = waiting }).Token);

        Assert.Equal(AuthorizationOutcome.Denied,
            _evaluator.Authorize(request with { CorrelationId = CorrelationId.New() }).Outcome);
    }

    [Theory]
    [InlineData(RiskTier.Medium)]
    [InlineData(RiskTier.Critical)]
    public void AlwaysDeny_SurvivesRestart_AndOnlyRevocationEndsIt(RiskTier tier)
    {
        var cap = RegisterThrowaway(tier);
        Confirm(MakeRequest(cap, attended: true), PermissionGrantScope.Deny);

        // A new evaluator and store over the same database is what a restart leaves.
        var store = new SqlitePermissionGrantStore(_sp.GetRequiredService<JARVIS.Infrastructure.Database.JarvisDatabase>(),
            new StubEventBus(), _sp.GetRequiredService<ILogger<SqlitePermissionGrantStore>>());
        var restarted = new PolicyEvaluator(store, _registry, _sp.GetRequiredService<ITokenIssuer>(),
            new StubJarvisLogger(), _sp.GetRequiredService<ILogger<PolicyEvaluator>>());
        var request = MakeRequest(cap, attended: true);
        Assert.Equal(AuthorizationOutcome.Denied, restarted.Authorize(request).Outcome);

        // Neither an invented approval nor an unattended caller gets past a stored denial.
        foreach (var scope in new[] { PermissionGrantScope.AllowOnce, PermissionGrantScope.AllowForSession, PermissionGrantScope.AllowPersistent })
            Assert.Null(restarted.Authorize(request with { UserConfirmation = new()
                { PromptId = Guid.NewGuid().ToString("N"), Decision = scope, DecidedAt = DateTimeOffset.UtcNow } }).Token);
        Assert.Equal(AuthorizationOutcome.Denied, restarted.Authorize(request with { IsAttendedSession = false }).Outcome);
        Assert.Contains(store.GetAllGrants(), g => g.CapabilityId == cap && g.Scope == PermissionGrantScope.Deny);

        store.RevokeGrant(cap, $"TEST.{cap.Value}");

        // Revoking brings the question back. It is not an approval.
        Assert.Equal(AuthorizationOutcome.RequiresConfirmation, restarted.Authorize(request).Outcome);
        AssertNoStoredGrant(cap);
    }

    [Theory]
    [InlineData(PermissionGrantScope.AllowOnce)]
    [InlineData(PermissionGrantScope.DenyOnce)]
    public void OneTimeAnswers_CannotBeStored(PermissionGrantScope scope)
    {
        var cap = RegisterThrowaway(RiskTier.Medium);
        Assert.Throws<ArgumentException>(() => _sp.GetRequiredService<IPermissionGrantStore>().RecordGrant(new()
        {
            CapabilityId = cap, PermissionScope = $"TEST.{cap.Value}", Scope = scope,
            GrantedAt = DateTimeOffset.UtcNow, GrantedViaPromptId = "x"
        }));
        AssertNoStoredGrant(cap);
    }

    [Fact]
    public void ConfirmEachUse_NeverOffersOrAcceptsASessionApproval()
    {
        var cap = RegisterThrowaway(RiskTier.Medium, confirmEachUse: true);
        var request = MakeRequest(cap, attended: true);
        Assert.DoesNotContain(PermissionGrantScope.AllowForSession, _evaluator.Authorize(request).PromptSpec!.AvailableScopes);
        Assert.Null(Confirm(request, PermissionGrantScope.AllowForSession).Token);
        Assert.NotNull(Confirm(request, PermissionGrantScope.AllowOnce).Token);
        Assert.Equal(AuthorizationOutcome.RequiresConfirmation, _evaluator.Authorize(request).Outcome);
    }

    /// <summary>"Always deny" is the only denial that outlives the conversation it was given in.</summary>
    [Fact]
    public void Authorize_AfterDeny_LaterCallsAreDeniedWithoutPrompt()
    {
        var cap = RegisterThrowaway(RiskTier.Medium);
        Confirm(MakeRequest(cap, attended: true), PermissionGrantScope.Deny);

        var later = _evaluator.Authorize(MakeRequest(cap, attended: true));

        Assert.Equal(AuthorizationOutcome.Denied, later.Outcome);
    }

    [Fact]
    public void Authorize_UserAnswersAllowOnce_StillAuthorized()
    {
        var cap = RegisterThrowaway(RiskTier.Medium);
        var decision = Confirm(MakeRequest(cap, attended: true), PermissionGrantScope.AllowOnce);
        Assert.Equal(AuthorizationOutcome.Authorized, decision.Outcome);
    }

    // ── Unknown capability → Denied (fail-closed) ─────────────────────────────

    [Fact]
    public void Authorize_UnknownCapability_ReturnsDenied()
    {
        var request = MakeRequest(new CapabilityId("CAP-UNKNOWN-999"), attended: true);
        var decision = _evaluator.Authorize(request);

        Assert.Equal(AuthorizationOutcome.Denied, decision.Outcome);
        Assert.Equal(DenialCode.UnknownCapability, decision.Code);
    }

    // ── Unattended + Medium escalation would apply if we had a Medium capability ──

    [Fact]
    public void Authorize_LowRisk_Unattended_StillAuthorized()
    {
        // Low risk stays Low regardless of attended status
        var request  = MakeRequest(CapabilityId.SetSystemVolume, attended: false);
        var decision = _evaluator.Authorize(request);

        Assert.Equal(AuthorizationOutcome.Authorized, decision.Outcome);
    }

    // ── Token properties ──────────────────────────────────────────────────────

    [Fact]
    public void Authorize_IssuedToken_IsNotExpiredImmediately()
    {
        var request  = MakeRequest(CapabilityId.SetSystemVolume, attended: true);
        var decision = _evaluator.Authorize(request);

        Assert.False(decision.Token!.IsExpired());
    }

    [Fact]
    public void Authorize_IssuedToken_HasFutureExpiry()
    {
        var request  = MakeRequest(CapabilityId.SetSystemVolume, attended: true);
        var decision = _evaluator.Authorize(request);

        Assert.True(decision.Token!.ExpiresAt > DateTimeOffset.UtcNow);
    }

    private void AssertNoStoredGrant(CapabilityId capability)
    {
        _sp.GetRequiredService<JARVIS.Infrastructure.Database.JarvisDatabase>().ExecuteWriteAsync(async connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM permission_grants WHERE capability_id = @capability";
            command.Parameters.AddWithValue("@capability", capability.Value);
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
        }).GetAwaiter().GetResult();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static AuthorizationRequest MakeRequest(
        CapabilityId capId,
        bool attended) => new()
    {
        CapabilityId             = capId,
        Arguments                = new { level = 50 },
        RequestingModuleIdentity = ModuleIdentity.OrchestrationKernel,
        CorrelationId            = CorrelationId.New(),
        IsAttendedSession        = attended,
        SessionId                = Guid.NewGuid()
    };
}

// ── Test doubles ──────────────────────────────────────────────────────────────

file sealed class StubEventBus : JARVIS.Contracts.Events.IEventBus
{
    public void Publish<T>(T evt) where T : JARVIS.Contracts.Events.JarvisEventBase { }
    public IDisposable Subscribe<T>(Func<T, Task> h) where T : JARVIS.Contracts.Events.JarvisEventBase
        => NullDisposable.Instance;
    private sealed class NullDisposable : IDisposable
    {
        public static readonly NullDisposable Instance = new();
        public void Dispose() { }
    }
}

file sealed class StubJarvisLogger : JARVIS.Contracts.Interfaces.IJarvisLogger
{
    public void LogDiagnostic(string msg, JARVIS.Contracts.Common.CorrelationId? c = null, object? d = null) { }
    public void LogUserActivity(string msg, JARVIS.Contracts.Common.CorrelationId c, object? d = null) { }
    public void LogAudit(JARVIS.Contracts.Interfaces.AuditEntry e) { }
}

file sealed class TestTokenValidatorBridge : ITokenValidator
{
    private readonly ITokenIssuer _issuer;
    public TestTokenValidatorBridge(ITokenIssuer issuer) => _issuer = issuer;
    public string? Validate(JARVIS.Contracts.Authorization.AuthorizationToken token,
        JARVIS.Contracts.Capabilities.CapabilityId expectedCap, object args)
        => _issuer.Validate(token, expectedCap, args);
}
