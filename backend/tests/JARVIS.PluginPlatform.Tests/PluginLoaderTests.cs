using JARVIS.Infrastructure.Updates;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Xunit;
using Microsoft.Extensions.Logging;
using Moq;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.PluginPlatform.Tests
{
    public class PluginLoaderTests : IDisposable
    {
        private readonly string _testPluginDir;
        private readonly Mock<ILogger<PluginLoader>> _mockLogger;
        private readonly Mock<IPluginRegistry> _mockRegistry;
        private readonly PluginLoader _loader;

        public PluginLoaderTests()
        {
            _testPluginDir = Path.Combine(Path.GetTempPath(), $"jarvis_test_loader_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_testPluginDir);

            _mockLogger = new Mock<ILogger<PluginLoader>>();
            _mockRegistry = new Mock<IPluginRegistry>();
            _loader = new PluginLoader(_mockRegistry.Object, _mockLogger.Object, new WindowsAuthenticodeVerifier());
        }

        public void Dispose()
        {
            if (Directory.Exists(_testPluginDir))
            {
                try
                {
                    Directory.Delete(_testPluginDir, recursive: true);
                }
                catch
                {
                    // Ignore cleanup errors
                }
            }
        }

        private PluginManifest CreateTestManifest(string id, string assemblyName = "TestPlugin.dll", string trustTier = "SignedFirstParty")
        {
            return new PluginManifest
            {
                Id = id,
                PluginId = id,  // Set both for compatibility
                Name = "Test Plugin",
                Version = "1.0.0",
                Description = "A test plugin",
                Author = "Test Author",
                EntryAssembly = assemblyName,
                TrustTier = trustTier,
                MinJarvisVersion = "0.8.0",
                Capabilities = new string[0],
                Dependencies = new string[0]
            };
        }

        [Theory]
        [InlineData("SignedFirstParty")]
        [InlineData("BuiltInTrusted")]
        [InlineData("Developer")]
        public async Task DiscoveredUnsignedBinaryCannotLoadRegardlessOfManifest(string tier)
        {
            const string pluginId = "test.untrusted";
            var manifest = CreateTestManifest(pluginId, trustTier: tier);
            var assemblyPath = Path.Combine(_testPluginDir, "TestPlugin.dll");
            File.Copy(typeof(PluginLoaderTests).Assembly.Location, assemblyPath);
            _mockRegistry.Setup(r => r.GetPlugin(pluginId)).Returns(new PluginRegistryEntry
            {
                Manifest = manifest, PluginPath = _testPluginDir, AssemblyPath = assemblyPath, State = PluginState.Discovered
            });

            var result = await _loader.LoadPluginAsync(pluginId);

            Assert.False(result.Success);
            Assert.Equal(PluginLoadFailureReason.Untrusted, result.FailureReason);
            _mockRegistry.Verify(r => r.SetSandbox(It.IsAny<string>(), It.IsAny<IPluginSandbox>()), Times.Never);
        }

        [Fact]
        public async Task LoadPluginAsync_NonExistentPlugin_ReturnsFalse()
        {
            // Arrange
            _mockRegistry.Setup(r => r.GetPlugin("does.not.exist"))
                .Returns((PluginRegistryEntry?)null);

            // Act
            var result = await _loader.LoadPluginAsync("does.not.exist");

            // Assert
            Assert.False(result.Success);
        }

        [Fact]
        public async Task LoadPluginAsync_MissingAssembly_ReturnsFalse()
        {
            // Arrange
            var manifest = CreateTestManifest("test.missing.assembly", "Missing.dll");
            var pluginPath = Path.Combine(_testPluginDir, "MissingPlugin");
            Directory.CreateDirectory(pluginPath);

            var entry = new PluginRegistryEntry
            {
                Manifest = manifest,
                PluginPath = pluginPath,
                State = PluginState.Discovered
            };

            _mockRegistry.Setup(r => r.GetPlugin("test.missing.assembly"))
                .Returns(entry);

            // Act
            var result = await _loader.LoadPluginAsync("test.missing.assembly");

            // Assert
            Assert.False(result.Success);
            _mockRegistry.Verify(r => r.UpdateState("test.missing.assembly", PluginState.Failed, 
                It.IsAny<string>()), Times.Once);
        }

        [Fact]
        public async Task LoadPluginAsync_AlreadyLoaded_ReturnsTrue()
        {
            // Arrange
            var manifest = CreateTestManifest("test.already.loaded");
            var entry = new PluginRegistryEntry
            {
                Manifest = manifest,
                PluginPath = _testPluginDir,
                State = PluginState.Loaded,
                Sandbox = Mock.Of<IPluginSandbox>()
            };

            _mockRegistry.Setup(r => r.GetPlugin("test.already.loaded"))
                .Returns(entry);

            // Act
            var result = await _loader.LoadPluginAsync("test.already.loaded");

            // Assert
            Assert.True(result.Success);
            // Should not attempt to load again
            _mockRegistry.Verify(r => r.SetSandbox(It.IsAny<string>(), It.IsAny<IPluginSandbox>()), 
                Times.Never);
        }

        [Fact]
        public async Task LoadPluginAsync_QuarantinedPlugin_ReturnsFalse()
        {
            // Arrange
            var manifest = CreateTestManifest("test.quarantined");
            var entry = new PluginRegistryEntry
            {
                Manifest = manifest,
                PluginPath = _testPluginDir,
                State = PluginState.Quarantined
            };

            _mockRegistry.Setup(r => r.GetPlugin("test.quarantined"))
                .Returns(entry);

            // Act
            var result = await _loader.LoadPluginAsync("test.quarantined");

            // Assert
            Assert.False(result.Success);
        }

        [Fact]
        public void UnloadPlugin_NonExistentPlugin_ReturnsFalse()
        {
            // Arrange
            _mockRegistry.Setup(r => r.GetPlugin("does.not.exist"))
                .Returns((PluginRegistryEntry?)null);

            // Act
            var result = _loader.UnloadPlugin("does.not.exist");

            // Assert
            Assert.False(result);
        }

        [Fact]
        public void UnloadPlugin_NotLoadedPlugin_ReturnsFalse()
        {
            // Arrange
            var manifest = CreateTestManifest("test.not.loaded");
            var entry = new PluginRegistryEntry
            {
                Manifest = manifest,
                PluginPath = _testPluginDir,
                State = PluginState.Discovered,
                Sandbox = null
            };

            _mockRegistry.Setup(r => r.GetPlugin("test.not.loaded"))
                .Returns(entry);

            // Act
            var result = _loader.UnloadPlugin("test.not.loaded");

            // Assert
            Assert.False(result);
        }

        [Fact]
        public void UnloadPlugin_LoadedPlugin_Succeeds()
        {
            // Arrange
            var mockSandbox = new Mock<IPluginSandbox>();
            var manifest = CreateTestManifest("test.loaded");
            var entry = new PluginRegistryEntry
            {
                Manifest = manifest,
                PluginPath = _testPluginDir,
                State = PluginState.Loaded,
                Sandbox = mockSandbox.Object
            };

            _mockRegistry.Setup(r => r.GetPlugin("test.loaded"))
                .Returns(entry);

            // Act
            var result = _loader.UnloadPlugin("test.loaded");

            // Assert
            Assert.True(result);
            mockSandbox.Verify(s => s.Unload(), Times.Once);
            _mockRegistry.Verify(r => r.SetSandbox("test.loaded", null), Times.Once);
            _mockRegistry.Verify(r => r.UpdateState("test.loaded", PluginState.Discovered, null), 
                Times.Once);
        }

        [Fact]
        public void IsPluginLoaded_NonExistentPlugin_ReturnsFalse()
        {
            // Arrange
            _mockRegistry.Setup(r => r.GetPlugin("does.not.exist"))
                .Returns((PluginRegistryEntry?)null);

            // Act
            var result = _loader.IsPluginLoaded("does.not.exist");

            // Assert
            Assert.False(result);
        }

        [Fact]
        public void IsPluginLoaded_DiscoveredPlugin_ReturnsFalse()
        {
            // Arrange
            var manifest = CreateTestManifest("test.discovered");
            var entry = new PluginRegistryEntry
            {
                Manifest = manifest,
                PluginPath = _testPluginDir,
                State = PluginState.Discovered,
                Sandbox = null
            };

            _mockRegistry.Setup(r => r.GetPlugin("test.discovered"))
                .Returns(entry);

            // Act
            var result = _loader.IsPluginLoaded("test.discovered");

            // Assert
            Assert.False(result);
        }

        [Fact]
        public void IsPluginLoaded_LoadedPlugin_ReturnsTrue()
        {
            // Arrange
            var manifest = CreateTestManifest("test.loaded");
            var entry = new PluginRegistryEntry
            {
                Manifest = manifest,
                PluginPath = _testPluginDir,
                State = PluginState.Loaded,
                Sandbox = Mock.Of<IPluginSandbox>()
            };

            _mockRegistry.Setup(r => r.GetPlugin("test.loaded"))
                .Returns(entry);

            // Act
            var result = _loader.IsPluginLoaded("test.loaded");

            // Assert
            Assert.True(result);
        }

        [Fact]
        public void GetLoadedPlugins_NoPlugins_ReturnsEmpty()
        {
            // Arrange
            _mockRegistry.Setup(r => r.GetAllPlugins())
                .Returns(new System.Collections.Generic.List<PluginRegistryEntry>());

            // Act
            var result = _loader.GetLoadedPlugins();

            // Assert
            Assert.Empty(result);
        }

        [Fact]
        public void GetLoadedPlugins_MixedStates_ReturnsOnlyLoaded()
        {
            // Arrange
            var plugins = new System.Collections.Generic.List<PluginRegistryEntry>
            {
                new PluginRegistryEntry
                {
                    Manifest = CreateTestManifest("test.discovered"),
                    State = PluginState.Discovered,
                    Sandbox = null
                },
                new PluginRegistryEntry
                {
                    PluginId = "test.loaded1",
                    Manifest = CreateTestManifest("test.loaded1"),
                    State = PluginState.Loaded,
                    Sandbox = Mock.Of<IPluginSandbox>()
                },
                new PluginRegistryEntry
                {
                    PluginId = "test.enabled",
                    Manifest = CreateTestManifest("test.enabled"),
                    State = PluginState.Enabled,
                    Sandbox = Mock.Of<IPluginSandbox>()
                },
                new PluginRegistryEntry
                {
                    PluginId = "test.loaded2",
                    Manifest = CreateTestManifest("test.loaded2"),
                    State = PluginState.Loaded,
                    Sandbox = Mock.Of<IPluginSandbox>()
                },
                new PluginRegistryEntry
                {
                    PluginId = "test.failed",
                    Manifest = CreateTestManifest("test.failed"),
                    State = PluginState.Failed,
                    Sandbox = null
                }
            };

            _mockRegistry.Setup(r => r.GetAllPlugins())
                .Returns(plugins);

            // Act
            var result = _loader.GetLoadedPlugins();

            // Assert
            Assert.Equal(3, result.Count); // Loaded and Enabled states
            Assert.Contains(result, id => id == "test.loaded1");
            Assert.Contains(result, id => id == "test.loaded2");
            Assert.Contains(result, id => id == "test.enabled");
        }

        [Fact]
        public async Task LoadAllDiscoveredAsync_NoPlugins_ReturnsZero()
        {
            // Arrange
            _mockRegistry.Setup(r => r.GetPluginsByState(PluginState.Discovered))
                .Returns(new System.Collections.Generic.List<PluginRegistryEntry>());

            // Act
            var (loaded, failed) = await _loader.LoadAllDiscoveredAsync();

            // Assert
            Assert.Equal(0, loaded);
            Assert.Equal(0, failed);
        }

        [Fact]
        public void ValidateAssembly_NullPath_ThrowsException()
        {
            // Act & Assert
            Assert.Throws<ArgumentNullException>(() => _loader.ValidateAssembly(null));
        }

        [Fact]
        public void ValidateAssembly_NonExistentFile_ReturnsFalse()
        {
            // Arrange
            var nonExistentPath = Path.Combine(_testPluginDir, "DoesNotExist.dll");

            // Act
            var (isValid, error) = _loader.ValidateAssembly(nonExistentPath);

            // Assert
            Assert.False(isValid);
            Assert.NotNull(error);
            Assert.Contains("not found", error.ToLower());
        }

        [Fact]
        public void ValidateAssembly_InvalidFileExtension_ReturnsFalse()
        {
            // Arrange
            var txtFile = Path.Combine(_testPluginDir, "NotAnAssembly.txt");
            File.WriteAllText(txtFile, "This is not a DLL");

            // Act
            var (isValid, error) = _loader.ValidateAssembly(txtFile);

            // Assert
            Assert.False(isValid);
            Assert.NotNull(error);
            Assert.Contains("extension", error.ToLower());
        }

        [Fact]
        public void ValidateAssembly_EmptyFile_ReturnsFalse()
        {
            // Arrange
            var emptyDll = Path.Combine(_testPluginDir, "Empty.dll");
            File.WriteAllText(emptyDll, "");

            // Act
            var (isValid, error) = _loader.ValidateAssembly(emptyDll);

            // Assert
            Assert.False(isValid);
            Assert.NotNull(error);
            Assert.Contains("empty", error.ToLower());
        }

        [Fact]
        public void ValidateAssembly_InvalidPEFormat_ReturnsFalse()
        {
            // Arrange
            var invalidDll = Path.Combine(_testPluginDir, "Invalid.dll");
            File.WriteAllText(invalidDll, "This is not a valid PE file");

            // Act
            var (isValid, error) = _loader.ValidateAssembly(invalidDll);

            // Assert
            Assert.False(isValid);
            Assert.NotNull(error);
        }

        [Fact]
        public void ValidateAssembly_ValidAssembly_ReturnsTrue()
        {
            // Arrange
            // Use a real assembly from the current app domain
            var validAssembly = Assembly.GetExecutingAssembly().Location;

            // Act
            var (isValid, error) = _loader.ValidateAssembly(validAssembly);

            // Assert
            Assert.True(isValid);
            Assert.Null(error);
        }

        [Fact]
        public async Task LoadPluginAsync_ValidationFailure_UpdatesRegistryCorrectly()
        {
            // Arrange
            var manifest = CreateTestManifest("test.invalid.assembly", "Invalid.dll");
            var pluginPath = Path.Combine(_testPluginDir, "InvalidPlugin");
            Directory.CreateDirectory(pluginPath);

            // Create an invalid DLL file
            var invalidDll = Path.Combine(pluginPath, "Invalid.dll");
            File.WriteAllText(invalidDll, "Not a valid assembly");

            var entry = new PluginRegistryEntry
            {
                Manifest = manifest,
                PluginPath = pluginPath,
                State = PluginState.Discovered
            };

            _mockRegistry.Setup(r => r.GetPlugin("test.invalid.assembly"))
                .Returns(entry);

            // Treat the file as trusted so this test reaches assembly-format validation.
            var verifier = new Mock<IAuthenticodeVerifier>();
            verifier.Setup(v => v.Verify(invalidDll, "fixture"))
                .Returns(new AuthenticodeVerdict(true, "Trusted test fixture", "fixture"));
            var loader = new PluginLoader(_mockRegistry.Object, _mockLogger.Object, verifier.Object, "fixture");
            var result = await loader.LoadPluginAsync("test.invalid.assembly");

            // Assert
            Assert.False(result.Success);
            _mockRegistry.Verify(r => r.UpdateState("test.invalid.assembly", PluginState.Failed, 
                It.Is<string>(s => s.Contains("valid"))), Times.Once);
        }
    }
}
