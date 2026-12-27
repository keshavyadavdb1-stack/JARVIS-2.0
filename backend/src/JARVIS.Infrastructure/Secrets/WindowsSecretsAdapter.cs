using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.Infrastructure.Secrets;

/// <summary>
/// IFC-IP-01 — ISecretsAdapter (Windows implementation)
/// OS-native secure storage per canonical §13.3 / ADR-036 / Threat Model §9:
/// every secret value is encrypted at rest with DPAPI (per-Windows-user scope)
/// and stored in the JARVIS vault directory. The vault directory itself must
/// also has an explicit Windows ACL independent of its parent.
///
/// INVARIANT: Secret values NEVER appear in any log sink at any verbosity.
///            Only key NAMES and module identities are ever logged.
/// INVARIANT: Access is enforced here, independent of caller claims —
///            every read requires a pre-registered authorization for the
///            specific (secret key, requesting module) pair, or owning-module
///            status. There is no "list all secrets" path.
/// INVARIANT: Every access attempt — success, denial, or not-found — is
///            written to the Audit sink unconditionally (IFC-IP-01).
///
/// Storage layout (one file per secret, DPAPI-protected payload):
///   {vaultDir}/secrets/{sanitized-key}.secret
///     → ProtectedData( JSON { value, owner, createdAt, updatedAt } )
///
/// Rotation: replacing a secret via SetSecretAsync is a hot-swap — no restart
/// required (ADR-035 dynamic-safe path), consistent with Threat Model §9's
/// key-rotation requirement.
/// </summary>
public sealed class WindowsSecretsAdapter : ISecretsAdapter
{
    private readonly string _secretsDir;
    private readonly IJarvisLogger _jarvisLogger;
    private readonly ILogger<WindowsSecretsAdapter> _diagLogger;
    private readonly Lock _registryLock = new();
    private static readonly Lock VaultWriteLock = new();

    // Pre-registered read authorizations: secretKey → set of authorized module identities.
    // The owning module (registered at SetSecretAsync time) is implicitly always authorized.
    private readonly Dictionary<string, HashSet<string>> _readers = new(StringComparer.Ordinal);

    public WindowsSecretsAdapter(
        string vaultDirectory,
        IJarvisLogger jarvisLogger,
        ILogger<WindowsSecretsAdapter> diagLogger)
    {
        _jarvisLogger = jarvisLogger;
        _diagLogger   = diagLogger;
        _secretsDir   = Path.Combine(vaultDirectory, "secrets");
        EnsurePrivateVault(vaultDirectory);
    }

    /// <summary>Protect the configured application vault before reading or writing any keys.</summary>
    public static void EnsurePrivateVault(string vaultDirectory)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("Cannot determine the vault user.");
        SecurityIdentifier[] allowed =
        [
            user,
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null)
        ];

        var vault = new DirectoryInfo(vaultDirectory);
        Protect(vault);
        Protect(new DirectoryInfo(Path.Combine(vault.FullName, "secrets")));

        void Protect(DirectoryInfo directory)
        {
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var sid in allowed.Distinct())
                acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));

            if (!directory.Exists)
            {
                directory.Create(acl);
                directory.Refresh();
            }

            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new UnauthorizedAccessException("The vault directories must not be reparse points.");

            var owner = directory.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            if (!allowed.Contains(owner))
                throw new UnauthorizedAccessException("The vault directory has an unexpected Windows owner.");

            // Also repair existing directories. Ordinary inherited file ACEs follow the new DACL.
            directory.SetAccessControl(acl);
        }
    }

    /// <summary>
    /// Pre-registers a module identity as an authorized reader of a specific secret key.
    /// Called by the composition root (ADR-012) at startup — the ONLY way to grant
    /// cross-module read access. (IFC-IP-01: "caller identity must match a
    /// pre-registered authorization for the specific secret".)
    /// </summary>
    public void AuthorizeReader(string secretKey, string moduleIdentity)
    {
        lock (_registryLock)
        {
            if (!_readers.TryGetValue(secretKey, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                _readers[secretKey] = set;
            }
            set.Add(moduleIdentity);
        }

        _jarvisLogger.LogAudit(new AuditEntry
        {
            EventCode           = "SECRET-READER-AUTHORIZED",
            CorrelationId       = CorrelationId.Empty,
            ActorModuleIdentity = "JARVIS.Host",
            Outcome             = "ok",
            Detail              = $"reader={moduleIdentity} secret={SecretName(secretKey)}",
            Timestamp           = DateTimeOffset.UtcNow,
            IsSecurityRelevant  = true
        });
    }

    public Task<string> GetSecretAsync(
        string secretKey, string requestingModuleIdentity, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var path = SecretPath(secretKey);

        // 1. Registered? (checked before access control so a missing key never
        //    reveals whether it would have been authorized)
        if (!File.Exists(path))
        {
            Audit(secretKey, requestingModuleIdentity, "SECRET-NOT-FOUND", "denied");
            throw new SecretNotFoundException(secretKey);
        }

        // 2. Authorized? (owner always is; otherwise must be pre-registered)
        bool isReader;
        lock (_registryLock)
        {
            isReader = _readers.TryGetValue(secretKey, out var set) && set.Contains(requestingModuleIdentity);
        }

        // Authorize and return from the same snapshot, including during rotation.
        var payload = ReadPayload(path, secretKey);
        bool isOwner = payload?.Owner == requestingModuleIdentity;

        if (!isReader && !isOwner)
        {
            Audit(secretKey, requestingModuleIdentity, "SECRET-ACCESS-DENIED", "denied");
            throw new SecretAccessDeniedException(secretKey, requestingModuleIdentity);
        }

        if (payload is null)
        {
            _diagLogger.LogError("Failed to decrypt secret {Key}", SecretName(secretKey));
            Audit(secretKey, requestingModuleIdentity, "SECRET-DECRYPT-FAILED", "denied");
            throw new SecretNotFoundException(secretKey, "Decrypt failure.");
        }

        Audit(secretKey, requestingModuleIdentity, "SECRET-READ-OK", "allowed");
        return Task.FromResult(payload.Value);
    }

    public Task SetSecretAsync(
        string secretKey, string value, string owningModuleIdentity, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var path = SecretPath(secretKey);
        lock (VaultWriteLock)
        {
            ct.ThrowIfCancellationRequested();
            var replacing = File.Exists(path);
            var current = replacing ? ReadPayload(path, secretKey) : null;
            if (replacing && (current is null || current.Owner != owningModuleIdentity))
            {
                Audit(secretKey, owningModuleIdentity, "SECRET-WRITE-DENIED", "denied");
                throw new SecretAccessDeniedException(secretKey, owningModuleIdentity);
            }

            var now = DateTimeOffset.UtcNow;
            var payload = new SecretPayload
            {
                Value = value,
                Owner = owningModuleIdentity,
                CreatedAt = current?.CreatedAt ?? now,
                UpdatedAt = now
            };
            var temporary = path + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(temporary, Protect(JsonSerializer.SerializeToUtf8Bytes(payload)));
                File.Move(temporary, path, overwrite: replacing);
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        Audit(secretKey, owningModuleIdentity, "SECRET-WRITTEN", "ok");
        return Task.CompletedTask;
    }

    public Task DeleteSecretAsync(
        string secretKey, string owningModuleIdentity, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var path = SecretPath(secretKey);

        lock (VaultWriteLock)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(path))
            {
                Audit(secretKey, owningModuleIdentity, "SECRET-DELETE-NOT-FOUND", "ok");
                return Task.CompletedTask;
            }

            if (ReadPayload(path, secretKey)?.Owner != owningModuleIdentity)
            {
                Audit(secretKey, owningModuleIdentity, "SECRET-DELETE-DENIED", "denied");
                throw new SecretAccessDeniedException(secretKey, owningModuleIdentity);
            }
            File.Delete(path);
        }

        Audit(secretKey, owningModuleIdentity, "SECRET-DELETED", "ok");
        return Task.CompletedTask;
    }

    // ── Internals ─────────────────────────────────────────────────────────────

    private void Audit(string secretKey, string moduleIdentity, string eventCode, string outcome)
    {
        // Key NAME + module identity only — the value itself is never logged.
        _jarvisLogger.LogAudit(new AuditEntry
        {
            EventCode           = eventCode,
            CorrelationId       = CorrelationId.Empty,
            ActorModuleIdentity = moduleIdentity,
            Outcome             = outcome,
            Detail              = $"secret={SecretName(secretKey)}",
            Timestamp           = DateTimeOffset.UtcNow,
            IsSecurityRelevant  = true
        });
    }

    private string SecretPath(string secretKey) =>
        Path.Combine(_secretsDir, SanitizeKey(secretKey) + ".secret");

    private static string SecretName(string secretKey) => SanitizeKey(secretKey);

    private static string SanitizeKey(string secretKey) =>
        new(string.Create(
            secretKey.Length,
            secretKey,
            (span, key) =>
            {
                for (int i = 0; i < key.Length; i++)
                {
                    char c = key[i];
                    span[i] = char.IsLetterOrDigit(c) || c is '.' or '_' or '-'
                        ? c
                        : '_';
                }
            }));

    private static byte[] Protect(byte[] plain) =>
        ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);

    private static byte[] Unprotect(byte[] protectedBytes) =>
        ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);

    private static SecretPayload? ReadPayload(string path, string secretKey)
    {
        try
        {
            var plain = Unprotect(File.ReadAllBytes(path));
            try
            {
                // Older first-run setup wrote only the DPAPI-protected provider value.
                // Only the known legacy AI keys get an implicit AIGateway owner.
                if (secretKey is "AI:GroqApiKey" or "AI:GeminiApiKey" or "AI:OpenRouterApiKey")
                {
                    var text = System.Text.Encoding.UTF8.GetString(plain).Trim();
                    if (text.Length > 0 && text[0] != '{' && !text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\uFFFD'))
                        return new SecretPayload
                        {
                            Value = text, Owner = ModuleIdentity.AIGateway,
                            CreatedAt = File.GetCreationTimeUtc(path), UpdatedAt = File.GetLastWriteTimeUtc(path)
                        };
                }
                return JsonSerializer.Deserialize<SecretPayload>(plain);
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            return null;
        }
    }

    private sealed class SecretPayload
    {
        public required string Value { get; init; }
        public required string Owner { get; init; }
        public required DateTimeOffset CreatedAt { get; init; }
        public required DateTimeOffset UpdatedAt { get; init; }
    }
}
