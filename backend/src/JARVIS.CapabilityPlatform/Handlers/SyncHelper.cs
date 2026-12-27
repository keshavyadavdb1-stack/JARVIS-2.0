using System.Threading;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// Helper for running synchronous operations with CancellationToken support.
/// </summary>
internal static class SyncHelper
{
    /// <summary>
    /// Runs a synchronous function on a background thread, respecting CancellationToken.
    /// </summary>
    public static Task<T> RunAsync<T>(Func<T> func, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            return func();
        }, ct);
    }
}
