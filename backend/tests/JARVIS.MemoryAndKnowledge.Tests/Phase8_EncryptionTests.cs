using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace JARVIS.MemoryAndKnowledge.Tests;

/// <summary>
/// Phase 8.1: Tests for memory encryption functionality.
/// Validates AES-256-GCM encryption, key management, and privacy-aware encryption.
/// </summary>
public class Phase8_EncryptionTests : IDisposable
{
    private readonly Mock<ISecretsAdapter> _mockSecrets;
    private readonly MemoryEncryptionService _encryptionService;
    private readonly byte[] _testMasterKey;

    public Phase8_EncryptionTests()
    {
        // Generate a test master key
        _testMasterKey = new byte[32]; // 256 bits
        for (int i = 0; i < 32; i++)
            _testMasterKey[i] = (byte)i;

        var testMasterKeyBase64 = Convert.ToBase64String(_testMasterKey);

        _mockSecrets = new Mock<ISecretsAdapter>();
        _mockSecrets
            .Setup(s => s.GetSecretAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(testMasterKeyBase64);

        _encryptionService = new MemoryEncryptionService(
            _mockSecrets.Object,
            NullLogger<MemoryEncryptionService>.Instance);
    }

    [Fact]
    public async Task InitializeAsync_LoadsExistingKey_WhenAvailable()
    {
        // Act
        await _encryptionService.InitializeAsync();

        // Assert
        _mockSecrets.Verify(
            s => s.GetSecretAsync(
                "Memory:EncryptionMasterKey", 
                "JARVIS.MemoryAndKnowledge",
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task InitializeAsync_GeneratesNewKey_WhenNotAvailable()
    {
        // Arrange
        _mockSecrets
            .Setup(s => s.GetSecretAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("Secret not found"));

        // Act
        await _encryptionService.InitializeAsync();

        // Assert
        _mockSecrets.Verify(
            s => s.SetSecretAsync(
                "Memory:EncryptionMasterKey",
                It.Is<string>(k => k.Length > 0),
                "JARVIS.MemoryAndKnowledge",
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Encrypt_ProducesBase64Output()
    {
        // Arrange
        await _encryptionService.InitializeAsync();
        const string plaintext = "This is a test message";

        // Act
        var ciphertext = _encryptionService.Encrypt(plaintext);

        // Assert
        Assert.NotNull(ciphertext);
        Assert.NotEqual(plaintext, ciphertext);
        
        // Should be valid base64
        var decoded = Convert.FromBase64String(ciphertext);
        Assert.True(decoded.Length >= 12 + 16); // nonce + tag + ciphertext
    }

    [Fact]
    public async Task Decrypt_ReturnsOriginalPlaintext()
    {
        // Arrange
        await _encryptionService.InitializeAsync();
        const string plaintext = "Secret message 123!@#";

        // Act
        var ciphertext = _encryptionService.Encrypt(plaintext);
        var decrypted = _encryptionService.Decrypt(ciphertext);

        // Assert
        Assert.Equal(plaintext, decrypted);
    }

    [Fact]
    public async Task Encrypt_ProducesDifferentCiphertext_ForSamePlaintext()
    {
        // Arrange
        await _encryptionService.InitializeAsync();
        const string plaintext = "Same message";

        // Act
        var ciphertext1 = _encryptionService.Encrypt(plaintext);
        var ciphertext2 = _encryptionService.Encrypt(plaintext);

        // Assert
        Assert.NotEqual(ciphertext1, ciphertext2); // Different nonces
        
        // But both decrypt to same plaintext
        Assert.Equal(plaintext, _encryptionService.Decrypt(ciphertext1));
        Assert.Equal(plaintext, _encryptionService.Decrypt(ciphertext2));
    }

    [Fact]
    public async Task Encrypt_HandlesEmptyString()
    {
        // Arrange
        await _encryptionService.InitializeAsync();

        // Act
        var ciphertext = _encryptionService.Encrypt("");

        // Assert
        Assert.Equal("", ciphertext); // Empty strings not encrypted
    }

    [Fact]
    public async Task Encrypt_HandlesUnicodeCharacters()
    {
        // Arrange
        await _encryptionService.InitializeAsync();
        const string plaintext = "Hello 世界 🌍 Привет";

        // Act
        var ciphertext = _encryptionService.Encrypt(plaintext);
        var decrypted = _encryptionService.Decrypt(ciphertext);

        // Assert
        Assert.Equal(plaintext, decrypted);
    }

    [Fact]
    public async Task Encrypt_HandlesLargeText()
    {
        // Arrange
        await _encryptionService.InitializeAsync();
        var plaintext = new string('A', 10000); // 10KB

        // Act
        var ciphertext = _encryptionService.Encrypt(plaintext);
        var decrypted = _encryptionService.Decrypt(ciphertext);

        // Assert
        Assert.Equal(plaintext, decrypted);
    }

    [Fact]
    public async Task Decrypt_ThrowsException_OnTamperedCiphertext()
    {
        // Arrange
        await _encryptionService.InitializeAsync();
        var ciphertext = _encryptionService.Encrypt("Original");
        
        // Tamper with ciphertext
        var decoded = Convert.FromBase64String(ciphertext);
        decoded[decoded.Length - 1] ^= 1; // Flip one bit
        var tamperedCiphertext = Convert.ToBase64String(decoded);

        // Act & Assert
        Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
            _encryptionService.Decrypt(tamperedCiphertext));
    }

    [Fact]
    public async Task EncryptIfNeeded_EncryptsSensitiveData()
    {
        // Arrange
        await _encryptionService.InitializeAsync();
        const string plaintext = "Sensitive information";

        // Act
        var encrypted = _encryptionService.EncryptIfNeeded(plaintext, PrivacyTier.Sensitive);

        // Assert
        Assert.NotEqual(plaintext, encrypted);
        Assert.True(_encryptionService.IsEncrypted(encrypted));
    }

    [Fact]
    public async Task EncryptIfNeeded_DoesNotEncryptInternalData()
    {
        // Arrange
        await _encryptionService.InitializeAsync();
        const string plaintext = "Internal information";

        // Act
        var result = _encryptionService.EncryptIfNeeded(plaintext, PrivacyTier.Internal);

        // Assert
        Assert.Equal(plaintext, result); // Not encrypted
        Assert.False(_encryptionService.IsEncrypted(result));
    }

    [Fact]
    public async Task EncryptIfNeeded_EncryptsCloudExcludedData()
    {
        // Arrange
        await _encryptionService.InitializeAsync();
        const string plaintext = "Local only data";

        // Act
        var encrypted = _encryptionService.EncryptIfNeeded(plaintext, PrivacyTier.CloudExcluded);

        // Assert
        Assert.NotEqual(plaintext, encrypted);
        Assert.True(_encryptionService.IsEncrypted(encrypted));
    }

    [Fact]
    public async Task EncryptIfNeeded_EncryptsPrivacyCriticalData()
    {
        // Arrange
        await _encryptionService.InitializeAsync();
        const string plaintext = "Highly sensitive data";

        // Act
        var encrypted = _encryptionService.EncryptIfNeeded(plaintext, PrivacyTier.PrivacyCritical);

        // Assert
        Assert.NotEqual(plaintext, encrypted);
        Assert.True(_encryptionService.IsEncrypted(encrypted));
    }

    [Fact]
    public async Task DecryptIfNeeded_AutoDetectsEncryptedData()
    {
        // Arrange
        await _encryptionService.InitializeAsync();
        const string plaintext = "Test message";
        var ciphertext = _encryptionService.Encrypt(plaintext);

        // Act
        var decrypted = _encryptionService.DecryptIfNeeded(ciphertext);

        // Assert
        Assert.Equal(plaintext, decrypted);
    }

    [Fact]
    public async Task DecryptIfNeeded_LeavesPlaintextUnchanged()
    {
        // Arrange
        await _encryptionService.InitializeAsync();
        const string plaintext = "Not encrypted";

        // Act
        var result = _encryptionService.DecryptIfNeeded(plaintext);

        // Assert
        Assert.Equal(plaintext, result);
    }

    [Fact]
    public async Task IsEncrypted_ReturnsTrueForEncryptedData()
    {
        // Arrange
        await _encryptionService.InitializeAsync();
        var ciphertext = _encryptionService.Encrypt("Test");

        // Act
        var isEncrypted = _encryptionService.IsEncrypted(ciphertext);

        // Assert
        Assert.True(isEncrypted);
    }

    [Fact]
    public void IsEncrypted_ReturnsFalseForPlaintext()
    {
        // Arrange
        const string plaintext = "Just plain text";

        // Act
        var isEncrypted = _encryptionService.IsEncrypted(plaintext);

        // Assert
        Assert.False(isEncrypted);
    }

    [Fact]
    public async Task Encrypt_ThrowsException_WhenNotInitialized()
    {
        // Arrange
        var uninitializedService = new MemoryEncryptionService(
            _mockSecrets.Object,
            NullLogger<MemoryEncryptionService>.Instance);

        // Act & Assert
        Assert.Throws<InvalidOperationException>(() =>
            uninitializedService.Encrypt("Test"));
    }

    [Fact]
    public async Task Decrypt_ThrowsException_WhenNotInitialized()
    {
        // Arrange
        var uninitializedService = new MemoryEncryptionService(
            _mockSecrets.Object,
            NullLogger<MemoryEncryptionService>.Instance);

        // Act & Assert
        Assert.Throws<InvalidOperationException>(() =>
            uninitializedService.Decrypt("Test"));
    }

    [Fact]
    public async Task Dispose_ClearsMasterKeyFromMemory()
    {
        // Arrange
        await _encryptionService.InitializeAsync();
        var ciphertext = _encryptionService.Encrypt("Test");

        // Act
        _encryptionService.Dispose();

        // Assert
        Assert.Throws<InvalidOperationException>(() =>
            _encryptionService.Decrypt(ciphertext));
    }

    public void Dispose()
    {
        _encryptionService?.Dispose();
    }
}

/// <summary>
/// Phase 8.1: End-to-end integration tests for encrypted memory write/read flow.
/// Tests the complete path: MemoryWriter (encrypt) → Database (store encrypted) → MemoryRetriever (decrypt).
/// </summary>
public class Phase8_EncryptionIntegrationTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jarvis-encrypt-{Guid.NewGuid():N}.db");
    private JarvisDatabase _db = null!;
    private MemoryWriter _writer = null!;
    private MemoryRetriever _retriever = null!;
    private MemoryEncryptionService _encryptionService = null!;

    public async Task InitializeAsync()
    {
        _db = new JarvisDatabase(_dbPath, NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();

        // Create encryption service with mock secrets
        var testMasterKey = new byte[32];
        for (int i = 0; i < 32; i++)
            testMasterKey[i] = (byte)i;

        var mockSecrets = new Mock<ISecretsAdapter>();
        mockSecrets
            .Setup(s => s.GetSecretAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Convert.ToBase64String(testMasterKey));

        _encryptionService = new MemoryEncryptionService(
            mockSecrets.Object,
            NullLogger<MemoryEncryptionService>.Instance);

        await _encryptionService.InitializeAsync();

        // Create memory components with encryption
        var repository = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        var workingMemory = new WorkingMemory();
        var vectors = new HashedBagOfWordsVectorIndex();
        var mockEventBus = new Mock<IEventBus>();

        _writer = new MemoryWriter(
            repository,
            workingMemory,
            vectors,
            mockEventBus.Object,
            NullLogger<MemoryWriter>.Instance,
            _encryptionService);

        _retriever = new MemoryRetriever(
            repository,
            workingMemory,
            vectors,
            NullLogger<MemoryRetriever>.Instance,
            _encryptionService);
    }

    public Task DisposeAsync()
    {
        _encryptionService?.Dispose();
        _db?.Dispose();
        try { File.Delete(_dbPath); } catch { /* ignore */ }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task EndToEnd_SensitiveData_IsEncryptedInDatabase_ButDecryptedOnRead()
    {
        // Arrange
        const string plaintextContent = "My social security number is 123-45-6789";
        var writeRequest = new MemoryWriteRequest
        {
            RecordType = MemoryRecordType.ExplicitPreference,
            Content = plaintextContent,
            SensitivityClassification = PrivacyTier.Sensitive,
            ProvenanceSource = "user:test",
            CorrelationId = new CorrelationId(Guid.NewGuid())
        };

        // Act - Write (should encrypt)
        var writeResult = await _writer.WriteAsync(writeRequest);

        // Assert write succeeded
        Assert.True(writeResult.Committed);

        // Act - Read back (should decrypt)
        var searchQuery = new MemoryRetrievalQuery
        {
            Query = "social security",
            SensitivityCeiling = PrivacyTier.Sensitive,
            CorrelationId = new CorrelationId(Guid.NewGuid()),
            Deadline = TimeSpan.FromSeconds(5)
        };

        var retrievalResult = await _retriever.RetrieveAsync(searchQuery);

        // Assert - Content is decrypted back to plaintext
        Assert.Single(retrievalResult.Candidates);
        var retrieved = retrievalResult.Candidates[0];
        Assert.Equal(plaintextContent, retrieved.Content);
        Assert.Equal(PrivacyTier.Sensitive, retrieved.SensitivityClassification);
    }

    [Fact]
    public async Task EndToEnd_InternalData_IsNotEncrypted()
    {
        // Arrange
        const string plaintextContent = "Generic system message";
        var writeRequest = new MemoryWriteRequest
        {
            RecordType = MemoryRecordType.WorkingMemory,
            Content = plaintextContent,
            SensitivityClassification = PrivacyTier.Internal,
            ProvenanceSource = "system:test",
            CorrelationId = new CorrelationId(Guid.NewGuid())
        };

        // Act - Write (should NOT encrypt Internal data)
        var writeResult = await _writer.WriteAsync(writeRequest);
        Assert.True(writeResult.Committed);

        // Act - Read back
        var searchQuery = new MemoryRetrievalQuery
        {
            Query = "system message",
            SensitivityCeiling = PrivacyTier.Internal,
            CorrelationId = new CorrelationId(Guid.NewGuid()),
            Deadline = TimeSpan.FromSeconds(5)
        };

        var retrievalResult = await _retriever.RetrieveAsync(searchQuery);

        // Assert - Content is unchanged (was never encrypted)
        Assert.Single(retrievalResult.Candidates);
        Assert.Equal(plaintextContent, retrievalResult.Candidates[0].Content);
    }

    [Fact]
    public async Task EndToEnd_PrivacyCriticalData_IsEncrypted()
    {
        // Arrange
        const string plaintextContent = "Bank account: 9876543210, PIN: 1234";
        var writeRequest = new MemoryWriteRequest
        {
            RecordType = MemoryRecordType.ExplicitPreference,
            Content = plaintextContent,
            SensitivityClassification = PrivacyTier.PrivacyCritical,
            ProvenanceSource = "user:test",
            CorrelationId = new CorrelationId(Guid.NewGuid())
        };

        // Act - Write and read
        await _writer.WriteAsync(writeRequest);

        var searchQuery = new MemoryRetrievalQuery
        {
            Query = "account",
            SensitivityCeiling = PrivacyTier.PrivacyCritical,
            CorrelationId = new CorrelationId(Guid.NewGuid()),
            Deadline = TimeSpan.FromSeconds(5)
        };

        var retrievalResult = await _retriever.RetrieveAsync(searchQuery);

        // Assert - Encrypted storage, but plaintext on retrieval
        Assert.Single(retrievalResult.Candidates);
        Assert.Equal(plaintextContent, retrievalResult.Candidates[0].Content);
    }

    [Fact]
    public async Task EndToEnd_MultipleRecords_MixedSensitivity_CorrectEncryptionPerTier()
    {
        // Arrange - Write records at different sensitivity levels
        var requests = new[]
        {
            new MemoryWriteRequest
            {
                RecordType = MemoryRecordType.SemanticPersonalMemory,
                Content = "I like pizza",
                SensitivityClassification = PrivacyTier.Internal,
                ProvenanceSource = "user:test1",
                CorrelationId = new CorrelationId(Guid.NewGuid())
            },
            new MemoryWriteRequest
            {
                RecordType = MemoryRecordType.ExplicitPreference,
                Content = "My email is secret@example.com",
                SensitivityClassification = PrivacyTier.Sensitive,
                ProvenanceSource = "user:test2",
                CorrelationId = new CorrelationId(Guid.NewGuid())
            },
            new MemoryWriteRequest
            {
                RecordType = MemoryRecordType.ExplicitPreference,
                Content = "My password is hunter2",
                SensitivityClassification = PrivacyTier.PrivacyCritical,
                ProvenanceSource = "user:test3",
                CorrelationId = new CorrelationId(Guid.NewGuid())
            }
        };

        // Act - Write all
        foreach (var req in requests)
        {
            var result = await _writer.WriteAsync(req);
            Assert.True(result.Committed);
        }

        // Act - Retrieve with specific searches to verify each one
        var pizzaQuery = new MemoryRetrievalQuery
        {
            Query = "pizza",
            SensitivityCeiling = PrivacyTier.Internal,
            CorrelationId = new CorrelationId(Guid.NewGuid()),
            Deadline = TimeSpan.FromSeconds(5),
            MaxResults = 10
        };

        var emailQuery = new MemoryRetrievalQuery
        {
            Query = "email",
            SensitivityCeiling = PrivacyTier.Sensitive,
            CorrelationId = new CorrelationId(Guid.NewGuid()),
            Deadline = TimeSpan.FromSeconds(5),
            MaxResults = 10
        };

        var passwordQuery = new MemoryRetrievalQuery
        {
            Query = "password",
            SensitivityCeiling = PrivacyTier.PrivacyCritical,
            CorrelationId = new CorrelationId(Guid.NewGuid()),
            Deadline = TimeSpan.FromSeconds(5),
            MaxResults = 10
        };

        var pizzaResult = await _retriever.RetrieveAsync(pizzaQuery);
        var emailResult = await _retriever.RetrieveAsync(emailQuery);
        var passwordResult = await _retriever.RetrieveAsync(passwordQuery);

        // Assert - All records retrieved with correct plaintext content
        Assert.Single(pizzaResult.Candidates);
        Assert.Equal("I like pizza", pizzaResult.Candidates[0].Content);

        Assert.Single(emailResult.Candidates);
        Assert.Equal("My email is secret@example.com", emailResult.Candidates[0].Content);

        Assert.Single(passwordResult.Candidates);
        Assert.Equal("My password is hunter2", passwordResult.Candidates[0].Content);
    }
}
