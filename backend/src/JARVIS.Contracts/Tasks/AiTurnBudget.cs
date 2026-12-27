namespace JARVIS.Contracts.Tasks;

/// <summary>Shared estimated-cost accounting for the cloud work initiated by one turn.</summary>
public sealed class AiTurnBudget
{
    public const string ExhaustedMessage = "This turn reached its estimated AI cost limit.";

    private static readonly AsyncLocal<AiTurnBudget?> Active = new();
    private readonly Lock _gate = new();
    private decimal _committedAndReserved;

    public static AiTurnBudget? Current => Active.Value;

    public bool TryReserve(decimal estimate, decimal limit)
    {
        lock (_gate)
        {
            if (estimate > limit - _committedAndReserved) return false;
            _committedAndReserved += estimate;
            return true;
        }
    }

    public void Reconcile(decimal estimate, decimal actual)
    {
        lock (_gate) _committedAndReserved += actual - estimate;
    }

    public IDisposable Enter()
    {
        var previous = Active.Value;
        Active.Value = this;
        return new Scope(previous);
    }

    // Async iterators resume in the caller's context after each yield. Enter around
    // each operation, so a paused enumerator never exposes its budget to its caller.
    public async ValueTask<T> RunAsync<T>(Func<ValueTask<T>> operation)
    {
        using var scope = Enter();
        return await operation().ConfigureAwait(false);
    }

    private sealed class Scope(AiTurnBudget? previous) : IDisposable
    {
        public void Dispose() => Active.Value = previous;
    }
}
