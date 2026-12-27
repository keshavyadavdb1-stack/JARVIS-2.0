using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge;

/// <summary>
/// IFC-CM-03 — Builds a trimmed, human-readable conversation history string
/// for inclusion in an AI context package (ADR-022).
///
/// Turns are fetched from <see cref="IConversationHistory"/>, formatted as
/// "[User]: ..." or "[JARVIS]: ...", and trimmed oldest-first until the
/// combined length is within <c>maxChars</c>.
/// </summary>
internal sealed class ConversationContextBuilder : IConversationContextBuilder
{
    private readonly IConversationHistory _history;
    private readonly ILogger<ConversationContextBuilder> _logger;

    private readonly Security.IMemoryPIIDetector? _pii;

    public ConversationContextBuilder(
        IConversationHistory history,
        ILogger<ConversationContextBuilder> logger,
        Security.IMemoryPIIDetector? pii = null)
    {
        _history = history;
        _logger  = logger;
        _pii = pii;
    }

    /// <inheritdoc/>
    public async Task<string> BuildContextAsync(
        string sessionId,
        int    maxTurns  = 10,
        int    maxChars  = 2000,
        CancellationToken ct = default)
    {
        var turns = await _history.GetRecentAsync(sessionId, maxTurns, ct);
        if (turns.Count == 0) return string.Empty;

        // Format each turn into a line
        var lines = turns
            .Select(t => t.Role == "user"
                ? $"[User]: {t.Content}"
                : $"[JARVIS]: {t.Content}")
            .ToList();

        // Trim oldest entries from the front until the joined string fits maxChars
        while (lines.Count > 0)
        {
            var joined = string.Join("\n", lines);
            if (joined.Length <= maxChars)
            {
                var redacted = _pii is null ? joined : await _pii.RedactPIIAsync(joined, ct: ct);
                if (redacted.Length <= maxChars) return redacted;
            }

            lines.RemoveAt(0);
        }

        return string.Empty;
    }
}
