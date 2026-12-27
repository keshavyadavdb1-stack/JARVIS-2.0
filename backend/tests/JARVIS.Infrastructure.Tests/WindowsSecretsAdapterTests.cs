using System.Security.AccessControl;
using System.Security.Principal;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Secrets;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Infrastructure.Tests;

/// <summary>
/// IFC-IP-01 — ISecretsAdapter (Windows/DPAPI implementation).
/// Threat Model §9: OS-native secure storage, sole access path, values never
/// logged, every access attempt audited (success or denial).
///
/// Note: DPAPI is Windows-only; this project targets net10.0-windows and runs
/// on Windows (local dev + CI's windows-latest runner).
/// </summary>
public sealed class WindowsSecretsAdapterTests : IDisposable
{
    private readonly string _vaultDir = Path.Combine(Path.GetTempPath(), $"jarvis-secrets-test-{Guid.NewGuid():N}");
    private readonly FakeJarvisLogger _jarvisLogger = new();
    private readonly WindowsSecretsAdapter _adapter;

    public WindowsSecretsAdapterTests()
    {
        _adapter = new WindowsSecretsAdapter(_vaultDir, _jarvisLogger, NullLogger<WindowsSecretsAdapter>.Instance);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_vaultDir)) Directory.Delete(_vaultDir, recursive: true); }
        catch { /* best-effort temp cleanup */ }
    }

    private const string Owner = "JARVIS.Infrastructure";
    private const string Other = "JARVIS.SomeOtherModule";

    [Fact]
    public void VaultDoesNotInheritOrdinaryUsersAccess()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var unrelated = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var parent = Directory.CreateTempSubdirectory("jarvis-shared-vault-fixture-");
        try
        {
            var acl = parent.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(unrelated, FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            parent.SetAccessControl(acl);
            var vault = Directory.CreateDirectory(Path.Combine(parent.FullName, "vault"));
            var secrets = vault.CreateSubdirectory("secrets");
            Assert.Contains(secrets.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>(), rule => rule.IdentityReference.Equals(unrelated));

            _ = new WindowsSecretsAdapter(vault.FullName, _jarvisLogger, NullLogger<WindowsSecretsAdapter>.Instance);
            foreach (var directory in new[] { vault, secrets })
            {
                var effective = directory.GetAccessControl();
                Assert.True(effective.AreAccessRulesProtected);
                // The account Windows gives new folders to: the user, or Administrators when run elevated.
                Assert.Equal(identity.Owner, effective.GetOwner(typeof(SecurityIdentifier)));
                var rules = effective.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
                Assert.Equal(3, rules.Length);
                foreach (var sid in new[] { user, system, administrators })
                    Assert.Contains(rules, rule => rule.IdentityReference.Equals(sid) &&
                        rule.AccessControlType == AccessControlType.Allow && rule.FileSystemRights == FileSystemRights.FullControl);
            }
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task OldSetupProviderKeyIsReadableByGatewayAndCanBeRotated()
    {
        const string name = "AI:GroqApiKey";
        var path = Path.Combine(_vaultDir, "secrets", "AI_GroqApiKey.secret");
        var fake = System.Text.Encoding.UTF8.GetBytes("synthetic-provider-value");
        await File.WriteAllBytesAsync(path, System.Security.Cryptography.ProtectedData.Protect(fake, null,
            System.Security.Cryptography.DataProtectionScope.CurrentUser));
        Assert.Equal("synthetic-provider-value", await _adapter.GetSecretAsync(name, ModuleIdentity.AIGateway));
        await Assert.ThrowsAsync<SecretAccessDeniedException>(() => _adapter.GetSecretAsync(name, Other));
        await _adapter.SetSecretAsync(name, "synthetic-replacement", ModuleIdentity.AIGateway);
        Assert.Equal("synthetic-replacement", await _adapter.GetSecretAsync(name, ModuleIdentity.AIGateway));
        Assert.All(_jarvisLogger.Audits, audit => Assert.DoesNotContain("synthetic-", audit.Detail ?? ""));
    }

    [Fact]
    public async Task SetThenGet_OwnerModule_RoundTrips()
    {
        await _adapter.SetSecretAsync("AI:TestApiKey", "sk-test-value", Owner);

        var value = await _adapter.GetSecretAsync("AI:TestApiKey", Owner);

        Assert.Equal("sk-test-value", value);
    }

    [Fact]
    public async Task Get_UnregisteredModule_DeniedWithTypedExceptionAndAudit()
    {
        await _adapter.SetSecretAsync("AI:TestApiKey", "sk-test-value", Owner);

        await Assert.ThrowsAsync<SecretAccessDeniedException>(
            () => _adapter.GetSecretAsync("AI:TestApiKey", Other));

        // Denial must be audited as security-relevant (IFC-IP-01), and the
        // audit detail must contain the key NAME — never the value.
        var denial = _jarvisLogger.Audits.Single(a => a.EventCode == "SECRET-ACCESS-DENIED");
        Assert.True(denial.IsSecurityRelevant);
        Assert.Contains("AI_TestApiKey", denial.Detail);   // sanitized key name
        Assert.DoesNotContain("sk-test-value", string.Join(" ", _jarvisLogger.Audits.Select(a => a.Detail ?? string.Empty)));
    }

    [Fact]
    public async Task AuthorizeReader_PreRegisteredModule_CanRead()
    {
        await _adapter.SetSecretAsync("AI:TestApiKey", "sk-test-value", Owner);
        _adapter.AuthorizeReader("AI:TestApiKey", Other);

        var value = await _adapter.GetSecretAsync("AI:TestApiKey", Other);

        Assert.Equal("sk-test-value", value);
        Assert.Contains(_jarvisLogger.Audits, a => a.EventCode == "SECRET-READER-AUTHORIZED");
        Assert.Contains(_jarvisLogger.Audits, a => a.EventCode == "SECRET-READ-OK");
    }

    [Fact]
    public async Task Get_MissingKey_ThrowsNotFoundAndAudits()
    {
        await Assert.ThrowsAsync<SecretNotFoundException>(
            () => _adapter.GetSecretAsync("AI:DoesNotExist", Owner));

        Assert.Contains(_jarvisLogger.Audits, a => a.EventCode == "SECRET-NOT-FOUND");
    }

    [Fact]
    public async Task Delete_NonOwnerModule_Denied()
    {
        await _adapter.SetSecretAsync("AI:TestApiKey", "sk-test-value", Owner);

        await Assert.ThrowsAsync<SecretAccessDeniedException>(
            () => _adapter.DeleteSecretAsync("AI:TestApiKey", Other));

        // Still present for the owner
        Assert.Equal("sk-test-value", await _adapter.GetSecretAsync("AI:TestApiKey", Owner));
    }

    [Fact]
    public async Task Delete_Owner_RemovesSecret()
    {
        await _adapter.SetSecretAsync("AI:TestApiKey", "sk-test-value", Owner);

        await _adapter.DeleteSecretAsync("AI:TestApiKey", Owner);

        await Assert.ThrowsAsync<SecretNotFoundException>(
            () => _adapter.GetSecretAsync("AI:TestApiKey", Owner));
        Assert.Contains(_jarvisLogger.Audits, a => a.EventCode == "SECRET-DELETED");
    }

    [Fact]
    public async Task Set_OverwritesValue_HotSwapWithoutRestart()
    {
        await _adapter.SetSecretAsync("AI:TestApiKey", "first", Owner);
        await _adapter.SetSecretAsync("AI:TestApiKey", "second", Owner);

        Assert.Equal("second", await _adapter.GetSecretAsync("AI:TestApiKey", Owner));
    }

    [Fact]
    public async Task Set_ReaderCannotReplaceOwnersSecretEvenWithKeyAlias()
    {
        await _adapter.SetSecretAsync("AI:TestApiKey", "first", Owner);
        _adapter.AuthorizeReader("AI_TestApiKey", Other);

        await Assert.ThrowsAsync<SecretAccessDeniedException>(
            () => _adapter.SetSecretAsync("AI_TestApiKey", "replacement", Other));

        Assert.Equal("first", await _adapter.GetSecretAsync("AI:TestApiKey", Owner));
        Assert.Contains(_jarvisLogger.Audits, a =>
            a is { EventCode: "SECRET-WRITE-DENIED", IsSecurityRelevant: true, ActorModuleIdentity: Other });
    }

    [Fact]
    public async Task Set_CannotReplaceSecretWhenOwnershipCannotBeRead()
    {
        var path = Path.Combine(_vaultDir, "secrets", "test-key.secret");
        File.WriteAllText(path, "unreadable record");

        await Assert.ThrowsAsync<SecretAccessDeniedException>(
            () => _adapter.SetSecretAsync("test-key", "replacement", Owner));
        Assert.Equal("unreadable record", File.ReadAllText(path));
    }

    // ── Test fakes ────────────────────────────────────────────────────────────

    private sealed class FakeJarvisLogger : IJarvisLogger
    {
        public List<AuditEntry> Audits { get; } = [];
        public void LogDiagnostic(string message, CorrelationId? correlationId = null, object? data = null) { }
        public void LogUserActivity(string message, CorrelationId correlationId, object? data = null) { }
        public void LogAudit(AuditEntry entry) => Audits.Add(entry);
    }
}
