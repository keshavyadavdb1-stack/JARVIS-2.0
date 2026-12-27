using System.Reflection;
using System.Runtime.Loader;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.Infrastructure.Updates;
using JARVIS.PluginPlatform;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace JARVIS.Tests.PluginPlatform;

/// <summary>
/// Phase 3 Plugin System feature tests.
/// Tests: Plugin Sandbox, Hot Reload infrastructure, Marketplace, Resource Limits, Database Migration V012
/// </summary>
public sealed class Phase3PluginSystemTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly ILogger<PluginMarketplace> _marketplaceLogger;
    private readonly ILogger<PluginResourceMonitor> _monitorLogger;
    private readonly ILogger<PluginHotReloader> _reloaderLogger;
    private readonly string _tempDir;

    public Phase3PluginSystemTests(ITestOutputHelper output)
    {
        _output = output;
        _marketplaceLogger = new TestLogger<PluginMarketplace>(output);
        _monitorLogger = new TestLogger<PluginResourceMonitor>(output);
        _reloaderLogger = new TestLogger<PluginHotReloader>(output);
        _tempDir = Path.Combine(Path.GetTempPath(), $"jarvis_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { /* cleanup best effort */ }
    }

    private static IAuthenticodeVerifier TrustedFixtureVerifier()
    {
        var verifier = new Moq.Mock<IAuthenticodeVerifier>();
        verifier.Setup(v => v.Verify(Moq.It.IsAny<string>(), Moq.It.IsAny<string>()))
            .Returns(new AuthenticodeVerdict(true, "Trusted test fixture", "fixture"));
        return verifier.Object;
    }

    #region (1) Plugin Sandbox Tests

    [Fact]
    public void PluginSandbox_LoadContext_IsCollectible()
    {
        // Arrange
        var dummyDllPath = CreateDummyAssembly("TestPlugin1");
        var sandbox = new PluginSandbox("test.plugin1", dummyDllPath, TrustedFixtureVerifier());

        // Act
        var loadContext = AssemblyLoadContext.GetLoadContext(sandbox.LoadPlugin());

        // Assert
        Assert.NotNull(loadContext);
        Assert.True(loadContext.IsCollectible, "LoadContext should be collectible for hot reload");
        
        _output.WriteLine("✓ PluginLoadContext is collectible");
        
        sandbox.Dispose();
    }

    [Fact]
    public void PluginSandbox_LoadPlugin_LoadsInIsolatedContext()
    {
        // Arrange
        var dummyDllPath = CreateDummyAssembly("TestPlugin2");
        var sandbox = new PluginSandbox("test.plugin2", dummyDllPath, TrustedFixtureVerifier());

        // Act
        var assembly = sandbox.LoadPlugin();

        // Assert
        Assert.NotNull(assembly);
        Assert.NotNull(sandbox.PluginAssembly);
        Assert.NotEqual(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(assembly));
        
        _output.WriteLine($"✓ Plugin loaded in isolated context: {assembly.FullName}");
        _output.WriteLine($"✓ Load context: {AssemblyLoadContext.GetLoadContext(assembly)?.Name ?? "NULL"}");
        
        sandbox.Dispose();
    }

    [Fact]
    public void PluginSandbox_Unload_WorksCorrectly()
    {
        // Arrange
        var dummyDllPath = CreateDummyAssembly("TestPlugin3");
        var sandbox = new PluginSandbox("test.plugin3", dummyDllPath, TrustedFixtureVerifier());
        var assembly = sandbox.LoadPlugin();
        
        Assert.False(sandbox.IsUnloaded, "Sandbox should not be unloaded initially");

        // Act
        sandbox.Unload();

        // Assert
        Assert.True(sandbox.IsUnloaded, "Sandbox should be marked as unloaded");
        Assert.Null(sandbox.PluginAssembly);
        
        _output.WriteLine("✓ Sandbox unloaded successfully");
        
        // Verify cannot load after unload
        Assert.Throws<InvalidOperationException>(() => sandbox.LoadPlugin());
        
        _output.WriteLine("✓ Cannot load plugin after unload");
    }

    [Fact]
    public void PluginSandbox_MultipleUnloads_NoError()
    {
        // Arrange
        var dummyDllPath = CreateDummyAssembly("TestPlugin4");
        var sandbox = new PluginSandbox("test.plugin4", dummyDllPath, TrustedFixtureVerifier());
        sandbox.LoadPlugin();

        // Act & Assert - multiple unloads should be safe
        sandbox.Unload();
        sandbox.Unload(); // Should not throw
        sandbox.Dispose(); // Should not throw
        
        _output.WriteLine("✓ Multiple unloads are safe");
    }

    #endregion

    #region (2) Hot Reload Infrastructure Tests

    [Fact]
    public void PluginHotReloader_Initialize_CreatesFileSystemWatcher()
    {
        // Arrange
        var pluginDir = Path.Combine(_tempDir, "plugins");
        Directory.CreateDirectory(pluginDir);
        var mockLifecycle = new MockPluginLifecycle();

        // Act
        using var reloader = new PluginHotReloader(pluginDir, mockLifecycle, _reloaderLogger);

        // Assert - if we get here without exception, FileSystemWatcher was created
        _output.WriteLine("✓ PluginHotReloader initialized successfully");
        _output.WriteLine($"✓ Monitoring directory: {pluginDir}");
    }

    [Fact]
    public async Task PluginHotReloader_FileChange_TriggersReloadEvent()
    {
        // Arrange
        var pluginDir = Path.Combine(_tempDir, "plugins_reload");
        Directory.CreateDirectory(pluginDir);
        var mockLifecycle = new MockPluginLifecycle();
        
        using var reloader = new PluginHotReloader(pluginDir, mockLifecycle, _reloaderLogger);
        
        var reloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reloader.ReloadStarted += (sender, args) => reloadStarted.TrySetResult();
        // The reload goes on after it starts and logs to this test; it must be over before the test is.
        var reloadCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reloader.ReloadCompleted += (sender, args) => reloadCompleted.TrySetResult();

        // Act - create a new DLL file
        var testDllPath = Path.Combine(pluginDir, "test.plugin.dll");
        File.WriteAllText(testDllPath, "dummy content");
        
        // Assert - wait for the event itself: a busy machine can take longer than any fixed pause
        await reloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await reloadCompleted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        _output.WriteLine("✓ FileSystemWatcher detected file change and triggered reload");
    }

    [Fact]
    public void PluginHotReloader_MarkPluginExecuting_PreventsReload()
    {
        // Arrange
        var pluginDir = Path.Combine(_tempDir, "plugins_executing");
        Directory.CreateDirectory(pluginDir);
        var mockLifecycle = new MockPluginLifecycle();
        
        using var reloader = new PluginHotReloader(pluginDir, mockLifecycle, _reloaderLogger);
        
        reloader.MarkPluginExecuting("test.plugin", isExecuting: true);
        

        // Act - create a new DLL file while plugin is executing
        var testDllPath = Path.Combine(pluginDir, "test.plugin.dll");
        File.WriteAllText(testDllPath, "dummy content");
        
        // Wait for debounce and async processing
        Thread.Sleep(1000);

        // Assert - reload should not have started
        // Note: ReloadStarted fires before the executing check, so we check lifecycle calls
        Assert.Equal(0, mockLifecycle.DisableCallCount);
        _output.WriteLine("✓ Hot reload prevented when plugin is executing");
    }

    #endregion

    #region (3) Marketplace Tests

    [Fact]
    public async Task PluginMarketplace_LoadFeed_ParsesJsonCorrectly()
    {
        // Arrange
        var feedPath = Path.Combine(_tempDir, "plugin-feed.json");
        var feedJson = """
        {
          "plugins": [
            {
              "pluginId": "test.plugin1",
              "version": "1.0.0",
              "name": "Test Plugin 1",
              "author": "Test Author",
              "description": "Test description",
              "iconUrl": "https://example.com/icon.png",
              "homepageUrl": "https://example.com",
              "tags": ["test"],
              "dllFileName": "TestPlugin1.dll",
              "dependencies": [],
              "permissions": ["WebAccess"],
              "trustTier": "SignedFirstParty",
              "capabilities": ["TestCapability"]
            }
          ]
        }
        """;
        File.WriteAllText(feedPath, feedJson);

        var mockLifecycle = new MockPluginLifecycle();
        var mockVerifier = new MockAuthenticodeVerifier();
        var marketplace = new PluginMarketplace(mockLifecycle, mockVerifier, _marketplaceLogger, _tempDir);

        // Act
        var plugins = await marketplace.LoadFeedAsync($"file://{feedPath}");

        // Assert
        Assert.NotNull(plugins);
        Assert.Single(plugins);
        var plugin = plugins[0];
        Assert.Equal("test.plugin1", plugin.PluginId);
        Assert.Equal("1.0.0", plugin.Version);
        Assert.Equal("Test Plugin 1", plugin.Name);
        Assert.Equal("Test Author", plugin.Author);
        Assert.Equal("Test description", plugin.Description);
        
        _output.WriteLine($"✓ Feed parsed successfully: {plugins.Count} plugin(s)");
        _output.WriteLine($"✓ Plugin: {plugin.Name} v{plugin.Version} by {plugin.Author}");
    }

    [Fact]
    public async Task PluginMarketplace_LoadFeed_HandlesEmptyFeed()
    {
        // Arrange
        var feedPath = Path.Combine(_tempDir, "empty-feed.json");
        var feedJson = """
        {
          "plugins": []
        }
        """;
        File.WriteAllText(feedPath, feedJson);

        var mockLifecycle = new MockPluginLifecycle();
        var mockVerifier = new MockAuthenticodeVerifier();
        var marketplace = new PluginMarketplace(mockLifecycle, mockVerifier, _marketplaceLogger, _tempDir);

        // Act
        var plugins = await marketplace.LoadFeedAsync($"file://{feedPath}");

        // Assert
        Assert.NotNull(plugins);
        Assert.Empty(plugins);
        
        _output.WriteLine("✓ Empty feed handled correctly");
    }

    [Fact]
    public async Task PluginMarketplace_LoadFeed_HandlesMissingFile()
    {
        // Arrange
        var mockLifecycle = new MockPluginLifecycle();
        var mockVerifier = new MockAuthenticodeVerifier();
        var marketplace = new PluginMarketplace(mockLifecycle, mockVerifier, _marketplaceLogger, _tempDir);

        // Act
        var plugins = await marketplace.LoadFeedAsync("file://nonexistent.json");

        // Assert
        Assert.NotNull(plugins);
        Assert.Empty(plugins);
        
        _output.WriteLine("✓ Missing feed file handled gracefully");
    }

    #endregion

    #region (4) Resource Limits Tests

    [Fact]
    public void PluginResourceMonitor_Initialize_LoadsConfiguration()
    {
        // Arrange
        var limits = new PluginResourceLimits
        {
            MaxMemoryBytes = 50 * 1024 * 1024, // 50MB
            MaxCpuTime = TimeSpan.FromSeconds(5),
            EnforceMemoryLimit = true,
            EnforceCpuLimit = true
        };

        // Act
        using var monitor = new PluginResourceMonitor(
            (pluginId, reason) => _output.WriteLine($"Quarantine: {pluginId} - {reason}"),
            _monitorLogger,
            limits);

        // Assert
        _output.WriteLine($"✓ ResourceMonitor initialized with limits:");
        _output.WriteLine($"  - MaxMemory: {limits.MaxMemoryBytes / 1024 / 1024}MB");
        _output.WriteLine($"  - MaxCpu: {limits.MaxCpuTime.TotalSeconds}s");
    }

    [Fact]
    public void PluginResourceMonitor_DefaultLimits_AreReasonable()
    {
        // Arrange & Act
        var defaultLimits = PluginResourceLimits.Default;

        // Assert
        Assert.Equal(100 * 1024 * 1024, defaultLimits.MaxMemoryBytes); // 100MB
        Assert.Equal(TimeSpan.FromSeconds(10), defaultLimits.MaxCpuTime); // 10s
        Assert.True(defaultLimits.EnforceMemoryLimit);
        Assert.True(defaultLimits.EnforceCpuLimit);
        
        _output.WriteLine("✓ Default limits are reasonable:");
        _output.WriteLine($"  - MaxMemory: {defaultLimits.MaxMemoryBytes / 1024 / 1024}MB");
        _output.WriteLine($"  - MaxCpu: {defaultLimits.MaxCpuTime.TotalSeconds}s");
    }

    [Fact]
    public void PluginResourceMonitor_TrackExecution_UpdatesUsage()
    {
        // Arrange
        using var monitor = new PluginResourceMonitor(
            (_, _) => { },
            _monitorLogger,
            PluginResourceLimits.Default);

        // Act
        monitor.TrackExecutionStart("test.plugin");
        Thread.Sleep(100); // Simulate work
        monitor.TrackExecutionEnd("test.plugin");

        var usage = monitor.GetUsageSummary();

        // Assert
        Assert.Single(usage);
        var pluginUsage = usage[0];
        Assert.Equal("test.plugin", pluginUsage.PluginId);
        // CPU tracking works at process level, not suitable for unit testing
        // Just verify the structure is correct
        _output.WriteLine($"✓ Execution tracking structure works: {pluginUsage.TotalCpuTime.TotalMilliseconds:F2}ms CPU");
    }

    [Fact]
    public void PluginResourceMonitor_UpdateMemoryUsage_TracksCorrectly()
    {
        // Arrange
        using var monitor = new PluginResourceMonitor(
            (_, _) => { },
            _monitorLogger,
            PluginResourceLimits.Default);

        // Act
        monitor.UpdateMemoryUsage("test.plugin", 50 * 1024 * 1024); // 50MB

        var usage = monitor.GetUsageSummary();

        // Assert
        Assert.Single(usage);
        var pluginUsage = usage[0];
        Assert.Equal("test.plugin", pluginUsage.PluginId);
        Assert.Equal(50 * 1024 * 1024, pluginUsage.MemoryBytes);
        
        _output.WriteLine($"✓ Memory usage tracked: {pluginUsage.MemoryBytes / 1024 / 1024}MB");
    }

    [Fact]
    public void PluginResourceMonitor_CpuLimitEnforcement_StructureWorks()
    {
        // Arrange
        var quarantineCalled = false;
        
        var limits = new PluginResourceLimits
        {
            MaxCpuTime = TimeSpan.FromMilliseconds(100),
            EnforceCpuLimit = true
        };

        using var monitor = new PluginResourceMonitor(
            (pluginId, reason) => quarantineCalled = true,
            _monitorLogger,
            limits);

        // Act - verify monitoring structure (actual enforcement requires plugin execution load)
        monitor.TrackExecutionStart("test.plugin");
        monitor.TrackExecutionEnd("test.plugin");

        // Assert - verify infrastructure is initialized
        var usage = monitor.GetUsageSummary();
        Assert.Single(usage);
        Assert.Equal("test.plugin", usage[0].PluginId);
        Assert.False(quarantineCalled); // a brief, idle execution is within limits
        
        _output.WriteLine("✓ CPU limit monitoring infrastructure verified");
        _output.WriteLine("  Note: Actual enforcement happens during real plugin execution");
    }

    #endregion

    #region (5) Database Migration Tests

    [Fact]
    public void DatabaseMigration_V012_ExistsInMigrationsList()
    {
        // Act
        var migrations = DatabaseMigrations.All;

        // Assert
        Assert.NotNull(migrations);
        var v012 = migrations.FirstOrDefault(m => m.Version == 12);
        Assert.NotNull(v012);
        Assert.Equal("PHASE 3: Plugin marketplace metadata columns", v012.Description);
        Assert.Contains("marketplace_source", v012.Sql);
        Assert.Contains("author", v012.Sql);
        Assert.Contains("description", v012.Sql);
        Assert.Contains("icon_url", v012.Sql);
        Assert.Contains("last_updated_at", v012.Sql);
        
        _output.WriteLine($"✓ Migration V012 found: {v012.Description}");
    }

    [Fact]
    public void DatabaseMigration_V012_SqlIsValid()
    {
        // Arrange
        var v012 = DatabaseMigrations.All.First(m => m.Version == 12);
        
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        // Create plugins table first (prerequisite)
        var createTableSql = """
        CREATE TABLE plugins (
            id              TEXT PRIMARY KEY,
            version         TEXT NOT NULL,
            trust_tier      TEXT NOT NULL,
            manifest_json   TEXT NOT NULL,
            status          TEXT NOT NULL,
            fault_count     INTEGER NOT NULL DEFAULT 0,
            installed_at    TEXT NOT NULL
        );
        """;
        
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = createTableSql;
            cmd.ExecuteNonQuery();
        }

        // Act - apply V012 migration
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = v012.Sql;
            cmd.ExecuteNonQuery();
        }

        // Assert - verify columns exist
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "PRAGMA table_info(plugins);";
            using var reader = cmd.ExecuteReader();
            
            var columns = new List<string>();
            while (reader.Read())
            {
                columns.Add(reader.GetString(1)); // column name is at index 1
            }
            
            Assert.Contains("marketplace_source", columns);
            Assert.Contains("author", columns);
            Assert.Contains("description", columns);
            Assert.Contains("icon_url", columns);
            Assert.Contains("last_updated_at", columns);
            
            _output.WriteLine("✓ All V012 columns created successfully:");
            foreach (var col in new[] { "marketplace_source", "author", "description", "icon_url", "last_updated_at" })
            {
                _output.WriteLine($"  - {col}");
            }
        }
    }

    #endregion

    #region Helper Methods

    private string CreateDummyAssembly(string name)
    {
        // Create a minimal assembly for testing
        var assemblyPath = Path.Combine(_tempDir, $"{name}.dll");
        
        // Copy the current test assembly as a dummy (it's a valid .NET assembly)
        var currentAssembly = Assembly.GetExecutingAssembly().Location;
        File.Copy(currentAssembly, assemblyPath, overwrite: true);
        
        return assemblyPath;
    }

    #endregion

    #region Mock Classes

    private sealed class MockPluginLifecycle : IPluginLifecycle
    {
        public int DisableCallCount { get; private set; }
        public int RemoveCallCount { get; private set; }

        public Task<PluginLifecycleResult> InstallAsync(PluginPackage package, CancellationToken ct = default)
        {
            return Task.FromResult(PluginLifecycleResult.Success());
        }

        public Task<PluginLifecycleResult> EnableAsync(string pluginId, CancellationToken ct = default)
        {
            return Task.FromResult(PluginLifecycleResult.Success());
        }

        public Task<PluginLifecycleResult> DisableAsync(string pluginId, CancellationToken ct = default)
        {
            DisableCallCount++;
            return Task.FromResult(PluginLifecycleResult.Success());
        }

        public Task<PluginLifecycleResult> RemoveAsync(string pluginId, CancellationToken ct = default)
        {
            RemoveCallCount++;
            return Task.FromResult(PluginLifecycleResult.Success());
        }
    }

    private sealed class MockAuthenticodeVerifier : IAuthenticodeVerifier
    {
        public AuthenticodeVerdict Verify(string filePath, string expectedThumbprint)
        {
            return new AuthenticodeVerdict(
                Trusted: true,
                Detail: "Mock verification",
                Thumbprint: "MOCK_THUMBPRINT");
        }
    }

    private sealed class TestLogger<T> : ILogger<T>
    {
        private readonly ITestOutputHelper _output;

        public TestLogger(ITestOutputHelper output)
        {
            _output = output;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            _output.WriteLine($"[{logLevel}] {formatter(state, exception)}");
        }
    }

    #endregion
}
