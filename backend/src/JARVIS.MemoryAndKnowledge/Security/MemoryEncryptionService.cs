using System.Security.Cryptography;
using System.Text;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.Security;

/// <summary>
/// Phase 8.1: Field-level encryption for sensitive memory data.
/// Uses AES-256-GCM with keys derived from Windows DPAPI.
/// 
/// ADR-022: Privacy-first memory architecture.
/// </summary>
public sealed class MemoryEncryptionService : IMemoryEncryption, IDisposable
{
    private readonly ISecretsAdapter _secretsAdapter;
    private readonly ILogger<MemoryEncryptionService> _logger;
    private byte[]? _masterKey;
    private bool _disposed;

    // AES-256-GCM parameters
    private const int KeySizeBytes = 32;      // 256 bits
    private const int NonceSizeBytes = 12;    // 96 bits (recommended for GCM)
    private const int TagSizeBytes = 16;      // 128 bits

    private const string MasterKeyName = "Memory:EncryptionMasterKey";

    public MemoryEncryptionService(
        ISecretsAdapter secretsAdapter,
        ILogger<MemoryEncryptionService> logger)
    {
        _secretsAdapter = secretsAdapter ?? throw new ArgumentNullException(nameof(secretsAdapter));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Initialize the encryption service and load/generate master key.
    /// Must be called before any encryption/decryption operations.
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_masterKey != null)
        {
            _logger.LogDebug("[MemoryEncryption] Already initialized");
            return;
        }

        // Try to load existing master key from secrets vault
        try
        {
            var existingKeyStr = await _secretsAdapter.GetSecretAsync(
                MasterKeyName, 
                "JARVIS.MemoryAndKnowledge", 
                ct);

            _masterKey = Convert.FromBase64String(existingKeyStr);
            _logger.LogInformation("[MemoryEncryption] Loaded existing master key from vault");
        }
        catch
        {
            // Generate new master key
            _masterKey = new byte[KeySizeBytes];
            RandomNumberGenerator.Fill(_masterKey);

            // Store in vault (protected by DPAPI)
            var keyBase64 = Convert.ToBase64String(_masterKey);
            await _secretsAdapter.SetSecretAsync(
                MasterKeyName, 
                keyBase64, 
                "JARVIS.MemoryAndKnowledge", 
                ct);
            
            _logger.LogInformation("[MemoryEncryption] Generated and stored new master key");
        }
    }

    /// <summary>
    /// Encrypt plaintext data using AES-256-GCM.
    /// Returns base64-encoded ciphertext with format: nonce|tag|ciphertext
    /// </summary>
    public string Encrypt(string plaintext)
    {
        if (_masterKey == null)
            throw new InvalidOperationException("MemoryEncryptionService not initialized. Call InitializeAsync first.");

        if (string.IsNullOrEmpty(plaintext))
            return plaintext; // Don't encrypt empty strings

        try
        {
            var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);

            // Generate random nonce (must be unique for each encryption)
            var nonce = new byte[NonceSizeBytes];
            RandomNumberGenerator.Fill(nonce);

            // Allocate buffer for ciphertext (same size as plaintext)
            var ciphertext = new byte[plaintextBytes.Length];

            // Allocate buffer for authentication tag
            var tag = new byte[TagSizeBytes];

            // Encrypt using AES-GCM
            using var aesGcm = new AesGcm(_masterKey, TagSizeBytes);
            aesGcm.Encrypt(nonce, plaintextBytes, ciphertext, tag);

            // Combine: nonce|tag|ciphertext
            var combined = new byte[NonceSizeBytes + TagSizeBytes + ciphertext.Length];
            Buffer.BlockCopy(nonce, 0, combined, 0, NonceSizeBytes);
            Buffer.BlockCopy(tag, 0, combined, NonceSizeBytes, TagSizeBytes);
            Buffer.BlockCopy(ciphertext, 0, combined, NonceSizeBytes + TagSizeBytes, ciphertext.Length);

            // Return as base64
            return Convert.ToBase64String(combined);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[MemoryEncryption] Encryption failed");
            throw new CryptographicException("Failed to encrypt memory data", ex);
        }
    }

    /// <summary>
    /// Decrypt base64-encoded ciphertext using AES-256-GCM.
    /// Expects format: nonce|tag|ciphertext
    /// </summary>
    public string Decrypt(string ciphertext)
    {
        if (_masterKey == null)
            throw new InvalidOperationException("MemoryEncryptionService not initialized. Call InitializeAsync first.");

        if (string.IsNullOrEmpty(ciphertext))
            return ciphertext; // Don't decrypt empty strings

        try
        {
            // Decode from base64
            var combined = Convert.FromBase64String(ciphertext);

            if (combined.Length < NonceSizeBytes + TagSizeBytes)
                throw new CryptographicException("Invalid ciphertext format");

            // Extract nonce, tag, and ciphertext
            var nonce = new byte[NonceSizeBytes];
            var tag = new byte[TagSizeBytes];
            var encryptedData = new byte[combined.Length - NonceSizeBytes - TagSizeBytes];

            Buffer.BlockCopy(combined, 0, nonce, 0, NonceSizeBytes);
            Buffer.BlockCopy(combined, NonceSizeBytes, tag, 0, TagSizeBytes);
            Buffer.BlockCopy(combined, NonceSizeBytes + TagSizeBytes, encryptedData, 0, encryptedData.Length);

            // Allocate buffer for plaintext
            var plaintext = new byte[encryptedData.Length];

            // Decrypt using AES-GCM
            using var aesGcm = new AesGcm(_masterKey, TagSizeBytes);
            aesGcm.Decrypt(nonce, encryptedData, tag, plaintext);

            return Encoding.UTF8.GetString(plaintext);
        }
        catch (CryptographicException ex)
        {
            _logger.LogError(ex, "[MemoryEncryption] Decryption failed - data may be corrupted or tampered");
            throw new CryptographicException("Failed to decrypt memory data - data may be corrupted", ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[MemoryEncryption] Decryption failed");
            throw new CryptographicException("Failed to decrypt memory data", ex);
        }
    }

    /// <summary>
    /// Encrypt data only if it should be encrypted based on privacy tier.
    /// </summary>
    public string EncryptIfNeeded(string plaintext, PrivacyTier privacyTier)
    {
        // Only encrypt Sensitive, CloudExcluded, and PrivacyCritical data
        // Internal data remains unencrypted for performance
        return privacyTier switch
        {
            PrivacyTier.Internal => plaintext,
            PrivacyTier.Sensitive => Encrypt(plaintext),
            PrivacyTier.CloudExcluded => Encrypt(plaintext),
            PrivacyTier.PrivacyCritical => Encrypt(plaintext),
            _ => Encrypt(plaintext) // Default to encrypted
        };
    }

    /// <summary>
    /// Decrypt data if it was encrypted (auto-detects based on format).
    /// </summary>
    public string DecryptIfNeeded(string data)
    {
        if (string.IsNullOrEmpty(data))
            return data;

        // Simple heuristic: base64-encoded data is likely encrypted
        // More robust: add a prefix marker like "ENC:" to encrypted data
        try
        {
            // Check if it's valid base64 with correct length
            var decoded = Convert.FromBase64String(data);
            if (decoded.Length >= NonceSizeBytes + TagSizeBytes)
            {
                return Decrypt(data);
            }
        }
        catch (FormatException)
        {
            // Not base64, return as-is (unencrypted)
        }

        return data;
    }

    /// <summary>
    /// Check if data appears to be encrypted.
    /// </summary>
    public bool IsEncrypted(string data)
    {
        if (string.IsNullOrEmpty(data))
            return false;

        try
        {
            var decoded = Convert.FromBase64String(data);
            return decoded.Length >= NonceSizeBytes + TagSizeBytes;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        // Clear master key from memory
        if (_masterKey != null)
        {
            Array.Clear(_masterKey, 0, _masterKey.Length);
            _masterKey = null;
        }

        _disposed = true;
        _logger.LogDebug("[MemoryEncryption] Disposed");
    }
}
