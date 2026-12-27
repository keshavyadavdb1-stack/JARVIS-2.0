namespace JARVIS.Host;

/// <summary>Held for as long as JARVIS runs, so a second start can be recognised.</summary>
internal static class SingleInstance
{
    internal const string DefaultName = @"Local\JARVIS.Host.Running";

    /// <summary>Null when JARVIS is already running in this Windows session.</summary>
    public static IDisposable? TryAcquire(string name = DefaultName)
    {
        // Windows removes the name when its last holder ends, a crash included.
        var mutex = new Mutex(initiallyOwned: false, name, out var isFirst);
        if (isFirst) return mutex;
        mutex.Dispose();
        return null;
    }
}
