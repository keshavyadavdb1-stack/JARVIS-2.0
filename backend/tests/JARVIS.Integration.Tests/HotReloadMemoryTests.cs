using JARVIS.Infrastructure.Updates;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using JARVIS.PluginPlatform;
using Xunit;

namespace JARVIS.Integration.Tests;

/// <summary>
/// Integration tests: Plugin hot-reload memory behaviour.
/// Verifies AssemblyLoadContext is properly collected after Dispose
/// so repeated hot-reload cycles do not leak memory.
/// </summary>
public class HotReloadMemoryTests
{
    // ─── Helpers ─────────────────────────────────────────────────────────────

    // The fixture loads only this repository's test assembly and performs no plugin actions.
    private static PluginSandbox CreateFixture() => new("test-plugin",
        typeof(HotReloadMemoryTests).Assembly.Location, new FixtureVerifier());

    private sealed class FixtureVerifier : IAuthenticodeVerifier
    {
        public AuthenticodeVerdict Verify(string filePath, string expectedThumbprint) =>
            new(true, "Trusted test fixture", "fixture");
    }

    /// <summary>
    /// Creates + disposes a PluginSandbox and returns a WeakReference to its ALC.
    /// NoInlining prevents the JIT from keeping the sandbox live past this frame.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<AssemblyLoadContext> CreateAndDispose()
    {
        var sandbox = CreateFixture();
        var weakRef = new WeakReference<AssemblyLoadContext>(AssemblyLoadContext.GetLoadContext(sandbox.LoadPlugin())!);
        sandbox.Dispose();   // calls Unload() internally
        return weakRef;
    }

    // ─── Tests ───────────────────────────────────────────────────────────────

    [Fact]
    public void Sandbox_AfterDispose_LoadContextIsCollected()
    {
        var weakRef = CreateAndDispose();

        for (int i = 0; i < 5; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.False(weakRef.TryGetTarget(out _),
            "AssemblyLoadContext should be GC-collected after PluginSandbox.Dispose()");
    }

    [Fact]
    public void Sandbox_MultipleDisposes_DoNotThrow()
    {
        var sandbox = CreateFixture();
        sandbox.Dispose();
        sandbox.Dispose(); // second call must be a safe no-op
    }

    [Fact]
    public void Sandbox_IsUnloaded_AfterDispose()
    {
        var sandbox = CreateFixture();
        Assert.False(sandbox.IsUnloaded);
        sandbox.Dispose();
        Assert.True(sandbox.IsUnloaded);
    }

    [Fact]
    public void Sandbox_LoadPlugin_ThrowsAfterDispose()
    {
        var sandbox = CreateFixture();
        sandbox.Dispose();
        Assert.Throws<InvalidOperationException>(() => sandbox.LoadPlugin());
    }

    [Fact]
    public void TenReloadCycles_ALCCollectedEachTime()
    {
        var leaks = new List<int>();

        for (int i = 0; i < 10; i++)
        {
            var weakRef = CreateAndDispose();

            for (int gc = 0; gc < 5; gc++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            if (weakRef.TryGetTarget(out _))
                leaks.Add(i + 1);
        }

        Assert.True(leaks.Count == 0,
            $"ALC leaked in cycle(s): {string.Join(", ", leaks)}");
    }

    [Fact]
    public void HotReloader_FileChange_RaisesReloadStartedEvent()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"jarvis-reload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        // Create a fake DLL so FileSystemWatcher has something to watch
        var fakePluginDll = Path.Combine(tempDir, "FakePlugin.dll");
        File.WriteAllBytes(fakePluginDll, Array.Empty<byte>());

        using var lifecycle = new FakePluginLifecycle();
        using var logger    = new FakeLogger<PluginHotReloader>();
        using var reloader  = new PluginHotReloader(tempDir, lifecycle, logger);

        string? reloadedId = null;
        reloader.ReloadStarted += (_, e) => reloadedId = e.PluginId;

        // Touch the file to trigger the watcher
        File.SetLastWriteTimeUtc(fakePluginDll, DateTime.UtcNow.AddSeconds(1));

        // Wait for debounce (500 ms) + event propagation; 30 s so a paused test machine doesn't fail it
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (reloadedId is null && DateTime.UtcNow < deadline)
            Thread.Sleep(50);

        try { Directory.Delete(tempDir, recursive: true); } catch { /* best-effort cleanup */ }

        Assert.Equal("FakePlugin", reloadedId);
    }
}
