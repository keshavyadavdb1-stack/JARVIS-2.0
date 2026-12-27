namespace JARVIS.Contracts.Common;

/// <summary>
/// Immutable identifier propagated across all modules for a single turn.
/// Canonical spec §7.12 — every turn receives one correlation ID.
/// </summary>
public readonly record struct CorrelationId(Guid Value)
{
    public static CorrelationId New() => new(Guid.NewGuid());
    public static CorrelationId Empty => new(Guid.Empty);
    public override string ToString() => Value.ToString("D");
}
