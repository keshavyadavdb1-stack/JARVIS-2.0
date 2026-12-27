using JARVIS.Contracts.Interfaces;

namespace JARVIS.MemoryAndKnowledge.Security;

/// <summary>
/// Phase 8.1: Interface for memory encryption operations.
/// Allows testing and potential alternate implementations.
/// </summary>
public interface IMemoryEncryption
{
    /// <summary>
    /// Initialize encryption service (load or generate keys).
    /// </summary>
    Task InitializeAsync(CancellationToken ct = default);

    /// <summary>
    /// Encrypt plaintext data.
    /// </summary>
    string Encrypt(string plaintext);

    /// <summary>
    /// Decrypt ciphertext data.
    /// </summary>
    string Decrypt(string ciphertext);

    /// <summary>
    /// Encrypt only if privacy tier requires it.
    /// </summary>
    string EncryptIfNeeded(string plaintext, PrivacyTier privacyTier);

    /// <summary>
    /// Decrypt if data is encrypted (auto-detect).
    /// </summary>
    string DecryptIfNeeded(string data);

    /// <summary>
    /// Check if data appears to be encrypted.
    /// </summary>
    bool IsEncrypted(string data);
}
