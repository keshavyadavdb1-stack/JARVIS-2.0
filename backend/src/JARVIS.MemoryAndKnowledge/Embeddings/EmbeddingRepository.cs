using JARVIS.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.Embeddings;

/// <summary>
/// Repository for storing and retrieving embedding vectors.
/// ADR-027: Semantic memory with real embeddings.
/// </summary>
public sealed class EmbeddingRepository
{
    private readonly JarvisDatabase _db;
    private readonly ILogger<EmbeddingRepository> _logger;

    public EmbeddingRepository(JarvisDatabase db, ILogger<EmbeddingRepository> logger)
    {
        _db = db;
        _logger = logger;
    }

    /// <summary>
    /// Store an embedding vector for a memory record.
    /// </summary>
    public async Task StoreEmbeddingAsync(
        Guid memoryRecordId,
        float[] embedding,
        string modelName,
        CancellationToken ct = default)
    {
        var blob = SerializeEmbedding(embedding);

        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO embedding_vectors
                    (memory_record_id, embedding_blob, embedding_model, dimension_size, created_at)
                VALUES (@id, @blob, @model, @dim, @created)
                """;
            cmd.Parameters.AddWithValue("@id", memoryRecordId.ToString());
            cmd.Parameters.AddWithValue("@blob", blob);
            cmd.Parameters.AddWithValue("@model", modelName);
            cmd.Parameters.AddWithValue("@dim", embedding.Length);
            cmd.Parameters.AddWithValue("@created", DateTime.UtcNow.ToString("o"));

            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);

        _logger.LogDebug("Stored embedding for memory record {RecordId} using model {Model}",
            memoryRecordId, modelName);
    }

    /// <summary>
    /// Retrieve an embedding vector for a memory record.
    /// </summary>
    public async Task<float[]?> GetEmbeddingAsync(
        Guid memoryRecordId,
        CancellationToken ct = default)
    {
        float[]? embedding = null;

        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT embedding_blob, dimension_size
                FROM embedding_vectors
                WHERE memory_record_id = @id
                """;
            cmd.Parameters.AddWithValue("@id", memoryRecordId.ToString());

            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                var blob = (byte[])reader["embedding_blob"];
                var dimensionSize = reader.GetInt32(1);
                embedding = DeserializeEmbedding(blob, dimensionSize);
            }
        }, ct);

        return embedding;
    }

    /// <summary>
    /// Find similar memory records using cosine similarity.
    /// Returns top N most similar record IDs with their similarity scores.
    /// </summary>
    public async Task<List<(Guid RecordId, float Similarity)>> FindSimilarAsync(
        float[] queryEmbedding,
        int topN = 10,
        float minSimilarity = 0.5f,
        CancellationToken ct = default)
    {
        var results = new List<(Guid, float)>();

        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT memory_record_id, embedding_blob, dimension_size
                FROM embedding_vectors
                """;

            var candidates = new List<(Guid, float)>();

            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var recordId = Guid.Parse(reader.GetString(0));
                var blob = (byte[])reader["embedding_blob"];
                var dimensionSize = reader.GetInt32(2);

                if (dimensionSize != queryEmbedding.Length)
                    continue; // Skip incompatible dimension sizes

                var embedding = DeserializeEmbedding(blob, dimensionSize);
                var similarity = VectorSimilarity.CosineSimilarity(queryEmbedding, embedding);

                if (similarity >= minSimilarity)
                {
                    candidates.Add((recordId, similarity));
                }
            }

            // Sort by similarity descending and take top N
            results = candidates
                .OrderByDescending(x => x.Item2)
                .Take(topN)
                .ToList();
        }, ct);

        return results;
    }

    /// <summary>
    /// Delete embedding for a memory record.
    /// </summary>
    public async Task DeleteEmbeddingAsync(Guid memoryRecordId, CancellationToken ct = default)
    {
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM embedding_vectors WHERE memory_record_id = @id";
            cmd.Parameters.AddWithValue("@id", memoryRecordId.ToString());
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);

        _logger.LogDebug("Deleted embedding for memory record {RecordId}", memoryRecordId);
    }

    /// <summary>
    /// Get statistics about stored embeddings.
    /// </summary>
    public async Task<EmbeddingStats> GetStatsAsync(CancellationToken ct = default)
    {
        var stats = new EmbeddingStats();

        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT 
                    COUNT(*) as total_count,
                    COUNT(DISTINCT embedding_model) as model_count,
                    AVG(dimension_size) as avg_dimension
                FROM embedding_vectors
                """;

            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                stats.TotalEmbeddings = reader.GetInt32(0);
                stats.UniqueModels = reader.GetInt32(1);
                stats.AverageDimension = reader.IsDBNull(2) ? 0 : (int)reader.GetDouble(2);
            }
        }, ct);

        return stats;
    }

    /// <summary>
    /// Serialize embedding vector to byte array.
    /// </summary>
    private static byte[] SerializeEmbedding(float[] embedding)
    {
        var bytes = new byte[embedding.Length * sizeof(float)];
        Buffer.BlockCopy(embedding, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    /// <summary>
    /// Deserialize embedding vector from byte array.
    /// </summary>
    private static float[] DeserializeEmbedding(byte[] blob, int dimensionSize)
    {
        var embedding = new float[dimensionSize];
        Buffer.BlockCopy(blob, 0, embedding, 0, blob.Length);
        return embedding;
    }
}

public sealed record EmbeddingStats
{
    public int TotalEmbeddings { get; set; }
    public int UniqueModels { get; set; }
    public int AverageDimension { get; set; }
}
