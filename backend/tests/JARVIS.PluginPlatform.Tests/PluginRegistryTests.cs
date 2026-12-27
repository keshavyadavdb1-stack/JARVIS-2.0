using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using Microsoft.Extensions.Logging;
using Moq;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.PluginPlatform.Tests
{
    public class PluginRegistryTests
    {
        private readonly Mock<ILogger<PluginRegistry>> _mockLogger;
        private readonly PluginRegistry _registry;

        public PluginRegistryTests()
        {
            _mockLogger = new Mock<ILogger<PluginRegistry>>();
            _registry = new PluginRegistry(_mockLogger.Object);
        }

        private PluginManifest CreateTestManifest(string id, string name = "Test Plugin")
        {
            return new PluginManifest
            {
                Id = id,
                PluginId = id,  // Set both for compatibility
                Name = name,
                Version = "1.0.0",
                Description = "Test plugin",
                Author = "Test Author",
                EntryAssembly = "Test.dll",
                TrustTier = "SignedFirstParty",
                MinJarvisVersion = "0.8.0",
                Capabilities = new string[0],
                Dependencies = new string[0]
            };
        }

        [Fact]
        public void RegisterDiscovered_ValidPlugin_Succeeds()
        {
            // Arrange
            var manifest = CreateTestManifest("test.plugin");
            var pluginPath = "/test/path";

            // Act
            var result = _registry.RegisterDiscovered(manifest, pluginPath);

            // Assert
            Assert.True(result);
            var plugin = _registry.GetPlugin("test.plugin");
            Assert.NotNull(plugin);
            Assert.Equal("test.plugin", plugin.Manifest.Id);
            Assert.Equal(PluginState.Discovered, plugin.State);
            Assert.Equal(pluginPath, plugin.PluginPath);
        }

        [Fact]
        public void RegisterDiscovered_DuplicateId_ReturnsFalse()
        {
            // Arrange
            var manifest = CreateTestManifest("test.duplicate");
            _registry.RegisterDiscovered(manifest, "/path1");

            // Act
            var result = _registry.RegisterDiscovered(manifest, "/path2");

            // Assert
            Assert.False(result);
            var plugins = _registry.GetAllPlugins();
            Assert.Single(plugins);
        }

        [Fact]
        public void RegisterDiscovered_NullManifest_ThrowsException()
        {
            // Act & Assert
            Assert.Throws<ArgumentNullException>(() =>
                _registry.RegisterDiscovered(null!, "/path"));
        }

        [Fact]
        public void GetPlugin_ExistingId_ReturnsPlugin()
        {
            // Arrange
            var manifest = CreateTestManifest("test.exists");
            _registry.RegisterDiscovered(manifest, "/path");

            // Act
            var plugin = _registry.GetPlugin("test.exists");

            // Assert
            Assert.NotNull(plugin);
            Assert.Equal("test.exists", plugin.Manifest.Id);
        }

        [Fact]
        public void GetPlugin_NonExistentId_ReturnsNull()
        {
            // Act
            var plugin = _registry.GetPlugin("does.not.exist");

            // Assert
            Assert.Null(plugin);
        }

        [Fact]
        public void GetAllPlugins_EmptyRegistry_ReturnsEmpty()
        {
            // Act
            var plugins = _registry.GetAllPlugins();

            // Assert
            Assert.NotNull(plugins);
            Assert.Empty(plugins);
        }

        [Fact]
        public void GetAllPlugins_MultiplePlugins_ReturnsAll()
        {
            // Arrange
            _registry.RegisterDiscovered(CreateTestManifest("test.plugin1"), "/path1");
            _registry.RegisterDiscovered(CreateTestManifest("test.plugin2"), "/path2");
            _registry.RegisterDiscovered(CreateTestManifest("test.plugin3"), "/path3");

            // Act
            var plugins = _registry.GetAllPlugins();

            // Assert
            Assert.Equal(3, plugins.Count);
        }

        [Fact]
        public void GetPluginsByState_FiltersCorrectly()
        {
            // Arrange
            _registry.RegisterDiscovered(CreateTestManifest("test.discovered"), "/path1");
            
            var loadedManifest = CreateTestManifest("test.loaded");
            _registry.RegisterDiscovered(loadedManifest, "/path2");
            _registry.UpdateState("test.loaded", PluginState.Loaded);

            var enabledManifest = CreateTestManifest("test.enabled");
            _registry.RegisterDiscovered(enabledManifest, "/path3");
            _registry.UpdateState("test.enabled", PluginState.Enabled);

            // Act
            var discovered = _registry.GetPluginsByState(PluginState.Discovered);
            var loaded = _registry.GetPluginsByState(PluginState.Loaded);
            var enabled = _registry.GetPluginsByState(PluginState.Enabled);

            // Assert
            Assert.Single(discovered);
            Assert.Equal("test.discovered", discovered.First().Manifest.Id);

            Assert.Single(loaded);
            Assert.Equal("test.loaded", loaded.First().Manifest.Id);

            Assert.Single(enabled);
            Assert.Equal("test.enabled", enabled.First().Manifest.Id);
        }

        [Fact]
        public void UpdateState_ExistingPlugin_UpdatesState()
        {
            // Arrange
            var manifest = CreateTestManifest("test.update");
            _registry.RegisterDiscovered(manifest, "/path");

            // Act
            var result = _registry.UpdateState("test.update", PluginState.Loaded);

            // Assert
            Assert.True(result);
            var plugin = _registry.GetPlugin("test.update");
            Assert.NotNull(plugin);
            Assert.Equal(PluginState.Loaded, plugin.State);
        }

        [Fact]
        public void UpdateState_NonExistentPlugin_ReturnsFalse()
        {
            // Act
            var result = _registry.UpdateState("does.not.exist", PluginState.Loaded);

            // Assert
            Assert.False(result);
        }

        [Fact]
        public void UpdateState_ToFailed_StoresError()
        {
            // Arrange
            var manifest = CreateTestManifest("test.failed");
            _registry.RegisterDiscovered(manifest, "/path");

            // Act
            _registry.UpdateState("test.failed", PluginState.Failed, "Test error message");

            // Assert
            var plugin = _registry.GetPlugin("test.failed");
            Assert.NotNull(plugin);
            Assert.Equal(PluginState.Failed, plugin.State);
            Assert.Equal("Test error message", plugin.LastError);
        }

        [Fact]
        public void SetSandbox_ExistingPlugin_StoresSandbox()
        {
            // Arrange
            var manifest = CreateTestManifest("test.sandbox");
            _registry.RegisterDiscovered(manifest, "/path");
            var mockSandbox = new Mock<IPluginSandbox>();

            // Act
            var result = _registry.SetSandbox("test.sandbox", mockSandbox.Object);

            // Assert
            Assert.True(result);
            var plugin = _registry.GetPlugin("test.sandbox");
            Assert.NotNull(plugin);
            Assert.Same(mockSandbox.Object, plugin.Sandbox);
        }

        [Fact]
        public void SetSandbox_NonExistentPlugin_ReturnsFalse()
        {
            // Arrange
            var mockSandbox = new Mock<IPluginSandbox>();

            // Act
            var result = _registry.SetSandbox("does.not.exist", mockSandbox.Object);

            // Assert
            Assert.False(result);
        }

        [Fact]
        public void RecordLastActivity_ExistingPlugin_UpdatesTimestamp()
        {
            // Arrange
            var manifest = CreateTestManifest("test.activity");
            _registry.RegisterDiscovered(manifest, "/path");
            var plugin = _registry.GetPlugin("test.activity");
            Assert.NotNull(plugin);
            var originalTimestamp = plugin.LastActivity;

            // Wait a bit to ensure timestamp changes
            System.Threading.Thread.Sleep(10);

            // Act
            _registry.RecordLastActivity("test.activity");

            // Assert
            var updatedPlugin = _registry.GetPlugin("test.activity");
            Assert.NotNull(updatedPlugin);
            Assert.True(updatedPlugin.LastActivity > originalTimestamp);
        }

        [Fact]
        public void GetStatistics_EmptyRegistry_ReturnsZeros()
        {
            // Act
            var stats = _registry.GetStatistics();

            // Assert
            Assert.Equal(0, stats.TotalPlugins);
            Assert.Equal(0, stats.DiscoveredCount);
            Assert.Equal(0, stats.LoadedCount);
            Assert.Equal(0, stats.EnabledCount);
            Assert.Equal(0, stats.DisabledCount);
            Assert.Equal(0, stats.FailedCount);
            Assert.Equal(0, stats.QuarantinedCount);
        }

        [Fact]
        public void GetStatistics_VariousStates_CountsCorrectly()
        {
            // Arrange
            _registry.RegisterDiscovered(CreateTestManifest("test.discovered"), "/path1");
            
            var loaded = CreateTestManifest("test.loaded");
            _registry.RegisterDiscovered(loaded, "/path2");
            _registry.UpdateState("test.loaded", PluginState.Loaded);

            var enabled1 = CreateTestManifest("test.enabled1");
            _registry.RegisterDiscovered(enabled1, "/path3");
            _registry.UpdateState("test.enabled1", PluginState.Enabled);

            var enabled2 = CreateTestManifest("test.enabled2");
            _registry.RegisterDiscovered(enabled2, "/path4");
            _registry.UpdateState("test.enabled2", PluginState.Enabled);

            var disabled = CreateTestManifest("test.disabled");
            _registry.RegisterDiscovered(disabled, "/path5");
            _registry.UpdateState("test.disabled", PluginState.Disabled);

            var failed = CreateTestManifest("test.failed");
            _registry.RegisterDiscovered(failed, "/path6");
            _registry.UpdateState("test.failed", PluginState.Failed);

            var quarantined = CreateTestManifest("test.quarantined");
            _registry.RegisterDiscovered(quarantined, "/path7");
            _registry.UpdateState("test.quarantined", PluginState.Quarantined);

            // Act
            var stats = _registry.GetStatistics();

            // Assert
            Assert.Equal(7, stats.TotalPlugins);
            Assert.Equal(1, stats.DiscoveredCount);
            Assert.Equal(1, stats.LoadedCount);
            Assert.Equal(2, stats.EnabledCount);
            Assert.Equal(1, stats.DisabledCount);
            Assert.Equal(1, stats.FailedCount);
            Assert.Equal(1, stats.QuarantinedCount);
        }

        [Fact]
        public async Task ConcurrentAccess_MultipleThreads_HandlesCorrectly()
        {
            // Arrange
            var tasks = new System.Collections.Generic.List<Task>();
            const int threadCount = 10;
            const int pluginsPerThread = 5;

            // Act
            for (int t = 0; t < threadCount; t++)
            {
                int threadId = t;
                var task = Task.Run(() =>
                {
                    for (int p = 0; p < pluginsPerThread; p++)
                    {
                        var id = $"test.plugin.t{threadId}.p{p}";
                        var manifest = CreateTestManifest(id, $"Plugin {threadId}-{p}");
                        _registry.RegisterDiscovered(manifest, $"/path/{threadId}/{p}");
                    }
                });
                tasks.Add(task);
            }

            await Task.WhenAll(tasks);

            // Assert
            var allPlugins = _registry.GetAllPlugins();
            Assert.Equal(threadCount * pluginsPerThread, allPlugins.Count);
            
            var stats = _registry.GetStatistics();
            Assert.Equal(threadCount * pluginsPerThread, stats.TotalPlugins);
        }

        [Fact]
        public void UpdateState_MultipleTransitions_TracksCorrectly()
        {
            // Arrange
            var manifest = CreateTestManifest("test.transitions");
            _registry.RegisterDiscovered(manifest, "/path");

            // Act & Assert
            var plugin = _registry.GetPlugin("test.transitions");
            Assert.NotNull(plugin);
            Assert.Equal(PluginState.Discovered, plugin.State);

            _registry.UpdateState("test.transitions", PluginState.Loaded);
            plugin = _registry.GetPlugin("test.transitions");
            Assert.NotNull(plugin);
            Assert.Equal(PluginState.Loaded, plugin.State);

            _registry.UpdateState("test.transitions", PluginState.Enabled);
            plugin = _registry.GetPlugin("test.transitions");
            Assert.NotNull(plugin);
            Assert.Equal(PluginState.Enabled, plugin.State);

            _registry.UpdateState("test.transitions", PluginState.Disabled);
            plugin = _registry.GetPlugin("test.transitions");
            Assert.NotNull(plugin);
            Assert.Equal(PluginState.Disabled, plugin.State);
        }

        [Fact]
        public void RegistryEntry_DiscoveredAt_SetOnCreation()
        {
            // Arrange
            var beforeTime = DateTime.UtcNow.AddSeconds(-1);
            var manifest = CreateTestManifest("test.timestamp");

            // Act
            _registry.RegisterDiscovered(manifest, "/path");
            var afterTime = DateTime.UtcNow.AddSeconds(1);

            // Assert
            var plugin = _registry.GetPlugin("test.timestamp");
            Assert.NotNull(plugin);
            Assert.True(plugin.DiscoveredAt >= beforeTime);
            Assert.True(plugin.DiscoveredAt <= afterTime);
        }
    }
}
