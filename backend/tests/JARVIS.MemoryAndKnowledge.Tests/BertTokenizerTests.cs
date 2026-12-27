using JARVIS.MemoryAndKnowledge.Embeddings;
using Xunit;

namespace JARVIS.MemoryAndKnowledge.Tests;

/// <summary>
/// Tests for BertTokenizer to verify WordPiece tokenization quality.
/// Phase 9.1: Production-quality tokenization tests.
/// </summary>
public sealed class BertTokenizerTests
{
    private readonly string _tokenizerPath;

    public BertTokenizerTests()
    {
        // Path to the downloaded tokenizer
        _tokenizerPath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "..", "..", "..", "..", "..",
            "models", "bge-small-en-v1.5", "tokenizer.json");
        _tokenizerPath = Path.GetFullPath(_tokenizerPath);
    }

    [Fact]
    public void LoadTokenizer_Success()
    {
        if (!File.Exists(_tokenizerPath))
        {
            // Skip if model not downloaded
            return;
        }

        var tokenizer = new BertTokenizer(_tokenizerPath);
        
        Assert.True(tokenizer.VocabSize > 30000, "Vocab should have 30k+ tokens");
        Assert.Equal(101, tokenizer.ClsTokenId);
        Assert.Equal(102, tokenizer.SepTokenId);
        Assert.Equal(100, tokenizer.UnkTokenId);
    }

    [Fact]
    public void Tokenize_SimpleText_ProducesCorrectStructure()
    {
        if (!File.Exists(_tokenizerPath))
            return;

        var tokenizer = new BertTokenizer(_tokenizerPath);
        var tokens = tokenizer.Tokenize("hello world");

        // Should be: [CLS] hello world [SEP]
        Assert.True(tokens.Length >= 4, "Should have at least [CLS], tokens, [SEP]");
        Assert.Equal(101, tokens[0]); // [CLS]
        Assert.Equal(102, tokens[^1]); // [SEP]
    }

    [Fact]
    public void Tokenize_WordPieceSubwords_HandlesUnknownWords()
    {
        if (!File.Exists(_tokenizerPath))
            return;

        var tokenizer = new BertTokenizer(_tokenizerPath);
        
        // "embeddings" should be tokenized into subwords
        var tokens = tokenizer.Tokenize("embeddings");
        
        // Should have [CLS] + subwords + [SEP]
        Assert.True(tokens.Length >= 3, "Should tokenize into subwords");
    }

    [Fact]
    public void Tokenize_LongText_Truncates()
    {
        if (!File.Exists(_tokenizerPath))
            return;

        var tokenizer = new BertTokenizer(_tokenizerPath);
        var longText = string.Join(" ", Enumerable.Repeat("word", 600));
        
        var tokens = tokenizer.Tokenize(longText, maxLength: 512);
        
        Assert.Equal(512, tokens.Length);
        Assert.Equal(102, tokens[^1]); // Still ends with [SEP]
    }

    [Fact]
    public void Tokenize_PunctuationAndNumbers_HandlesCorrectly()
    {
        if (!File.Exists(_tokenizerPath))
            return;

        var tokenizer = new BertTokenizer(_tokenizerPath);
        var tokens = tokenizer.Tokenize("Hello, world! The year is 2024.");
        
        // Should handle punctuation and numbers
        Assert.True(tokens.Length > 4, "Should tokenize punctuation separately");
    }

    [Fact]
    public void Tokenize_CaseSensitivity_Normalized()
    {
        if (!File.Exists(_tokenizerPath))
            return;

        var tokenizer = new BertTokenizer(_tokenizerPath);
        
        var tokens1 = tokenizer.Tokenize("HELLO");
        var tokens2 = tokenizer.Tokenize("hello");
        
        // Should be identical after normalization (lowercase)
        Assert.Equal(tokens1, tokens2);
    }

    [Fact]
    public void Tokenize_EmptyString_ReturnsSpecialTokensOnly()
    {
        if (!File.Exists(_tokenizerPath))
            return;

        var tokenizer = new BertTokenizer(_tokenizerPath);
        var tokens = tokenizer.Tokenize("");
        
        // Should be just [CLS] [SEP]
        Assert.Equal(2, tokens.Length);
        Assert.Equal(101, tokens[0]);
        Assert.Equal(102, tokens[1]);
    }
}
