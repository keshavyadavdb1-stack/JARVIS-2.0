namespace JARVIS.ResultIntelligence;

/// <summary>
/// Bounded resource and policy settings for result grounding, local evaluation,
/// optional synthesis and the in-memory recent-result snapshot store.
/// </summary>
public sealed record ResultReasoningOptions
{
    /// <summary>Measurements older than this are flagged stale.</summary>
    public TimeSpan FreshnessWindow { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Largest allowed timestamp spread when combining two measurements.</summary>
    public TimeSpan MaxTimestampSkew { get; init; } = TimeSpan.FromMinutes(2);

    public TimeSpan SnapshotTtl { get; init; } = TimeSpan.FromMinutes(5);
    public int MaxSnapshotsPerSession { get; init; } = 8;
    public int MaxSnapshotSessions { get; init; } = 32;

    public TimeSpan SynthesisDeadline { get; init; } = TimeSpan.FromSeconds(12);
    public int SynthesisMaxTokens { get; init; } = 350;
    public double SynthesisTemperature { get; init; } = 0.2;
    public int MaxGroundedCharsForPrompt { get; init; } = 4000;
    public int MaxGroundedResultsPerPrompt { get; init; } = 6;

    public int MaxListItems { get; init; } = 32;
    public int MaxTextLength { get; init; } = 500;
    public bool EnableOnlineSynthesis { get; init; } = true;
    public int ShortenAnswerMaxChars { get; init; } = 220;
}
