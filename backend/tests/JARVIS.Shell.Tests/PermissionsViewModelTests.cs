using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Shell.Services;
using JARVIS.Shell.ViewModels;
using Xunit;

namespace JARVIS.Shell.Tests;

public sealed class PermissionsViewModelTests
{
    [Fact]
    public void AskAgain_RemovesOnlyThatAnswer_AndLeavesAnAuditRecord()
    {
        var store = new Grants();
        store.Stored.Add(Grant(CapabilityId.CreateFolder));
        store.Stored.Add(Grant(CapabilityId.DeleteFile));
        var log = new Log();
        var viewModel = new PermissionsViewModel(store, new EmptyRegistry(), log);
        Assert.Equal(2, viewModel.Items.Count);

        viewModel.AskAgain(viewModel.Items.Single(i => i.Grant.CapabilityId == CapabilityId.CreateFolder));

        Assert.Equal(CapabilityId.DeleteFile, Assert.Single(viewModel.Items).Grant.CapabilityId);
        Assert.Equal(CapabilityId.CreateFolder, Assert.Single(store.Revoked));
        var entry = Assert.Single(log.Entries);
        Assert.Equal("PERMISSION-REVOKED", entry.EventCode);
        Assert.True(entry.IsSecurityRelevant);
    }

    // No window can be shown here, which is also what a cancelled or unanswerable prompt looks like.
    [Fact]
    public async Task PromptNobodyCanAnswer_DeniesThisRequestOnly()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var answer = await new PermissionPromptSurface().ShowPromptAsync(new ConfirmationPromptSpec
        {
            PromptId = "p", CapabilityId = "c", CapabilityDisplayName = "c", RiskTier = RiskTierDisplay.Medium,
            ScopeDescription = "s", RequestingModuleIdentity = "m",
            AvailableScopes = [PermissionGrantScope.AllowOnce, PermissionGrantScope.DenyOnce, PermissionGrantScope.Deny]
        }, cancelled.Token);
        Assert.Equal(PermissionGrantScope.DenyOnce, answer);
    }

    private static PermissionGrant Grant(CapabilityId id) => new()
    {
        CapabilityId = id, PermissionScope = "S", Scope = PermissionGrantScope.Deny,
        GrantedAt = DateTimeOffset.UtcNow, GrantedViaPromptId = "p"
    };

    private sealed class Grants : IPermissionGrantStore
    {
        public List<PermissionGrant> Stored { get; } = [];
        public List<CapabilityId> Revoked { get; } = [];
        public PermissionGrant? GetCurrentGrant(CapabilityId id, string scope, Guid sessionId = default) => null;
        public void RecordGrant(PermissionGrant grant) => throw new InvalidOperationException("This window never grants.");
        public void RevokeGrant(CapabilityId id, string scope)
        {
            Revoked.Add(id);
            Stored.RemoveAll(g => g.CapabilityId == id && g.PermissionScope == scope);
        }
        public IReadOnlyList<PermissionGrant> GetAllGrants() => [.. Stored];
    }

    private sealed class Log : IJarvisLogger
    {
        public List<AuditEntry> Entries { get; } = [];
        public void LogDiagnostic(string message, CorrelationId? correlationId = null, object? data = null) { }
        public void LogUserActivity(string message, CorrelationId correlationId, object? data = null) { }
        public void LogAudit(AuditEntry entry) => Entries.Add(entry);
    }

    private sealed class EmptyRegistry : ICapabilityRegistry
    {
        public CapabilityMetadata GetMetadata(CapabilityId capabilityId) => throw new KeyNotFoundException();
        public bool TryGetMetadata(CapabilityId capabilityId,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out CapabilityMetadata? metadata) { metadata = null; return false; }
        public IReadOnlyList<CapabilityMetadata> Discover(string? categoryCode = null,
            CapabilityVisibility? visibility = null, bool includeDeprecated = false) => [];
        public void Register(CapabilityMetadata metadata) { }
    }
}
