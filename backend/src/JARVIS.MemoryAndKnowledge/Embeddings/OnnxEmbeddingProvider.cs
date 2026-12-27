using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using System.Text.RegularExpressions;

namespace JARVIS.MemoryAndKnowledge.Embeddings;

/// <summary>
/// ONNX-based embedding provider using sentence-transformers models.
/// ADR-027: Real embeddings via ONNX Runtime for semantic memory.
/// 
/// Default model: BAAI/bge-small-en-v1.5 (384 dimensions, ~32MB INT8 quantized)
/// Download script: download-bge-model.ps1
/// 
/// Expected files in model directory:
/// - model_quantized.onnx (or model.onnx)
/// - tokenizer.json
/// - tokenizer_config.json
/// 
/// Falls back to SimpleEmbeddingProvider if model not found.
/// Phase 9.1: Now uses real BERT WordPiece tokenizer for production-quality embeddings.
/// </summary>
public sealed class OnnxEmbeddingProvider : IEmbeddingProvider, IDisposable
{
    private readonly InferenceSession? _session;
    private readonly BertTokenizer? _tokenizer;
    private readonly ILogger<OnnxEmbeddingProvider> _logger;
    private readonly string _modelPath;
    private readonly bool _isInitialized;

    public int DimensionSize { get; }
    public string ModelName { get; }

    public OnnxEmbeddingProvider(
        string modelPath,
        ILogger<OnnxEmbeddingProvider> logger,
        int dimensionSize = 384)
    {
        _modelPath = modelPath;
        _logger = logger;
        DimensionSize = dimensionSize;
        ModelName = "bge-small-en-v1.5";

        // Try to load ONNX model (prefer quantized version)
        var onnxModelPath = Path.Combine(modelPath, "model_quantized.onnx");
        if (!File.Exists(onnxModelPath))
        {
            onnxModelPath = Path.Combine(modelPath, "model.onnx");
        }
        
        var tokenizerPath = Path.Combine(modelPath, "tokenizer.json");

        if (File.Exists(onnxModelPath) && File.Exists(tokenizerPath))
        {
            try
            {
                var sessionOptions = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
                };

                _session = new InferenceSession(onnxModelPath, sessionOptions);
                _tokenizer = new BertTokenizer(tokenizerPath);
                _isInitialized = true;
                _logger.LogInformation("ONNX embedding model loaded from {Path} with real tokenizer (vocab size: {VocabSize})", 
                    onnxModelPath, _tokenizer.VocabSize);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load ONNX model from {Path}, will use fallback", onnxModelPath);
                _isInitialized = false;
            }
        }
        else
        {
            _logger.LogWarning("ONNX model or tokenizer not found at {Path}, using fallback embeddings", modelPath);
            _isInitialized = false;
        }
    }

    public async Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new float[DimensionSize];
        }

        if (!_isInitialized || _session == null)
        {
            // Fallback: deterministic hash-based embedding
            return await Task.Run(() => GenerateFallbackEmbedding(text), ct);
        }

        try
        {
            return await Task.Run(() => GenerateOnnxEmbedding(text), ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ONNX embedding generation failed, using fallback");
            return await Task.Run(() => GenerateFallbackEmbedding(text), ct);
        }
    }

    private float[] GenerateOnnxEmbedding(string text)
    {
        if (_session == null || _tokenizer == null)
            throw new InvalidOperationException("Session or tokenizer not initialized");

        // Phase 9.1: Use real BERT WordPiece tokenizer
        var inputIds = _tokenizer.Tokenize(text, maxLength: 512);

        // Create input tensors
        var inputIdsTensor = new DenseTensor<long>(inputIds, new[] { 1, inputIds.Length });
        var attentionMaskTensor = new DenseTensor<long>(
            Enumerable.Repeat(1L, inputIds.Length).ToArray(),
            new[] { 1, inputIds.Length });
        
        // token_type_ids: all zeros for single sentence (required by BGE model)
        var tokenTypeIdsTensor = new DenseTensor<long>(
            Enumerable.Repeat(0L, inputIds.Length).ToArray(),
            new[] { 1, inputIds.Length });

        // Create inputs (bge-small-en-v1.5 requires these 3 inputs)
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", inputIdsTensor),
            NamedOnnxValue.CreateFromTensor("attention_mask", attentionMaskTensor),
            NamedOnnxValue.CreateFromTensor("token_type_ids", tokenTypeIdsTensor)
        };

        // Run inference
        using var results = _session.Run(inputs);
        var output = results.First().AsEnumerable<float>().ToArray();

        // Take first DimensionSize elements and normalize
        var embedding = output.Take(DimensionSize).ToArray();
        return VectorSimilarity.Normalize(embedding);
    }

    private float[] GenerateFallbackEmbedding(string text)
    {
        // Deterministic hash-based embedding for when ONNX model is unavailable
        // This is similar to the bag-of-words approach but creates a fixed-size vector
        
        var embedding = new float[DimensionSize];
        var words = text.ToLowerInvariant()
            .Split(new[] { ' ', '\t', '\n', '\r', '.', ',', '!', '?' }, StringSplitOptions.RemoveEmptyEntries);

        foreach (var word in words)
        {
            var hash = GetStableHash(word);
            var index = Math.Abs(hash % DimensionSize);
            embedding[index] += 1.0f;
        }

        return VectorSimilarity.Normalize(embedding);
    }

    private static int GetStableHash(string text)
    {
        unchecked
        {
            int hash = 17;
            foreach (char c in text)
            {
                hash = hash * 31 + c;
            }
            return hash;
        }
    }

    public void Dispose()
    {
        _session?.Dispose();
    }
}

/// <summary>
/// Simple in-memory embedding provider for testing without ONNX model.
/// Uses deterministic hash-based embeddings with improved semantic matching.
/// Phase 9: Enhanced with word weighting and multi-gram support.
/// </summary>
public sealed class SimpleEmbeddingProvider : IEmbeddingProvider
{
    public int DimensionSize { get; }
    public string ModelName => "simple-hash-embeddings-v2";

    public SimpleEmbeddingProvider(int dimensionSize = 384)
    {
        DimensionSize = dimensionSize;
    }

    public Task<float[]> GenerateEmbeddingAsync(string text, CancellationToken ct = default)
    {
        var embedding = new float[DimensionSize];

        if (string.IsNullOrWhiteSpace(text))
            return Task.FromResult(embedding);

        // Normalize and tokenize
        var normalized = text.ToLowerInvariant();
        var words = normalized
            .Split(new[] { ' ', '\t', '\n', '\r', '.', ',', '!', '?', ';', ':', '"', '\'', '(', ')' }, 
                   StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length > 1) // Skip single characters
            .ToList();

        // Single words with TF weighting
        var wordCounts = new Dictionary<string, int>();
        foreach (var word in words)
        {
            wordCounts[word] = wordCounts.GetValueOrDefault(word) + 1;
        }

        foreach (var (word, count) in wordCounts)
        {
            var hash = GetStableHash(word);
            var index = Math.Abs(hash % DimensionSize);
            // TF weighting: more occurrences = higher weight
            embedding[index] += MathF.Log(1 + count);

            // Add to nearby dimensions for smoother distribution
            embedding[(index + 1) % DimensionSize] += 0.3f * MathF.Log(1 + count);
            embedding[(index + DimensionSize - 1) % DimensionSize] += 0.3f * MathF.Log(1 + count);
        }

        // Bigrams for better phrase matching
        for (int i = 0; i < words.Count - 1; i++)
        {
            var bigram = words[i] + " " + words[i + 1];
            var hash = GetStableHash(bigram);
            var index = Math.Abs(hash % DimensionSize);
            embedding[index] += 0.5f; // Bigrams get lower weight
        }

        // Trigrams for even better semantic capture
        if (words.Count >= 3)
        {
            for (int i = 0; i < words.Count - 2; i++)
            {
                var trigram = words[i] + " " + words[i + 1] + " " + words[i + 2];
                var hash = GetStableHash(trigram);
                var index = Math.Abs(hash % DimensionSize);
                embedding[index] += 0.25f; // Trigrams get even lower weight
            }
        }

        return Task.FromResult(VectorSimilarity.Normalize(embedding));
    }

    private static int GetStableHash(string text)
    {
        unchecked
        {
            int hash = 17;
            foreach (char c in text)
            {
                hash = hash * 31 + c;
            }
            return hash;
        }
    }
}
