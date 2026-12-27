using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;
using Microsoft.Extensions.Logging;
using Moq;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.PluginPlatform.Tests
{
    public class PluginDiscoveryServiceTests : IDisposable
    {
        private readonly string _testPluginDir;
        private readonly Mock<ILogger<PluginDiscoveryService>> _mockLogger;
        private readonly PluginDiscoveryService _service;

        public PluginDiscoveryServiceTests()
        {
            _testPluginDir = Path.Combine(Path.GetTempPath(), $"jarvis_test_plugins_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_testPluginDir);

            _mockLogger = new Mock<ILogger<PluginDiscoveryService>>();
            _service = new PluginDiscoveryService(_mockLogger.Object);
        }

        public void Dispose()
        {
            if (Directory.Exists(_testPluginDir))
            {
                Directory.Delete(_testPluginDir, recursive: true);
            }
        }

        [Fact]
        public async Task DiscoverPluginsAsync_EmptyDirectory_ReturnsEmptyResult()
        {
            // Act
            var result = await _service.DiscoverPluginsAsync(_testPluginDir);

            // Assert
            Assert.NotNull(result);
            Assert.Empty(result.ValidPlugins);
            Assert.Empty(result.InvalidPlugins);
            Assert.Equal(0, result.TotalDiscovered);
        }

        [Fact]
        public async Task DiscoverPluginsAsync_NonExistentDirectory_ReturnsEmptyResult()
        {
            // Arrange
            var nonExistentDir = Path.Combine(_testPluginDir, "does_not_exist");

            // Act
            var result = await _service.DiscoverPluginsAsync(nonExistentDir);

            // Assert
            Assert.NotNull(result);
            Assert.Empty(result.ValidPlugins);
            Assert.Empty(result.InvalidPlugins);
            Assert.Equal(0, result.TotalDiscovered);
        }

        [Fact]
        public async Task DiscoverPluginsAsync_ValidPlugin_ReturnsValidResult()
        {
            // Arrange
            var pluginDir = Path.Combine(_testPluginDir, "TestPlugin");
            Directory.CreateDirectory(pluginDir);

            var manifest = @"{
  ""id"": ""test.plugin"",
  ""name"": ""Test Plugin"",
  ""version"": ""1.0.0"",
  ""description"": ""A test plugin"",
  ""author"": ""Test Author"",
  ""entryAssembly"": ""TestPlugin.dll"",
  ""trustTier"": ""SignedFirstParty"",
  ""minJarvisVersion"": ""0.8.0"",
  ""capabilities"": [],
  ""dependencies"": []
}";
            File.WriteAllText(Path.Combine(pluginDir, "plugin.json"), manifest);

            // Create a dummy DLL file
            File.WriteAllText(Path.Combine(pluginDir, "TestPlugin.dll"), "dummy");

            // Act
            var result = await _service.DiscoverPluginsAsync(_testPluginDir);

            // Assert
            Assert.Equal(1, result.TotalDiscovered);
            Assert.Single(result.ValidPlugins);
            Assert.Empty(result.InvalidPlugins);

            var plugin = result.ValidPlugins.First();
            Assert.NotNull(plugin.Manifest);
            Assert.Equal("test.plugin", plugin.Manifest.Id);
            Assert.Equal("Test Plugin", plugin.Manifest.Name);
            Assert.Equal("1.0.0", plugin.Manifest.Version);
            Assert.False(string.IsNullOrEmpty(plugin.AssemblyPath));
        }

        [Fact]
        public async Task DiscoverPluginsAsync_MissingManifest_ReturnsInvalid()
        {
            // Arrange
            var pluginDir = Path.Combine(_testPluginDir, "InvalidPlugin");
            Directory.CreateDirectory(pluginDir);
            // No manifest file created

            // Act
            var result = await _service.DiscoverPluginsAsync(_testPluginDir);

            // Assert
            Assert.Equal(1, result.TotalDiscovered);
            Assert.Empty(result.ValidPlugins);
            Assert.Single(result.InvalidPlugins);

            var invalid = result.InvalidPlugins.First();
            Assert.Contains("plugin.json", invalid.ValidationError);
        }

        [Fact]
        public async Task DiscoverPluginsAsync_MalformedJson_ReturnsInvalid()
        {
            // Arrange
            var pluginDir = Path.Combine(_testPluginDir, "MalformedPlugin");
            Directory.CreateDirectory(pluginDir);

            var badManifest = @"{ ""id"": ""test"", invalid json";
            File.WriteAllText(Path.Combine(pluginDir, "plugin.json"), badManifest);

            // Act
            var result = await _service.DiscoverPluginsAsync(_testPluginDir);

            // Assert
            Assert.Equal(1, result.TotalDiscovered);
            Assert.Empty(result.ValidPlugins);
            Assert.Single(result.InvalidPlugins);

            var invalid = result.InvalidPlugins.First();
            Assert.NotNull(invalid.ValidationError);
            Assert.Contains("parse", invalid.ValidationError.ToLower());
        }

        [Fact]
        public async Task DiscoverPluginsAsync_MissingRequiredFields_ReturnsInvalid()
        {
            // Arrange
            var pluginDir = Path.Combine(_testPluginDir, "IncompletePlugin");
            Directory.CreateDirectory(pluginDir);

            var incompleteManifest = @"{
  ""name"": ""Test Plugin"",
  ""version"": ""1.0.0""
}";
            File.WriteAllText(Path.Combine(pluginDir, "plugin.json"), incompleteManifest);

            // Act
            var result = await _service.DiscoverPluginsAsync(_testPluginDir);

            // Assert
            Assert.Equal(1, result.TotalDiscovered);
            Assert.Empty(result.ValidPlugins);
            Assert.Single(result.InvalidPlugins);

            var invalid = result.InvalidPlugins.First();
            Assert.NotNull(invalid.ValidationError);
            Assert.Contains("required", invalid.ValidationError.ToLower());
        }

        [Fact]
        public async Task DiscoverPluginsAsync_MissingAssembly_MarkedInResult()
        {
            // Arrange
            var pluginDir = Path.Combine(_testPluginDir, "NoAssemblyPlugin");
            Directory.CreateDirectory(pluginDir);

            var manifest = @"{
  ""id"": ""test.noassembly"",
  ""name"": ""No Assembly Plugin"",
  ""version"": ""1.0.0"",
  ""description"": ""Missing assembly"",
  ""author"": ""Test"",
  ""entryAssembly"": ""Missing.dll"",
  ""trustTier"": ""SignedFirstParty"",
  ""minJarvisVersion"": ""0.8.0"",
  ""capabilities"": [],
  ""dependencies"": []
}";
            File.WriteAllText(Path.Combine(pluginDir, "plugin.json"), manifest);

            // Act
            var result = await _service.DiscoverPluginsAsync(_testPluginDir);

            // Assert
            Assert.Equal(1, result.TotalDiscovered);
            Assert.Single(result.ValidPlugins);
            Assert.Empty(result.InvalidPlugins);

            var plugin = result.ValidPlugins.First();
            Assert.False(string.IsNullOrEmpty(plugin.AssemblyPath));
            // The actual file won't exist in this test, but the path should be set
        }

        [Fact]
        public async Task DiscoverPluginsAsync_MultiplePlugins_ReturnsAll()
        {
            // Arrange
            for (int i = 1; i <= 3; i++)
            {
                var pluginDir = Path.Combine(_testPluginDir, $"Plugin{i}");
                Directory.CreateDirectory(pluginDir);

                var manifest = $@"{{
  ""id"": ""test.plugin{i}"",
  ""name"": ""Test Plugin {i}"",
  ""version"": ""1.0.0"",
  ""description"": ""Test plugin {i}"",
  ""author"": ""Test"",
  ""entryAssembly"": ""Plugin{i}.dll"",
  ""trustTier"": ""SignedFirstParty"",
  ""minJarvisVersion"": ""0.8.0"",
  ""capabilities"": [],
  ""dependencies"": []
}}";
                File.WriteAllText(Path.Combine(pluginDir, "plugin.json"), manifest);
                File.WriteAllText(Path.Combine(pluginDir, $"Plugin{i}.dll"), "dummy");
            }

            // Act
            var result = await _service.DiscoverPluginsAsync(_testPluginDir);

            // Assert
            Assert.Equal(3, result.TotalDiscovered);
            Assert.Equal(3, result.ValidPlugins.Count);
            Assert.Empty(result.InvalidPlugins);
        }

        [Fact]
        public async Task DiscoverPluginsAsync_MixedValidInvalid_SeparatesCorrectly()
        {
            // Arrange
            // Valid plugin 1
            var valid1 = Path.Combine(_testPluginDir, "ValidPlugin1");
            Directory.CreateDirectory(valid1);
            var manifest1 = @"{
  ""id"": ""test.valid1"",
  ""name"": ""Valid 1"",
  ""version"": ""1.0.0"",
  ""description"": ""Valid"",
  ""author"": ""Test"",
  ""entryAssembly"": ""Valid1.dll"",
  ""trustTier"": ""SignedFirstParty"",
  ""minJarvisVersion"": ""0.8.0"",
  ""capabilities"": [],
  ""dependencies"": []
}";
            File.WriteAllText(Path.Combine(valid1, "plugin.json"), manifest1);
            File.WriteAllText(Path.Combine(valid1, "Valid1.dll"), "dummy");

            // Invalid plugin (missing manifest)
            var invalid1 = Path.Combine(_testPluginDir, "InvalidPlugin1");
            Directory.CreateDirectory(invalid1);

            // Valid plugin 2
            var valid2 = Path.Combine(_testPluginDir, "ValidPlugin2");
            Directory.CreateDirectory(valid2);
            var manifest2 = @"{
  ""id"": ""test.valid2"",
  ""name"": ""Valid 2"",
  ""version"": ""1.0.0"",
  ""description"": ""Valid"",
  ""author"": ""Test"",
  ""entryAssembly"": ""Valid2.dll"",
  ""trustTier"": ""SignedFirstParty"",
  ""minJarvisVersion"": ""0.8.0"",
  ""capabilities"": [],
  ""dependencies"": []
}";
            File.WriteAllText(Path.Combine(valid2, "plugin.json"), manifest2);
            File.WriteAllText(Path.Combine(valid2, "Valid2.dll"), "dummy");

            // Invalid plugin (malformed JSON)
            var invalid2 = Path.Combine(_testPluginDir, "InvalidPlugin2");
            Directory.CreateDirectory(invalid2);
            File.WriteAllText(Path.Combine(invalid2, "plugin.json"), "{ bad json");

            // Act
            var result = await _service.DiscoverPluginsAsync(_testPluginDir);

            // Assert
            Assert.Equal(4, result.TotalDiscovered);
            Assert.Equal(2, result.ValidPlugins.Count);
            Assert.Equal(2, result.InvalidPlugins.Count);
        }

        [Fact]
        public async Task DiscoverPluginsAsync_DuplicateIds_ReturnsInvalidForDuplicates()
        {
            // Arrange
            for (int i = 1; i <= 2; i++)
            {
                var pluginDir = Path.Combine(_testPluginDir, $"DuplicatePlugin{i}");
                Directory.CreateDirectory(pluginDir);

                var manifest = @"{
  ""id"": ""test.duplicate"",
  ""name"": ""Duplicate Plugin"",
  ""version"": ""1.0.0"",
  ""description"": ""Duplicate ID"",
  ""author"": ""Test"",
  ""entryAssembly"": ""Duplicate.dll"",
  ""trustTier"": ""SignedFirstParty"",
  ""minJarvisVersion"": ""0.8.0"",
  ""capabilities"": [],
  ""dependencies"": []
}";
                File.WriteAllText(Path.Combine(pluginDir, "plugin.json"), manifest);
                File.WriteAllText(Path.Combine(pluginDir, "Duplicate.dll"), "dummy");
            }

            // Act
            var result = await _service.DiscoverPluginsAsync(_testPluginDir);

            // Assert
            Assert.Equal(2, result.TotalDiscovered);
            Assert.Single(result.ValidPlugins); // First one is valid
            Assert.Single(result.InvalidPlugins); // Second one is invalid (duplicate)

            var invalid = result.InvalidPlugins.First();
            Assert.NotNull(invalid.ValidationError);
            Assert.Contains("duplicate", invalid.ValidationError.ToLower());
        }

        [Fact]
        public void ValidateManifest_AllRequiredFields_ReturnsValid()
        {
            // Arrange
            var manifest = new PluginManifest
            {
                Id = "test.plugin",
                Name = "Test Plugin",
                Version = "1.0.0",
                Description = "A test plugin",
                Author = "Test Author",
                EntryAssembly = "Test.dll",
                TrustTier = nameof(PluginTrustTier.SignedFirstParty),
                MinJarvisVersion = "0.8.0",
                Capabilities = new string[0],
                Dependencies = new string[0]
            };

            // Act
            var (isValid, error) = _service.ValidateManifest(manifest);

            // Assert
            Assert.True(isValid);
            Assert.Null(error);
        }

        [Theory]
        [InlineData(null, "name", "1.0.0")]
        [InlineData("", "name", "1.0.0")]
        [InlineData("test.id", null, "1.0.0")]
        [InlineData("test.id", "", "1.0.0")]
        [InlineData("test.id", "name", null)]
        [InlineData("test.id", "name", "")]
        public void ValidateManifest_MissingRequiredFields_ReturnsInvalid(string? id, string? name, string? version)
        {
            // Arrange
            var manifest = new PluginManifest
            {
                Id = id,
                Name = name,
                Version = version,
                Description = "Test",
                Author = "Test",
                EntryAssembly = "Test.dll",
                TrustTier = nameof(PluginTrustTier.SignedFirstParty),
                MinJarvisVersion = "0.8.0",
                Capabilities = new string[0],
                Dependencies = new string[0]
            };

            // Act
            var (isValid, error) = _service.ValidateManifest(manifest);

            // Assert
            Assert.False(isValid);
            Assert.NotNull(error);
        }

        [Fact]
        public void ValidateManifest_InvalidVersion_ReturnsInvalid()
        {
            // Arrange
            var manifest = new PluginManifest
            {
                Id = "test.plugin",
                Name = "Test Plugin",
                Version = "not.a.version",
                Description = "Test",
                Author = "Test",
                EntryAssembly = "Test.dll",
                TrustTier = nameof(PluginTrustTier.SignedFirstParty),
                MinJarvisVersion = "0.8.0",
                Capabilities = new string[0],
                Dependencies = new string[0]
            };

            // Act
            var (isValid, error) = _service.ValidateManifest(manifest);

            // Assert
            Assert.False(isValid);
            Assert.NotNull(error);
            Assert.Contains("version", error.ToLower());
        }

        [Fact]
        public void ValidateManifest_UntrustedTier_ReturnsInvalid()
        {
            // Arrange
            var manifest = new PluginManifest
            {
                Id = "test.plugin",
                Name = "Test Plugin",
                Version = "1.0.0",
                Description = "Test",
                Author = "Test",
                EntryAssembly = "Test.dll",
                TrustTier = "InvalidTrustTier999", // Invalid tier
                MinJarvisVersion = "0.8.0",
                Capabilities = new string[0],
                Dependencies = new string[0]
            };

            // Act
            var (isValid, error) = _service.ValidateManifest(manifest);

            // Assert
            Assert.False(isValid);
            Assert.NotNull(error);
            Assert.Contains("trust", error.ToLower());
        }
    }
}
