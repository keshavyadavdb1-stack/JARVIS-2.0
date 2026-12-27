using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.MemoryAndKnowledge.Tests;

/// <summary>
/// F40: production wires MemoryAccessControlService WITH the audit log. Auditing from inside the
/// ExecuteWriteAsync callback re-entered the database's non-reentrant lock and never returned.
/// </summary>
public sealed class AccessControlAuditDeadlockTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jarvis-acl-audit-{Guid.NewGuid():N}.db");
    private JarvisDatabase _db = null!;
    private MemoryAccessControlService _accessControl = null!;

    public async Task InitializeAsync()
    {
        _db = new JarvisDatabase(_dbPath, NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();
        var audit = new MemoryAuditLogService(_db, NullLogger<MemoryAuditLogService>.Instance);
        _accessControl = new MemoryAccessControlService(_db, NullLogger<MemoryAccessControlService>.Instance, audit);
    }

    public Task DisposeAsync()
    {
        _db?.Dispose();
        try { File.Delete(_dbPath); } catch { /* ignore */ }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task GrantAccess_WithAuditLog_CompletesAndGrantsAccess()
    {
        await _accessControl.GrantAccessAsync("CAP-TEST-AUDIT", PrivacyTier.Sensitive)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(await _accessControl.CanReadAsync(PrivacyTier.Sensitive, "CAP-TEST-AUDIT"));
    }

    [Fact]
    public async Task RevokeAccess_WithAuditLog_CompletesAndRevokes()
    {
        await _accessControl.GrantAccessAsync("CAP-TEST-AUDIT", PrivacyTier.Sensitive)
            .WaitAsync(TimeSpan.FromSeconds(30));
        await _accessControl.RevokeAccessAsync("CAP-TEST-AUDIT")
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(await _accessControl.CanReadAsync(PrivacyTier.Sensitive, "CAP-TEST-AUDIT"));
    }
}
