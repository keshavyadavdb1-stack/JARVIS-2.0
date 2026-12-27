using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using JARVIS.PolicyAndTrust;
using Xunit;

namespace JARVIS.PolicyAndTrust.Tests;

/// <summary>
/// RISK-003 fix validation — signing key DPAPI protection tests.
///
/// These tests invoke the ACTUAL production method
/// <c>Program.LoadOrCreateSigningKey(string vaultDir)</c> via reflection.
/// The method is private static on <c>JARVIS.Host.Program</c> (internal sealed class).
/// Adding a ProjectReference to JARVIS.Host lets us load the type and invoke
/// the method without changing its visibility.
///
/// All tests use isolated temporary vault directories and clean up after themselves.
/// DPAPI calls require a real Windows user session (DataProtectionScope.CurrentUser).
/// </summary>
public sealed class SigningKeyStorageTests : IDisposable
{
    // ── Reflection wiring ─────────────────────────────────────────────────────

    // Program is internal — use runtime reflection (Type.GetType) rather than
    // typeof(JARVIS.Host.Program) which is a compile-time reference requiring visibility.
    private static readonly Type _programType =
        Type.GetType("JARVIS.Host.Program, JARVIS.Host")
        ?? throw new InvalidOperationException(
            "Could not locate JARVIS.Host.Program via reflection. " +
            "Ensure the JARVIS.Host assembly is referenced.");

    private static readonly MethodInfo _loadOrCreate =
        _programType.GetMethod(
            "LoadOrCreateSigningKey",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new MissingMethodException(
            "JARVIS.Host.Program",
            "LoadOrCreateSigningKey");

    /// <summary>
    /// Invoke the production method and unwrap any TargetInvocationException
    /// so assertion messages show the actual exception, not a reflection wrapper.
    /// </summary>
    private static byte[] InvokeProduction(string vaultDir)
    {
        try
        {
            return (byte[])_loadOrCreate.Invoke(null, new object[] { vaultDir })!;
        }
        catch (TargetInvocationException tie) when (tie.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo
                .Capture(tie.InnerException)
                .Throw();
            throw; // unreachable — satisfies compiler
        }
    }

    // ── Test isolation ────────────────────────────────────────────────────────

    private readonly string _vaultDir;

    public SigningKeyStorageTests()
    {
        _vaultDir = Path.Combine(
            Path.GetTempPath(),
            $"jarvis-signing-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_vaultDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_vaultDir, recursive: true); } catch { /* best-effort */ }
    }

    private string KeyPath => Path.Combine(_vaultDir, "signing.key");

    // ── 1. First-run creation ─────────────────────────────────────────────────

    [Fact]
    public void Production_FirstRun_ReturnsExactly32Bytes()
    {
        // No signing.key file exists — first-run path
        var key = InvokeProduction(_vaultDir);

        Assert.Equal(32, key.Length);
    }

    [Fact]
    public void Production_FirstRun_WritesFileToVaultDir()
    {
        InvokeProduction(_vaultDir);

        Assert.True(File.Exists(KeyPath),
            $"Expected signing.key to be created at {KeyPath}");
    }

    [Fact]
    public void Production_FirstRun_FileIsNotPlaintextBase64()
    {
        var key = InvokeProduction(_vaultDir);

        var stored = File.ReadAllBytes(KeyPath);

        // A DPAPI blob is binary and much larger than 44 bytes.
        // A 32-byte key Base64-encodes to exactly 44 ASCII chars.
        // If the file were plaintext, stored.Length would be ~44.
        Assert.True(stored.Length > 44,
            $"File is {stored.Length} bytes — appears to be plaintext Base64, not a DPAPI blob.");

        // Verify the file can be DPAPI-decrypted to the same key
        var decrypted = ProtectedData.Unprotect(stored, null, DataProtectionScope.CurrentUser);
        Assert.Equal(key, decrypted);
    }

    [Fact]
    public void Production_FirstRun_FileCanBeDecryptedByDpapi()
    {
        var originalKey = InvokeProduction(_vaultDir);
        var stored      = File.ReadAllBytes(KeyPath);

        var loadedKey = ProtectedData.Unprotect(stored, null, DataProtectionScope.CurrentUser);

        Assert.Equal(originalKey, loadedKey);
    }

    // ── 2. Subsequent startup ─────────────────────────────────────────────────

    [Fact]
    public void Production_SubsequentLoad_ReturnsSameKeyBytes()
    {
        // First call creates the key
        var firstKey  = InvokeProduction(_vaultDir);
        // Second call loads it
        var secondKey = InvokeProduction(_vaultDir);

        Assert.Equal(firstKey, secondKey);
    }

    [Fact]
    public void Production_SubsequentLoad_DoesNotModifyFile()
    {
        InvokeProduction(_vaultDir);  // first run — creates file

        var bytesBeforeLoad = File.ReadAllBytes(KeyPath);
        var timeBeforeLoad  = File.GetLastWriteTimeUtc(KeyPath);

        InvokeProduction(_vaultDir);  // subsequent load

        var bytesAfterLoad = File.ReadAllBytes(KeyPath);
        var timeAfterLoad  = File.GetLastWriteTimeUtc(KeyPath);

        Assert.Equal(bytesBeforeLoad, bytesAfterLoad);
        Assert.Equal(timeBeforeLoad,  timeAfterLoad);
    }

    // ── 3. Legacy plaintext migration ─────────────────────────────────────────

    [Fact]
    public void Production_LegacyMigration_ReturnsOriginalKeyBytes()
    {
        // Write a legacy plaintext Base64 file (the old format written by pre-RISK-003 code)
        var originalKey = RandomNumberGenerator.GetBytes(32);
        File.WriteAllText(KeyPath, Convert.ToBase64String(originalKey));

        // Production method must detect the legacy file and return the original key
        var loadedKey = InvokeProduction(_vaultDir);

        Assert.Equal(originalKey, loadedKey);
    }

    [Fact]
    public void Production_LegacyMigration_FileIsConvertedToDpapiFormat()
    {
        var originalKey = RandomNumberGenerator.GetBytes(32);
        File.WriteAllText(KeyPath, Convert.ToBase64String(originalKey));

        InvokeProduction(_vaultDir);  // triggers migration

        // After migration the file must no longer be plaintext
        var migrated = File.ReadAllBytes(KeyPath);
        Assert.True(migrated.Length > 44,
            "After migration the file should be a DPAPI blob, not plaintext Base64.");

        // And it must DPAPI-decrypt to the original key
        var decrypted = ProtectedData.Unprotect(migrated, null, DataProtectionScope.CurrentUser);
        Assert.Equal(originalKey, decrypted);
    }

    [Fact]
    public void Production_LegacyMigration_SubsequentLoadReturnsSameKey()
    {
        // Set up legacy file → migrate → load again
        var originalKey = RandomNumberGenerator.GetBytes(32);
        File.WriteAllText(KeyPath, Convert.ToBase64String(originalKey));

        var migratedKey     = InvokeProduction(_vaultDir);  // first call: migration
        var postMigrationKey = InvokeProduction(_vaultDir); // second call: normal DPAPI load

        Assert.Equal(originalKey,    migratedKey);
        Assert.Equal(migratedKey,    postMigrationKey);
    }

    // ── 4. Invalid/corrupt file — must throw, not silently replace ────────────

    [Fact]
    public void Production_InvalidBase64_ThrowsInvalidOperationException()
    {
        // Not a DPAPI blob AND not 44 chars of Base64
        File.WriteAllText(KeyPath, "this-is-not-valid-base64-!!@@##");  // 31 chars

        var ex = Record.Exception(() => InvokeProduction(_vaultDir));

        Assert.IsType<InvalidOperationException>(ex);
        // The original file must NOT have been overwritten
        var remaining = File.ReadAllText(KeyPath).Trim();
        Assert.Equal("this-is-not-valid-base64-!!@@##", remaining);
    }

    [Fact]
    public void Production_WrongDecodedKeyLength_ThrowsInvalidOperationException()
    {
        // 33 bytes base64-encodes to exactly 44 chars but decodes to 33 bytes, not 32
        var shortKey = RandomNumberGenerator.GetBytes(33);
        var b64      = Convert.ToBase64String(shortKey);  // exactly 44 chars
        Assert.Equal(44, b64.Length);  // confirm the premise
        File.WriteAllText(KeyPath, b64);

        var ex = Record.Exception(() => InvokeProduction(_vaultDir));

        Assert.IsType<InvalidOperationException>(ex);
        // Original file untouched
        var remaining = File.ReadAllText(KeyPath).Trim();
        Assert.Equal(b64, remaining);
    }

    [Fact]
    public void Production_EmptyFile_ThrowsInvalidOperationException()
    {
        File.WriteAllBytes(KeyPath, Array.Empty<byte>());

        var ex = Record.Exception(() => InvokeProduction(_vaultDir));

        // Empty file → not a DPAPI blob, not 44 chars → must throw
        Assert.IsType<InvalidOperationException>(ex);
        // File must not have been replaced
        Assert.Equal(0, new FileInfo(KeyPath).Length);
    }

    [Fact]
    public void Production_CorruptFile_ThrowsAndDoesNotRegenerateKey()
    {
        // A file with random binary content — not a DPAPI blob, not plaintext Base64
        var garbage = RandomNumberGenerator.GetBytes(80);
        File.WriteAllBytes(KeyPath, garbage);

        var ex = Record.Exception(() => InvokeProduction(_vaultDir));

        // Should throw (CryptographicException from DPAPI, then fall through to
        // the length guard which rejects the binary content as not 44-char ASCII)
        Assert.NotNull(ex);
        // File must not have been silently replaced
        var afterBytes = File.ReadAllBytes(KeyPath);
        Assert.Equal(garbage, afterBytes);
    }
}