namespace JARVIS.MemoryAndKnowledge.Embeddings;

/// <summary>
/// Interface for generating text embeddings.
/// ADR-025: Semantic memory requires vector embeddings for similarity search.
/// </summary>
public interface IEmbeddingProvider
{
    /// <summary>
    /// Generate an embedding vector for the given text.
    /// Returns a normalized float array (typically 384 or 768 dimensions).
    /// </summary>
    Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken ct = default);

    /// <summary>
    /// Embedding dimension size (e.g., 384 for MiniLM, 768 for BERT).
    /// </summary>
    int DimensionSize { get; }

    /// <summary>
    /// Model name/identifier for provenance tracking.
    /// </summary>
    string ModelName { get; }
}

/// <summary>
/// Vector similarity calculation utilities.
/// </summary>
public static class VectorSimilarity
{
    /// <summary>
    /// Calculate cosine similarity between two vectors.
    /// Returns value between -1 (opposite) and 1 (identical).
    /// </summary>
    public static float CosineSimilarity(float[] a, float[] b)
    {
        if (a.Length != b.Length)
            throw new ArgumentException("Vectors must have same length");

        float dotProduct = 0f;
        float magnitudeA = 0f;
        float magnitudeB = 0f;

        for (int i = 0; i < a.Length; i++)
        {
            dotProduct += a[i] * b[i];
            magnitudeA += a[i] * a[i];
            magnitudeB += b[i] * b[i];
        }

        if (magnitudeA == 0f || magnitudeB == 0f)
            return 0f;

        return dotProduct / (MathF.Sqrt(magnitudeA) * MathF.Sqrt(magnitudeB));
    }

    /// <summary>
    /// Calculate Euclidean distance between two vectors.
    /// Lower values mean more similar.
    /// </summary>
    public static float EuclideanDistance(float[] a, float[] b)
    {
        if (a.Length != b.Length)
            throw new ArgumentException("Vectors must have same length");

        float sum = 0f;
        for (int i = 0; i < a.Length; i++)
        {
            float diff = a[i] - b[i];
            sum += diff * diff;
        }

        return MathF.Sqrt(sum);
    }

    /// <summary>
    /// Normalize a vector to unit length.
    /// </summary>
    public static float[] Normalize(float[] vector)
    {
        float magnitude = 0f;
        for (int i = 0; i < vector.Length; i++)
        {
            magnitude += vector[i] * vector[i];
        }

        if (magnitude == 0f)
            return vector;

        magnitude = MathF.Sqrt(magnitude);
        var normalized = new float[vector.Length];
        for (int i = 0; i < vector.Length; i++)
        {
            normalized[i] = vector[i] / magnitude;
        }

        return normalized;
    }
}
