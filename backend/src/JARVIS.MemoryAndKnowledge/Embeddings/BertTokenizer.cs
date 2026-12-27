using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace JARVIS.MemoryAndKnowledge.Embeddings;

/// <summary>
/// BERT WordPiece tokenizer for bge-small-en-v1.5.
/// Implements the full tokenization pipeline: normalize → pre-tokenize → WordPiece → add special tokens.
/// Phase 9: Production-quality tokenization for semantic embeddings.
/// </summary>
public sealed class BertTokenizer
{
    private readonly Dictionary<string, int> _vocab;
    private readonly Dictionary<int, string> _idToToken;
    private readonly int _unkTokenId;
    private readonly int _clsTokenId;
    private readonly int _sepTokenId;
    private readonly int _maxInputCharsPerWord = 200;

    // Special tokens from tokenizer.json
    private const int CLS_TOKEN_ID = 101;
    private const int SEP_TOKEN_ID = 102;
    private const int UNK_TOKEN_ID = 100;

    public BertTokenizer(string tokenizerJsonPath)
    {
        _vocab = new Dictionary<string, int>();
        _idToToken = new Dictionary<int, string>();
        
        // Default special token IDs
        _clsTokenId = CLS_TOKEN_ID;
        _sepTokenId = SEP_TOKEN_ID;
        _unkTokenId = UNK_TOKEN_ID;

        LoadVocabulary(tokenizerJsonPath);
    }

    private void LoadVocabulary(string tokenizerJsonPath)
    {
        var json = File.ReadAllText(tokenizerJsonPath);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // Load vocab from model.vocab
        if (root.TryGetProperty("model", out var model) &&
            model.TryGetProperty("vocab", out var vocab))
        {
            foreach (var prop in vocab.EnumerateObject())
            {
                var token = prop.Name;
                var id = prop.Value.GetInt32();
                _vocab[token] = id;
                _idToToken[id] = token;
            }
        }

        // Verify special tokens are present
        if (!_vocab.ContainsKey("[CLS]") || !_vocab.ContainsKey("[SEP]") || !_vocab.ContainsKey("[UNK]"))
        {
            throw new InvalidOperationException("Tokenizer vocabulary missing required special tokens");
        }
    }

    /// <summary>
    /// Tokenize text into token IDs suitable for BERT model input.
    /// Returns: [CLS] tokens... [SEP]
    /// </summary>
    public long[] Tokenize(string text, int maxLength = 512)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new[] { (long)_clsTokenId, (long)_sepTokenId };
        }

        // Step 1: Normalize (lowercase, clean)
        var normalized = Normalize(text);

        // Step 2: Pre-tokenize (split on whitespace and punctuation)
        var preTokens = PreTokenize(normalized);

        // Step 3: WordPiece tokenization
        var tokenIds = new List<long> { _clsTokenId };

        foreach (var preToken in preTokens)
        {
            var subTokenIds = WordPieceTokenize(preToken);
            tokenIds.AddRange(subTokenIds);
            
            // Stop if we're approaching max length (reserve 1 for [SEP])
            if (tokenIds.Count >= maxLength - 1)
                break;
        }

        // Step 4: Add [SEP] token
        tokenIds.Add(_sepTokenId);

        // Truncate if needed
        if (tokenIds.Count > maxLength)
        {
            tokenIds = tokenIds.Take(maxLength - 1).ToList();
            tokenIds.Add(_sepTokenId);
        }

        return tokenIds.ToArray();
    }

    private string Normalize(string text)
    {
        // BERT normalization: lowercase, strip accents (simplified)
        text = text.ToLowerInvariant();
        
        // Remove control characters
        text = Regex.Replace(text, @"[\x00-\x1F\x7F-\x9F]", " ");
        
        // Normalize whitespace
        text = Regex.Replace(text, @"\s+", " ").Trim();
        
        return text;
    }

    private List<string> PreTokenize(string text)
    {
        // BERT pre-tokenization: split on whitespace and punctuation
        // Keep punctuation as separate tokens
        var tokens = new List<string>();
        
        // Pattern: split on whitespace, but keep punctuation
        var pattern = @"(\w+|[^\w\s])";
        var matches = Regex.Matches(text, pattern);
        
        foreach (Match match in matches)
        {
            var token = match.Value;
            if (!string.IsNullOrWhiteSpace(token))
            {
                tokens.Add(token);
            }
        }
        
        return tokens;
    }

    private List<long> WordPieceTokenize(string word)
    {
        // WordPiece tokenization with ## prefix for subwords
        var tokens = new List<long>();

        if (word.Length > _maxInputCharsPerWord)
        {
            tokens.Add(_unkTokenId);
            return tokens;
        }

        // Try to match the whole word first
        if (_vocab.TryGetValue(word, out var wholeWordId))
        {
            tokens.Add(wholeWordId);
            return tokens;
        }

        // Otherwise, greedily tokenize with subwords
        int start = 0;
        var subTokens = new List<long>();

        while (start < word.Length)
        {
            int end = word.Length;
            string? matchedSubToken = null;
            int matchedTokenId = -1;

            // Greedy longest-match
            while (start < end)
            {
                var subStr = word.Substring(start, end - start);
                
                // Add ## prefix for non-first subwords
                var lookupToken = start == 0 ? subStr : "##" + subStr;

                if (_vocab.TryGetValue(lookupToken, out var tokenId))
                {
                    matchedSubToken = lookupToken;
                    matchedTokenId = tokenId;
                    break;
                }

                end--;
            }

            if (matchedSubToken == null)
            {
                // No match found - return [UNK] for the whole word
                return new List<long> { _unkTokenId };
            }

            subTokens.Add(matchedTokenId);
            start = end;
        }

        return subTokens;
    }

    public int VocabSize => _vocab.Count;
    public int ClsTokenId => _clsTokenId;
    public int SepTokenId => _sepTokenId;
    public int UnkTokenId => _unkTokenId;
}
