using System.Collections.ObjectModel;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.Shell.ViewModels;

/// <summary>One stored answer, as shown in the Permissions window.</summary>
public sealed record StoredPermission(PermissionGrant Grant, string Name, string Decision, string Since);

/// <summary>
/// Lists the permission answers that outlive a conversation and lets the user take one back.
/// This window is the only caller of RevokeGrant: no capability, plan, plugin, web page or test
/// endpoint reaches it. Taking an answer back makes JARVIS ask again; it never approves anything.
/// </summary>
public sealed class PermissionsViewModel
{
    private readonly IPermissionGrantStore _grants;
    private readonly ICapabilityRegistry _registry;
    private readonly IJarvisLogger _logger;

    public PermissionsViewModel(IPermissionGrantStore grants, ICapabilityRegistry registry, IJarvisLogger logger)
    {
        _grants = grants;
        _registry = registry;
        _logger = logger;
        Refresh();
    }

    public ObservableCollection<StoredPermission> Items { get; } = [];

    public void Refresh()
    {
        Items.Clear();
        foreach (var grant in _grants.GetAllGrants().OrderByDescending(g => g.GrantedAt))
            Items.Add(new StoredPermission(grant,
                _registry.TryGetMetadata(grant.CapabilityId, out var metadata) && metadata is not null
                    ? metadata.DisplayName : grant.CapabilityId.Value,
                grant.Scope == PermissionGrantScope.Deny ? "Always denied" : "Always allowed",
                grant.GrantedAt.ToLocalTime().ToString("d MMM yyyy")));
    }

    public void AskAgain(StoredPermission item)
    {
        _grants.RevokeGrant(item.Grant.CapabilityId, item.Grant.PermissionScope);
        _logger.LogAudit(new AuditEntry
        {
            EventCode           = "PERMISSION-REVOKED",
            CorrelationId       = CorrelationId.New(),
            ActorModuleIdentity = ModuleIdentity.ProductShell,
            CapabilityId        = item.Grant.CapabilityId.Value,
            Outcome             = "Revoked",
            Detail              = $"User removed the stored answer '{item.Grant.Scope}' in the Permissions window",
            Timestamp           = DateTimeOffset.UtcNow,
            IsSecurityRelevant  = true
        });
        Refresh();
    }
}
