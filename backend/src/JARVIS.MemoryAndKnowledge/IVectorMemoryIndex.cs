namespace JARVIS.MemoryAndKnowledge;

/// <summary>
/// Derived vector index for semantic recall (ADR-025/027).
/// Phase 2: hashed bag-of-words vectors — no cloud embeddings, no audio, no model download.
/// Registered in the same change that wires delete/re-embed into <see cref="MemoryGovernance"/>
/// (ADR-043 entry criterion).
/// </summary>
public interface IVectorMemoryIndex
{
    bool IsRegistered { get; }

    void Upsert(Guid recordId, string content);

    /// <returns>true if the id was present and is now gone.</returns>
    bool Delete(Guid recordId);

    bool Contains(Guid recordId);

    IReadOnlyList<(Guid RecordId, double Score)> Search(string query, int maxResults);
}
