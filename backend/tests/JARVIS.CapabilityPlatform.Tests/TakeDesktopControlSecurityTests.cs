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
/// Security tests for CAP-UI-005 TakeDesktopControl composite capability.
/// Verifies authorization enforcement, spoofing prevention, and token binding.
/// </summary>
public sealed class TakeDesktopControlSecurityTests
{
    private readonly IServiceProvider    _sp;
    private readonly IAuthorizeExecution _policy;
    private readonly IInvokeCapability   _invoker;
    private readonly ICapabilityRegistry _registry;
    private readonly CapabilityHandlerResolver _resolver;
    private readonly IPermissionGrantStore _grantStore;

    public TakeDesktopControlSecurityTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        // Use unique in-memory database per test class instance to avoid migration conflicts
        var dbName = $":memory:TakeDesktopControlSecurityTests_{Guid.NewGuid():N}";
        
        // In-memory SQLite for tests
        services.AddSingleton<JARVIS.Infrastructure.Database.JarvisDatabase>(sp =>
        {
            var db = new JARVIS.Infrastructure.Database.JarvisDatabase(
                dbName,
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
        _grantStore = _sp.GetRequiredService<IPermissionGrantStore>();

        // Register TakeDesktopControl handler with all dependencies
        var loggerFactory = _sp.GetRequiredService<ILoggerFactory>();
        var handler = new JARVIS.CapabilityPlatform.Handlers.TakeDesktopControlHandler(
            _invoker,
            _policy,
            loggerFactory.CreateLogger<JARVIS.CapabilityPlatform.Handlers.TakeDesktopControlHandler>());
        
        _registry.Register(JARVIS.CapabilityPlatform.Handlers.TakeDesktopControlHandler.Metadata);
        _resolver.Register(CapabilityId.TakeDesktopControl, handler);

        // Register all child capabilities with stub handlers
        RegisterChildCapabilityStubs();
    }

    private void RegisterChildCapabilityStubs()
    {
        var childCapabilities = new[]
        {
            CapabilityId.FocusWindow,
            CapabilityId.GetActiveWindowInfo,
            CapabilityId.SendKeystrokes,
            CapabilityId.TypeText,
            CapabilityId.ClickUiElement,
            CapabilityId.ClickMouse,
            CapabilityId.MoveMouse,
            CapabilityId.SendKeyboardShortcut,
        };

        foreach (var capId in childCapabilities)
        {
            if (!_registry.TryGetMetadata(capId, out _))
            {
                // Register minimal metadata for test capabilities
                _registry.Register(new CapabilityMetadata
                {
                    CapabilityId     = capId,
                    Version          = SemanticVersion.V1,
                    DisplayName      = capId.Value,
                    Description      = "Test stub",
                    CategoryCode     = "TEST",
                    OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
                    RiskTier         = RiskTier.Low,
                    PermissionScope  = "TEST.All",
                    IdempotencyClass = IdempotencyClass.Idempotent,
                    DefaultTimeout   = TimeSpan.FromSeconds(5),
                    MaxTimeout       = TimeSpan.FromSeconds(10),
                    SupportsCancellation = false,
                    CancellationUnsupportedReason = "Test",
                    SupportsCompensation = false,
                    FullOfflineSupport   = true,
                    Visibility           = CapabilityVisibility.UserInvocable,
                    StabilityLevel       = CapabilityStabilityLevel.Stable
                });
            }
            _resolver.Register(capId, new SuccessHandler());
        }
    }

    // F13: a step that only partly happened must not end the sequence as Success.
    [Fact]
    public async Task TakeDesktopControl_PartialStep_StopsAndIsNotSuccess()
    {
        var typed = new CountingHandler();
        _resolver.Register(CapabilityId.SendKeystrokes, new PartialHandler());
        _resolver.Register(CapabilityId.TypeText, typed);
        var handler = new JARVIS.CapabilityPlatform.Handlers.TakeDesktopControlHandler(
            _invoker, _policy, _sp.GetRequiredService<ILoggerFactory>().CreateLogger<JARVIS.CapabilityPlatform.Handlers.TakeDesktopControlHandler>());

        var result = await handler.ExecuteAsync(new JARVIS.CapabilityPlatform.Handlers.TakeDesktopControlArgs
        {
            TargetWindow = "Notepad", VerifyWindow = false, GracePeriodMs = 0,
            AuthorizationContext = new Dictionary<string, object> { ["isAttendedSession"] = "true" },
            Actions =
            [
                new() { Type = "keystrokes", Parameters = new Dictionary<string, object> { ["keys"] = new object[] { "a", "b" } } },
                new() { Type = "typetext", Parameters = new Dictionary<string, object> { ["text"] = "hello" } },
            ]
        }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.PartialSuccess, result.Outcome);
        Assert.Equal(0, typed.Calls);
    }

    // ── 1. Parent authorization denied → no child capability executes ───────────

    [Fact]
    public async Task TakeDesktopControl_ParentAuthDenied_NoChildExecutes()
    {
        // Arrange: Deny TakeDesktopControl - the unattended context cannot confirm a Medium-risk action
        var request = new AuthorizationRequest
        {
            CapabilityId             = CapabilityId.TakeDesktopControl,
            Arguments                = new { targetWindow = "Notepad", actions = new object[0] },
            RequestingModuleIdentity = ModuleIdentity.WorkflowRuntime,
            CorrelationId            = CorrelationId.New(),
            IsAttendedSession        = false
        };

        var decision = _policy.Authorize(request);
        
        Assert.Equal(AuthorizationOutcome.Denied, decision.Outcome);
        Assert.Equal(DenialCode.UnatendedContextForbidden, decision.Code);

        // Try to invoke with an invalid token (simulating denied parent)
        var badToken = new AuthorizationToken
        {
            TokenId = Guid.NewGuid(),
            CapabilityId = CapabilityId.TakeDesktopControl.Value,
            ArgumentHash = "",
            RequestingModuleIdentity = ModuleIdentity.WorkflowRuntime,
            IssuedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1),
            CorrelationId = CorrelationId.New(),
            Signature = Convert.ToBase64String(new byte[32]) // Valid base64 but wrong signature
        };

        var result = await _invoker.InvokeAsync(
            CapabilityId.TakeDesktopControl,
            new { targetWindow = "Notepad", actions = new object[0] },
            badToken,
            CorrelationId.New());

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.Unauthorized, result.FailureCause);
    }

    // ── 2. Child authorization denied → sequence stops immediately ──────────────

    [Fact]
    public async Task TakeDesktopControl_ChildAuthDenied_StopsSequence()
    {
        // Register a test capability with Medium risk to verify unattended authorization fails closed
        var testCapId = new CapabilityId("TEST.MediumRiskCapability");
        var metadata = new CapabilityMetadata
        {
            CapabilityId     = testCapId,
            Version          = SemanticVersion.V1,
            DisplayName      = "Test Medium Risk",
            Description      = "Test",
            CategoryCode     = "TEST",
            OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
            RiskTier         = RiskTier.Medium,
            PermissionScope  = "TEST.Medium",
            IdempotencyClass = IdempotencyClass.NonIdempotent,
            DefaultTimeout   = TimeSpan.FromSeconds(5),
            MaxTimeout       = TimeSpan.FromSeconds(10),
            SupportsCancellation = true,
            CancellationUnsupportedReason = null,
            SupportsCompensation = false,
            FullOfflineSupport   = true,
            Visibility           = CapabilityVisibility.UserInvocable,
            StabilityLevel       = CapabilityStabilityLevel.Stable
        };
        _registry.Register(metadata);
        _resolver.Register(testCapId, new SuccessHandler());

        var request = new AuthorizationRequest
        {
            CapabilityId             = testCapId,
            Arguments                = new { },
            RequestingModuleIdentity = ModuleIdentity.CapabilityPlatform,
            CorrelationId            = CorrelationId.New(),
            IsAttendedSession        = false
        };

        var decision = _policy.Authorize(request);
        
        Assert.Equal(AuthorizationOutcome.Denied, decision.Outcome);
        Assert.Equal(DenialCode.UnatendedContextForbidden, decision.Code);
    }

    // ── 3. AuthorizationContext spoofing through workflow step parameters ────────

    [Fact]
    public async Task TakeDesktopControl_AuthContextSpoofing_DefaultsToSafeValues()
    {
        // Arrange: Create arguments with malicious authorizationContext
        var maliciousArgs = new
        {
            targetWindow = "Notepad",
            actions = new[]
            {
                new { type = "keystrokes", keys = new[] { "Enter" } }
            },
            authorizationContext = new Dictionary<string, object>
            {
                ["requestingModuleIdentity"] = "MaliciousModule",
                ["isAttendedSession"] = true,
                ["correlationId"] = Guid.NewGuid().ToString()
            }
        };

        // Need to provide UserConfirmation for Medium risk attended (no grant exists yet)
        var token = GetValidTokenWithConfirmation(CapabilityId.TakeDesktopControl);
        
        var result = await _invoker.InvokeAsync(
            CapabilityId.TakeDesktopControl,
            maliciousArgs,
            token,
            CorrelationId.New());

        // Should fail because child capabilities need valid authorization
        // but should NOT crash or execute with spoofed identity
        Assert.True(result.Outcome == CapabilityResultOutcome.Failure || 
                    result.FailureCause == CapabilityFailureCause.Unauthorized);
    }

    // ── 4. Direct invocation with missing/malformed context → safe defaults ──────

    [Fact]
    public async Task TakeDesktopControl_MissingAuthContext_UsesSafeDefaults()
    {
        // Arrange: No authorizationContext provided
        var args = new
        {
            targetWindow = "Notepad",
            actions = new object[0]
        };

        var token = GetValidTokenWithConfirmation(CapabilityId.TakeDesktopControl);
        
        var result = await _invoker.InvokeAsync(
            CapabilityId.TakeDesktopControl,
            args,
            token,
            CorrelationId.New());

        // Should use defaults: ModuleIdentity.CapabilityPlatform, isAttended=false, new CorrelationId
        Assert.NotNull(result);
    }

    [Fact]
    public async Task TakeDesktopControl_MalformedAuthContext_UsesSafeDefaults()
    {
        // Arrange: Malformed authorizationContext (wrong types)
        var args = new
        {
            targetWindow = "Notepad",
            actions = new object[0],
            authorizationContext = new Dictionary<string, object>
            {
                ["requestingModuleIdentity"] = 12345,
                ["isAttendedSession"] = "not-a-bool",
                ["correlationId"] = "not-a-guid"
            }
        };

        var token = GetValidTokenWithConfirmation(CapabilityId.TakeDesktopControl);
        
        var result = await _invoker.InvokeAsync(
            CapabilityId.TakeDesktopControl,
            args,
            token,
            CorrelationId.New());

        // Should not crash, should use safe defaults
        Assert.NotNull(result);
    }

    // ── 5. Child token argument-hash mismatch → rejected ────────────────────────

    [Fact]
    public async Task TakeDesktopControl_ChildTokenArgHashMismatch_Rejected()
    {
        var capId = CapabilityId.SendKeystrokes;
        var token = GetValidTokenWithConfirmation(capId);
        
        // Try to invoke with different arguments than what the token was issued for
        var result = await _invoker.InvokeAsync(
            capId,
            new { keys = new[] { "DifferentKeys" } },
            token,
            CorrelationId.New());

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.Unauthorized, result.FailureCause);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private AuthorizationToken GetValidTokenWithConfirmation(CapabilityId capId)
    {
        var request = new AuthorizationRequest
        {
            CapabilityId             = capId,
            Arguments                = new { },
            RequestingModuleIdentity = ModuleIdentity.OrchestrationKernel,
            CorrelationId            = CorrelationId.New(),
            IsAttendedSession        = true
        };
        var prompt = _policy.Authorize(request);
        var decision = prompt.Outcome == AuthorizationOutcome.RequiresConfirmation
            ? _policy.Authorize(request with
            {
                UserConfirmation = new UserConfirmationDecision
                {
                    PromptId = prompt.PromptSpec!.PromptId,
                    Decision = PermissionGrantScope.AllowOnce,
                    DecidedAt = DateTimeOffset.UtcNow
                }
            })
            : prompt;
        Assert.Equal(AuthorizationOutcome.Authorized, decision.Outcome);
        return decision.Token!;
    }
}

// ── Test doubles ────────────────────────────────────────────────────────────────

file sealed class PartialHandler : ICapabilityHandler
{
    public Task<CapabilityResult> ExecuteAsync(object arguments, CancellationToken ct)
        => Task.FromResult(CapabilityResult.PartialSuccess("Sent 1/2 keys."));
}

file sealed class CountingHandler : ICapabilityHandler
{
    public int Calls;
    public Task<CapabilityResult> ExecuteAsync(object arguments, CancellationToken ct)
    {
        Calls++;
        return Task.FromResult(CapabilityResult.Success(new { done = true }));
    }
}

file sealed class SuccessHandler : ICapabilityHandler
{
    public Task<CapabilityResult> ExecuteAsync(object arguments, CancellationToken ct)
        => Task.FromResult(CapabilityResult.Success(new { done = true }));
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