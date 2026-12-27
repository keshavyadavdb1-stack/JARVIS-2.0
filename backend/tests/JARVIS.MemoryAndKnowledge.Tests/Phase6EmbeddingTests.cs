using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge.Embeddings;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.MemoryAndKnowledge.Tests;

/// <summary>
/// Tests for Phase 6: Embedding system and semantic memory.
/// </summary>
public sealed class Phase6EmbeddingTests : IDisposable
{
    private readonly JarvisDatabase _db;
    private readonly EmbeddingRepository _embeddingRepo;
    private readonly IEmbeddingProvider _embeddingProvider;

    public Phase6EmbeddingTests()
    {
        // Use simple in-memory database (shared cache not needed for isolated test instances)
        _db = new JarvisDatabase($"file:test_{Guid.NewGuid():N}?mode=memory&cache=shared", NullLogger<JarvisDatabase>.Instance);
        _db.InitializeAsync().GetAwaiter().GetResult();

        _embeddingRepo = new EmbeddingRepository(_db, NullLogger<EmbeddingRepository>.Instance);
        _embeddingProvider = new SimpleEmbeddingProvider(384);
    }

    [Fact]
    public async Task EmbeddingProvider_GeneratesValidVectors()
    {
        // Arrange
        var text = "The quick brown fox jumps over the lazy dog";

        // Act
        var embedding = await _embeddingProvider.GenerateEmbeddingAsync(text);

        // Assert
        Assert.Equal(384, embedding.Length);
        Assert.NotEqual(0, embedding.Sum()); // Non-zero vector
        
        // Should be normalized (magnitude ≈ 1.0)
        var magnitude = Math.Sqrt(embedding.Sum(x => x * x));
        Assert.InRange(magnitude, 0.99, 1.01);
    }

    [Fact]
    public async Task EmbeddingProvider_GeneratesSimilarVectorsForSimilarText()
    {
        // Arrange
        var text1 = "The cat sits on the mat";
        var text2 = "A cat is sitting on a mat";
        var text3 = "The weather is sunny today";

        // Act
        var emb1 = await _embeddingProvider.GenerateEmbeddingAsync(text1);
        var emb2 = await _embeddingProvider.GenerateEmbeddingAsync(text2);
        var emb3 = await _embeddingProvider.GenerateEmbeddingAsync(text3);

        var sim_1_2 = VectorSimilarity.CosineSimilarity(emb1, emb2);
        var sim_1_3 = VectorSimilarity.CosineSimilarity(emb1, emb3);

        // Assert
        // Similar texts should have higher similarity than unrelated texts
        Assert.True(sim_1_2 > sim_1_3, $"Expected similar texts to have higher similarity. sim(1,2)={sim_1_2:F3}, sim(1,3)={sim_1_3:F3}");
    }

    [Fact]
    public async Task EmbeddingRepository_CanStoreAndRetrieve()
    {
        // Arrange
        var recordId = Guid.NewGuid();
        var embedding = await _embeddingProvider.GenerateEmbeddingAsync("Test content");

        // Act - Store
        await _embeddingRepo.StoreEmbeddingAsync(recordId, embedding, _embeddingProvider.ModelName);

        // Act - Retrieve
        var retrieved = await _embeddingRepo.GetEmbeddingAsync(recordId);

        // Assert
        Assert.NotNull(retrieved);
        Assert.Equal(embedding.Length, retrieved.Length);
        Assert.Equal(embedding, retrieved);
    }

    [Fact]
    public async Task EmbeddingRepository_CanFindSimilar()
    {
        // Arrange
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();

        var emb1 = await _embeddingProvider.GenerateEmbeddingAsync("machine learning artificial intelligence");
        var emb2 = await _embeddingProvider.GenerateEmbeddingAsync("AI and ML algorithms");
        var emb3 = await _embeddingProvider.GenerateEmbeddingAsync("cooking recipes for dinner");

        await _embeddingRepo.StoreEmbeddingAsync(id1, emb1, _embeddingProvider.ModelName);
        await _embeddingRepo.StoreEmbeddingAsync(id2, emb2, _embeddingProvider.ModelName);
        await _embeddingRepo.StoreEmbeddingAsync(id3, emb3, _embeddingProvider.ModelName);

        // Act - Search with a similar query
        var queryEmbedding = await _embeddingProvider.GenerateEmbeddingAsync("deep learning neural networks");
        var results = await _embeddingRepo.FindSimilarAsync(queryEmbedding, topN: 3, minSimilarity: 0.0f);

        // Assert
        Assert.NotEmpty(results);
        
        // First result should be more similar to ML/AI than cooking
        var topResult = results.First();
        Assert.True(topResult.RecordId == id1 || topResult.RecordId == id2,
            "Top result should be one of the ML/AI related records");
    }

    [Fact]
    public async Task EmbeddingRepository_CanDelete()
    {
        // Arrange
        var recordId = Guid.NewGuid();
        var embedding = await _embeddingProvider.GenerateEmbeddingAsync("Test content");
        await _embeddingRepo.StoreEmbeddingAsync(recordId, embedding, _embeddingProvider.ModelName);

        // Act
        await _embeddingRepo.DeleteEmbeddingAsync(recordId);

        // Assert
        var retrieved = await _embeddingRepo.GetEmbeddingAsync(recordId);
        Assert.Null(retrieved);
    }

    [Fact]
    public async Task EmbeddingRepository_GetStats_ReturnsCorrectCounts()
    {
        // Arrange
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var emb1 = await _embeddingProvider.GenerateEmbeddingAsync("First document");
        var emb2 = await _embeddingProvider.GenerateEmbeddingAsync("Second document");

        await _embeddingRepo.StoreEmbeddingAsync(id1, emb1, "model-v1");
        await _embeddingRepo.StoreEmbeddingAsync(id2, emb2, "model-v1");

        // Act
        var stats = await _embeddingRepo.GetStatsAsync();

        // Assert
        Assert.Equal(2, stats.TotalEmbeddings);
        Assert.Equal(1, stats.UniqueModels);
        Assert.Equal(384, stats.AverageDimension);
    }

    [Fact]
    public void VectorSimilarity_CosineSimilarity_ReturnsCorrectValues()
    {
        // Arrange
        var v1 = new[] { 1.0f, 0.0f, 0.0f };
        var v2 = new[] { 1.0f, 0.0f, 0.0f };
        var v3 = new[] { 0.0f, 1.0f, 0.0f };
        var v4 = new[] { -1.0f, 0.0f, 0.0f };

        // Act & Assert
        Assert.Equal(1.0f, VectorSimilarity.CosineSimilarity(v1, v2), 2); // Identical
        Assert.Equal(0.0f, VectorSimilarity.CosineSimilarity(v1, v3), 2); // Orthogonal
        Assert.Equal(-1.0f, VectorSimilarity.CosineSimilarity(v1, v4), 2); // Opposite
    }

    [Fact]
    public void VectorSimilarity_Normalize_ProducesUnitVector()
    {
        // Arrange
        var vector = new[] { 3.0f, 4.0f, 0.0f };

        // Act
        var normalized = VectorSimilarity.Normalize(vector);

        // Assert
        var magnitude = Math.Sqrt(normalized.Sum(x => x * x));
        Assert.InRange(magnitude, 0.99, 1.01);
        Assert.Equal(0.6f, normalized[0], 2); // 3/5
        Assert.Equal(0.8f, normalized[1], 2); // 4/5
    }

    public void Dispose()
    {
        _db.Dispose();
    }
}
