namespace JARVIS.Contracts.Common;

/// <summary>
/// Governs retry eligibility for a capability invocation.
/// Interface Spec §2.7 Module Profile — retry behavior.
/// </summary>
public enum IdempotencyClass
{
    /// <summary>Safe to retry unconditionally with the same inputs.</summary>
    Idempotent = 0,

    /// <summary>Safe to retry only when the same idempotency key is supplied.</summary>
    IdempotentWithKey = 1,

    /// <summary>Must never be automatically retried. Requires fresh authorization on each attempt.</summary>
    NonIdempotent = 2
}
