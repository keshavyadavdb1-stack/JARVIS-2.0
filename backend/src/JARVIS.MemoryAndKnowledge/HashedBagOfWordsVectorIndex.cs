using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace JARVIS.MemoryAndKnowledge;

/// <summary>
/// Local hashed bag-of-words index. Deterministic, offline, no third-party model.
/// Good enough to exercise hybrid retrieval and the ADR-027 cascade.
/// </summary>
public sealed class HashedBagOfWordsVectorIndex : IVectorMemoryIndex
{
    private const int Dimensions = 256;
    private readonly ConcurrentDictionary<Guid, float[]> _vectors = new();

    public bool IsRegistered => true;

    public void Upsert(Guid recordId, string content) =>
        _vectors[recordId] = Embed(content);

    public bool Delete(Guid recordId) => _vectors.TryRemove(recordId, out _);

    public bool Contains(Guid recordId) => _vectors.ContainsKey(recordId);

    public IReadOnlyList<(Guid RecordId, double Score)> Search(string query, int maxResults)
    {
        if (string.IsNullOrWhiteSpace(query) || _vectors.IsEmpty)
            return [];

        var q = Embed(query);
        return _vectors
            .Select(kv => (kv.Key, Score: Cosine(q, kv.Value)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Take(Math.Max(1, maxResults))
            .ToList();
    }

    internal static float[] Embed(string text)
    {
        var vec = new float[Dimensions];
        foreach (var token in Tokenize(text))
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            var idx = BitConverter.ToUInt16(hash, 0) % Dimensions;
            var sign = (hash[2] & 1) == 0 ? 1f : -1f;
            vec[idx] += sign;
        }
        Normalize(vec);
        return vec;
    }

    private static IEnumerable<string> Tokenize(string text) =>
        text.ToLowerInvariant()
            .Split([' ', '\t', '\r', '\n', ',', '.', ';', ':', '!', '?', '/', '\\', '-', '_'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void Normalize(float[] v)
    {
        double sum = 0;
        foreach (var x in v) sum += x * x;
        var n = Math.Sqrt(sum);
        if (n < 1e-9) return;
        for (var i = 0; i < v.Length; i++) v[i] = (float)(v[i] / n);
    }

    private static double Cosine(float[] a, float[] b)
    {
        double dot = 0;
        for (var i = 0; i < a.Length; i++) dot += a[i] * b[i];
        return dot;
    }
}
