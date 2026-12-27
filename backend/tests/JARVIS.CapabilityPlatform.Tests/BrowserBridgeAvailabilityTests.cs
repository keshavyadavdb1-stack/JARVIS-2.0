using System.Security.Cryptography;
using JARVIS.CapabilityPlatform.Browser;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.PolicyAndTrust;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Tests;

public sealed class BrowserBridgeAvailabilityTests
{
    [Theory]
    [InlineData("CAP-BROW-002")]
    [InlineData("CAP-BROW-003")]
    [InlineData("CAP-BROW-004")]
    public void DisabledBridge_MakesBridgeDependentCapabilitiesUnavailable(string capabilityId)
    {
        var availability = new BrowserBridgeCapabilityAvailability(false);
        var id = new CapabilityId(capabilityId);

        Assert.False(availability.IsAvailable(id));
        Assert.Contains("BrowserBridge:Enabled", availability.UnavailableReason(id));
        Assert.Contains("restart", availability.UnavailableReason(id), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("CAP-BROW-001")]
    [InlineData("CAP-BROW-005")]
    [InlineData("CAP-NET-001")]
    [InlineData("CAP-SRCH-002")]
    [InlineData("CAP-EXT-001")]
    public void DisabledBridge_KeepsOrdinaryCapabilitiesAvailable(string capabilityId)
    {
        var availability = new BrowserBridgeCapabilityAvailability(false);
        var id = new CapabilityId(capabilityId);

        Assert.True(availability.IsAvailable(id));
        Assert.Null(availability.UnavailableReason(id));
    }

    [Fact]
    public void EnabledBridge_MakesAllBridgeCapabilitiesAvailable()
    {
        var availability = new BrowserBridgeCapabilityAvailability(true);

        Assert.True(availability.IsAvailable(CapabilityId.ExtractPageContent));
        Assert.True(availability.IsAvailable(CapabilityId.FillWebForm));
        Assert.True(availability.IsAvailable(CapabilityId.SubmitWebForm));
        Assert.Null(availability.UnavailableReason(CapabilityId.FillWebForm));
    }

    [Fact]
    public async Task DisabledBridge_DispatcherRefusesExecutionWithAccurateExplanation()
    {
        var (invoker, policy, registry, resolver) = BuildDispatcher(new BrowserBridgeCapabilityAvailability(false));
        var calls = new CountingHandler();
        registry.Register(ExtractPageContentHandler.Metadata);
        resolver.Register(CapabilityId.ExtractPageContent, calls);

        var arguments = new { };
        var result = await invoker.InvokeAsync(CapabilityId.ExtractPageContent, arguments,
            Token(policy, CapabilityId.ExtractPageContent, arguments), CorrelationId.New());

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.Unsupported, result.FailureCause);
        Assert.Contains("BrowserBridge:Enabled", result.FailureMessage);
        Assert.Equal(0, calls.Calls);
    }

    [Fact]
    public async Task DisabledBridge_DispatcherStillRunsOrdinaryCapabilities()
    {
        var (invoker, policy, registry, resolver) = BuildDispatcher(new BrowserBridgeCapabilityAvailability(false));
        var calls = new CountingHandler();
        registry.Register(OpenUrlHandler.Metadata);
        resolver.Register(CapabilityId.OpenUrl, calls);

        var arguments = new { };
        var result = await invoker.InvokeAsync(CapabilityId.OpenUrl, arguments,
            Token(policy, CapabilityId.OpenUrl, arguments), CorrelationId.New());

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal(1, calls.Calls);
    }

    private static (IInvokeCapability, IAuthorizeExecution, ICapabilityRegistry, CapabilityHandlerResolver) BuildDispatcher(
        ICapabilityAvailability availability)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<JARVIS.Infrastructure.Database.JarvisDatabase>(sp =>
        {
            var db = new JARVIS.Infrastructure.Database.JarvisDatabase(
                ":memory:",
                sp.GetRequiredService<ILogger<JARVIS.Infrastructure.Database.JarvisDatabase>>());
            db.InitializeAsync().GetAwaiter().GetResult();
            return db;
        });
        services.AddSingleton<IEventBus>(new StubBus());
        services.AddSingleton<IJarvisLogger>(new StubLog());
        services.AddCapabilityPlatform();
        services.AddPolicyAndTrust(RandomNumberGenerator.GetBytes(32));
        services.AddSingleton<ITokenValidator>(sp => new IssuerValidator(sp.GetRequiredService<ITokenIssuer>()));
        services.AddSingleton(availability);

        var provider = services.BuildServiceProvider();
        return (provider.GetRequiredService<IInvokeCapability>(),
            provider.GetRequiredService<IAuthorizeExecution>(),
            provider.GetRequiredService<ICapabilityRegistry>(),
            provider.GetRequiredService<CapabilityHandlerResolver>());
    }

    private static AuthorizationToken Token(IAuthorizeExecution policy, CapabilityId id, object arguments)
    {
        var decision = policy.Authorize(new AuthorizationRequest
        {
            CapabilityId = id,
            Arguments = arguments,
            RequestingModuleIdentity = ModuleIdentity.OrchestrationKernel,
            CorrelationId = CorrelationId.New(),
            IsAttendedSession = true
        });
        Assert.Equal(AuthorizationOutcome.Authorized, decision.Outcome);
        return decision.Token!;
    }

    private sealed class CountingHandler : ICapabilityHandler
    {
        public int Calls { get; private set; }
        public Task<CapabilityResult> ExecuteAsync(object arguments, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(CapabilityResult.Success(new { ok = true }));
        }
    }

    private sealed class IssuerValidator(ITokenIssuer issuer) : ITokenValidator
    {
        public string? Validate(AuthorizationToken token, CapabilityId expectedCapabilityId, object arguments) =>
            issuer.Validate(token, expectedCapabilityId, arguments);
    }

    private sealed class StubBus : IEventBus
    {
        public void Publish<T>(T evt) where T : JarvisEventBase { }
        public IDisposable Subscribe<T>(Func<T, Task> handler) where T : JarvisEventBase => new D();
        private sealed class D : IDisposable { public void Dispose() { } }
    }

    private sealed class StubLog : IJarvisLogger
    {
        public void LogDiagnostic(string message, CorrelationId? correlationId = null, object? data = null) { }
        public void LogUserActivity(string message, CorrelationId correlationId, object? data = null) { }
        public void LogAudit(AuditEntry entry) { }
    }
}
