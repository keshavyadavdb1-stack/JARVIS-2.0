using System.Security.Cryptography;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.CapabilityPlatform;
using JARVIS.PolicyAndTrust;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>
/// Integration tests for the full IInvokeCapability dispatch pipeline:
///   PolicyEvaluator → TokenIssuer → CapabilityDispatcher → Handler
///
/// Verifies:
///   - Authorized path executes handler and returns Success
///   - Unauthorized token returns Unauthorized failure
///   - Quarantined capability returns Unsupported failure
///   - Concurrency ceiling returns Throttled
///   - Non-idempotent handler exception returns Indeterminate (CRIT-02)
/// </summary>
public sealed class CapabilityDispatchTests
{
    private readonly IServiceProvider    _sp;
    private readonly IAuthorizeExecution _policy;
    private readonly IInvokeCapability   _invoker;
    private readonly ICapabilityRegistry _registry;
    private readonly CapabilityHandlerResolver _resolver;
    private readonly CapabilityHealthTracker   _health;

    public CapabilityDispatchTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        // In-memory SQLite for tests
        services.AddSingleton<JARVIS.Infrastructure.Database.JarvisDatabase>(sp =>
        {
            var db = new JARVIS.Infrastructure.Database.JarvisDatabase(
                ":memory:",
                sp.GetRequiredService<ILogger<JARVIS.Infrastructure.Database.JarvisDatabase>>());
            db.InitializeAsync().GetAwaiter().GetResult();
            return db;
        });

        services.AddSingleton<JARVIS.Contracts.Events.IEventBus>(new StubEventBus());
        services.AddSingleton<IJarvisLogger>(new StubJarvisLogger());
        services.AddCapabilityPlatform();
        services.AddPolicyAndTrust(RandomNumberGenerator.GetBytes(32));

        // ITokenValidator bridge
        services.AddSingleton<ITokenValidator>(sp =>
            new TestTokenValidatorBridge(sp.GetRequiredService<ITokenIssuer>()));

        _sp       = services.BuildServiceProvider();
        _policy   = _sp.GetRequiredService<IAuthorizeExecution>();
        _invoker  = _sp.GetRequiredService<IInvokeCapability>();
        _registry = _sp.GetRequiredService<ICapabilityRegistry>();
        _resolver = _sp.GetRequiredService<CapabilityHandlerResolver>();
        _health   = _sp.GetRequiredService<CapabilityHealthTracker>();
    }

    // ── Authorized path: handler returns Success ──────────────────────────────

    [Fact]
    public async Task Invoke_WithValidToken_ReturnsSuccess()
    {
        var capId = RegisterTestCapability(RiskTier.Low, IdempotencyClass.Idempotent);
        RegisterHandler(capId, new SuccessHandler());

        var token = GetToken(capId);
        var result = await _invoker.InvokeAsync(capId, new { }, token, CorrelationId.New());

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }

    // ── Invalid token signature → Unauthorized ────────────────────────────────

    [Fact]
    public async Task Invoke_WithTamperedToken_ReturnsUnauthorized()
    {
        var capId = RegisterTestCapability(RiskTier.Low, IdempotencyClass.Idempotent);
        RegisterHandler(capId, new SuccessHandler());

        var token    = GetToken(capId);
        var tampered = token with { Signature = Convert.ToBase64String(new byte[32]) };

        var result = await _invoker.InvokeAsync(capId, new { }, tampered, CorrelationId.New());

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.Unauthorized, result.FailureCause);
    }

    // ── Token for wrong capability → Unauthorized ─────────────────────────────

    [Fact]
    public async Task Invoke_TokenForDifferentCapability_ReturnsUnauthorized()
    {
        var capA = RegisterTestCapability(RiskTier.Low, IdempotencyClass.Idempotent);
        var capB = RegisterTestCapability(RiskTier.Low, IdempotencyClass.Idempotent);
        RegisterHandler(capA, new SuccessHandler());
        RegisterHandler(capB, new SuccessHandler());

        var tokenForA = GetToken(capA);

        // Use token for A to invoke capability B
        var result = await _invoker.InvokeAsync(capB, new { }, tokenForA, CorrelationId.New());

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.Unauthorized, result.FailureCause);
    }

    // ── Replayed token → Unauthorized ─────────────────────────────────────────

    [Fact]
    public async Task Invoke_ReplayedToken_ReturnsUnauthorized()
    {
        var capId = RegisterTestCapability(RiskTier.Low, IdempotencyClass.Idempotent);
        RegisterHandler(capId, new SuccessHandler());

        var token  = GetToken(capId);
        var first  = await _invoker.InvokeAsync(capId, new { }, token, CorrelationId.New());
        var second = await _invoker.InvokeAsync(capId, new { }, token, CorrelationId.New()); // replay

        Assert.Equal(CapabilityResultOutcome.Success, first.Outcome);
        Assert.Equal(CapabilityResultOutcome.Failure, second.Outcome);
        Assert.Equal(CapabilityFailureCause.Unauthorized, second.FailureCause);
    }

    // ── Handler throws on NonIdempotent → Indeterminate (CRIT-02) ────────────

    [Fact]
    public async Task Invoke_NonIdempotentHandlerThrows_ReturnsIndeterminate()
    {
        // Use Low risk so authorization succeeds without confirmation prompt
        var capId = RegisterTestCapability(RiskTier.Low, IdempotencyClass.NonIdempotent);
        RegisterHandler(capId, new ThrowingHandler());

        var token  = GetToken(capId);
        var result = await _invoker.InvokeAsync(capId, new { }, token, CorrelationId.New());

        Assert.Equal(CapabilityResultOutcome.Indeterminate, result.Outcome);
        Assert.NotNull(result.ReconciliationGuidance);
    }

    // ── Handler throws on Idempotent → Failure ────────────────────────────────

    [Fact]
    public async Task Invoke_IdempotentHandlerThrows_ReturnsFailure()
    {
        // Use Low risk so authorization succeeds without confirmation
        var capId = RegisterTestCapability(RiskTier.Low, IdempotencyClass.Idempotent);
        RegisterHandler(capId, new ThrowingHandler());

        var token  = GetToken(capId);
        var result = await _invoker.InvokeAsync(capId, new { }, token, CorrelationId.New());

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
    }

    // ── Quarantined capability → Unsupported ──────────────────────────────────

    [Fact]
    public async Task Invoke_QuarantinedCapability_ReturnsUnsupported()
    {
        var capId = RegisterTestCapability(RiskTier.Low, IdempotencyClass.Idempotent);
        RegisterHandler(capId, new SuccessHandler());

        // Force into quarantine by simulating 5 failures
        for (int i = 0; i < 5; i++)
            _health.RecordFailure(capId, "test failure");

        var token  = GetToken(capId);
        var result = await _invoker.InvokeAsync(capId, new { }, token, CorrelationId.New());

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.Unsupported, result.FailureCause);
    }

    // ── F35: cancellation / timeout of a running non-idempotent action → Indeterminate ──

    [Fact]
    public async Task Invoke_NonIdempotentTimesOut_ReturnsIndeterminate()
    {
        var capId = RegisterTestCapability(RiskTier.Low, IdempotencyClass.NonIdempotent, TimeSpan.FromMilliseconds(100));
        RegisterHandler(capId, new BlockingHandler());

        var result = await _invoker.InvokeAsync(capId, new { }, GetToken(capId), CorrelationId.New());

        Assert.Equal(CapabilityResultOutcome.Indeterminate, result.Outcome);
        Assert.NotNull(result.ReconciliationGuidance);
    }

    [Fact]
    public async Task Invoke_NonIdempotentCancelledByCaller_ReturnsIndeterminate()
    {
        var capId = RegisterTestCapability(RiskTier.Low, IdempotencyClass.NonIdempotent);
        RegisterHandler(capId, new BlockingHandler());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var result = await _invoker.InvokeAsync(capId, new { }, GetToken(capId), CorrelationId.New(),
            cancellationToken: cts.Token);

        Assert.Equal(CapabilityResultOutcome.Indeterminate, result.Outcome);
    }

    [Fact]
    public async Task Invoke_IdempotentTimesOut_ReturnsFailure()
    {
        var capId = RegisterTestCapability(RiskTier.Low, IdempotencyClass.Idempotent, TimeSpan.FromMilliseconds(100));
        RegisterHandler(capId, new BlockingHandler());

        var result = await _invoker.InvokeAsync(capId, new { }, GetToken(capId), CorrelationId.New());

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
    }

    // ── F34: a per-capability refusal must not leak a global slot ────────────────

    [Fact]
    public async Task PerCapabilityThrottle_DoesNotShrinkGlobalCeiling()
    {
        var busy = RegisterTestCapability(RiskTier.Low, IdempotencyClass.Idempotent);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RegisterHandler(busy, new GatedHandler(gate.Task));

        // Fill the per-capability limit (8), then get refused 40 times.
        var running = Enumerable.Range(0, 8)
            .Select(_ => _invoker.InvokeAsync(busy, new { }, GetToken(busy), CorrelationId.New()))
            .ToList();
        for (var i = 0; i < 40; i++)
        {
            var refused = await _invoker.InvokeAsync(busy, new { }, GetToken(busy), CorrelationId.New());
            Assert.Equal(CapabilityFailureCause.Throttled, refused.FailureCause);
        }
        gate.SetResult();
        await Task.WhenAll(running);

        // The global ceiling (32) must still be whole: 32 concurrent calls across 4 capabilities.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var caps = Enumerable.Range(0, 4).Select(_ =>
        {
            var id = RegisterTestCapability(RiskTier.Low, IdempotencyClass.Idempotent);
            RegisterHandler(id, new GatedHandler(release.Task));
            return id;
        }).ToList();
        var calls = Enumerable.Range(0, 32)
            .Select(i => _invoker.InvokeAsync(caps[i % 4], new { }, GetToken(caps[i % 4]), CorrelationId.New()))
            .ToList();
        release.SetResult();
        var results = await Task.WhenAll(calls);

        Assert.All(results, r => Assert.Equal(CapabilityResultOutcome.Success, r.Outcome));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private int _capCounter;

    private CapabilityId RegisterTestCapability(RiskTier risk, IdempotencyClass idempotency, TimeSpan? timeout = null)
    {
        var id = new CapabilityId($"CAP-TEST-{++_capCounter:D3}");
        _registry.Register(new CapabilityMetadata
        {
            CapabilityId     = id,
            Version          = SemanticVersion.V1,
            DisplayName      = $"Test Capability {_capCounter}",
            Description      = "Test",
            CategoryCode     = "TEST",
            OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
            RiskTier         = risk,
            PermissionScope  = "TEST.All",
            IdempotencyClass = idempotency,
            DefaultTimeout   = timeout ?? TimeSpan.FromSeconds(5),
            MaxTimeout       = TimeSpan.FromSeconds(10),
            SupportsCancellation = false,
            CancellationUnsupportedReason = "Test",
            SupportsCompensation = false,
            FullOfflineSupport   = true,
            Visibility           = CapabilityVisibility.UserInvocable,
            StabilityLevel       = CapabilityStabilityLevel.Stable
        });
        return id;
    }

    private void RegisterHandler(CapabilityId id, ICapabilityHandler handler)
        => _resolver.Register(id, handler);

    private AuthorizationToken GetToken(CapabilityId capId)
    {
        var request = new AuthorizationRequest
        {
            CapabilityId             = capId,
            Arguments                = new { },
            RequestingModuleIdentity = ModuleIdentity.OrchestrationKernel,
            CorrelationId            = CorrelationId.New(),
            IsAttendedSession        = true
        };
        var decision = _policy.Authorize(request);
        Assert.Equal(AuthorizationOutcome.Authorized, decision.Outcome);
        return decision.Token!;
    }
}

// ── Test doubles ──────────────────────────────────────────────────────────────

file sealed class SuccessHandler : ICapabilityHandler
{
    public Task<CapabilityResult> ExecuteAsync(object arguments, CancellationToken ct)
        => Task.FromResult(CapabilityResult.Success(new { done = true }));
}

file sealed class ThrowingHandler : ICapabilityHandler
{
    public Task<CapabilityResult> ExecuteAsync(object arguments, CancellationToken ct)
        => throw new InvalidOperationException("Simulated handler failure");
}

file sealed class StubEventBus : JARVIS.Contracts.Events.IEventBus
{
    public void Publish<T>(T evt) where T : JARVIS.Contracts.Events.JarvisEventBase { }
    public IDisposable Subscribe<T>(Func<T, Task> handler) where T : JARVIS.Contracts.Events.JarvisEventBase
        => NullDisposable.Instance;
    private sealed class NullDisposable : IDisposable
    {
        public static readonly NullDisposable Instance = new();
        public void Dispose() { }
    }
}

file sealed class StubJarvisLogger : IJarvisLogger
{
    public void LogDiagnostic(string msg, CorrelationId? c = null, object? d = null) { }
    public void LogUserActivity(string msg, CorrelationId c, object? d = null) { }
    public void LogAudit(AuditEntry e) { }
}

file sealed class TestTokenValidatorBridge : ITokenValidator
{
    private readonly ITokenIssuer _issuer;
    public TestTokenValidatorBridge(ITokenIssuer issuer) => _issuer = issuer;
    public string? Validate(AuthorizationToken token, CapabilityId expectedCap, object args)
        => _issuer.Validate(token, expectedCap, args);
}

file sealed class BlockingHandler : ICapabilityHandler
{
    public async Task<CapabilityResult> ExecuteAsync(object arguments, CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return CapabilityResult.Success(new { });
    }
}

file sealed class GatedHandler(Task gate) : ICapabilityHandler
{
    public async Task<CapabilityResult> ExecuteAsync(object arguments, CancellationToken ct)
    {
        await gate;
        return CapabilityResult.Success(new { });
    }
}
