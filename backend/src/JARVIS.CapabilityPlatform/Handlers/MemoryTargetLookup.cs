using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// Finds the saved fact a natural-language delete or correct refers to. It searches what
/// recall can show — saved facts, clipboard notes and this session's notes — and treats
/// copies of the same text as one fact, so a repeated note never blocks its own removal.
/// </summary>
internal static class MemoryTargetLookup
{
    internal const int MaxCopies = 20;

    internal enum Outcome { Found, NotFound, Ambiguous }

    internal static async Task<(Outcome Outcome, IReadOnlyList<MemoryRecord> Copies)> FindAsync(
        IMemoryRetrieve retrieve, string capabilityId, string query, Guid? sessionId, CancellationToken ct)
    {
        var hits = await retrieve.RetrieveAsync(new MemoryRetrievalQuery
        {
            RequestingCapabilityId = capabilityId,
            Query = query,
            SessionId = sessionId == Guid.Empty ? null : sessionId,
            SensitivityCeiling = PrivacyTier.PrivacyCritical,
            CorrelationId = CorrelationId.New(),
            Deadline = TimeSpan.FromSeconds(3),
            MatchFactTopic = true,
            MaxResults = MaxCopies + 1,
            // Only what the user explicitly stored; never conversation archives that merely
            // mention the words. Clipboard notes are explicit saves held as working memory.
            SourceFilter = [MemoryRecordType.ExplicitPreference, MemoryRecordType.SemanticPersonalMemory,
                            MemoryRecordType.WorkingMemory]
        }, ct);
        if (hits.Candidates.Count == 0)
            return (hits.IsPartialSource ? Outcome.Ambiguous : Outcome.NotFound, []);
        var distinct = hits.Candidates
            .Select(c => c.Content.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        if (hits.IsPartialSource || distinct > 1 || hits.Candidates.Count > MaxCopies)
            return (Outcome.Ambiguous, []);
        return (Outcome.Found, hits.Candidates);
    }
}
