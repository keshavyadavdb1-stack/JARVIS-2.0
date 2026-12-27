using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.Integration.Tests;

/// <summary>Minimal no-op IPluginLifecycle for hot-reload tests.</summary>
internal sealed class FakePluginLifecycle : IPluginLifecycle, IDisposable
{
    public Task<PluginLifecycleResult> InstallAsync(PluginPackage package, CancellationToken ct = default)
        => Task.FromResult(PluginLifecycleResult.Success());
    public Task<PluginLifecycleResult> EnableAsync(string pluginId, CancellationToken ct = default)
        => Task.FromResult(PluginLifecycleResult.Success());
    public Task<PluginLifecycleResult> DisableAsync(string pluginId, CancellationToken ct = default)
        => Task.FromResult(PluginLifecycleResult.Success());
    public Task<PluginLifecycleResult> RemoveAsync(string pluginId, CancellationToken ct = default)
        => Task.FromResult(PluginLifecycleResult.Success());
    public void Dispose() { }
}

/// <summary>Minimal no-op ILogger for hot-reload tests.</summary>
internal sealed class FakeLogger<T> : ILogger<T>, IDisposable
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => false;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) { }
    public void Dispose() { }
}
