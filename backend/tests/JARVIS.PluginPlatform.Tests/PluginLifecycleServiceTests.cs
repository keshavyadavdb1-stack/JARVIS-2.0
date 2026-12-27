using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.Infrastructure.Updates;
using JARVIS.PluginPlatform;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.PluginPlatform.Tests;

public sealed class PluginLifecycleServiceTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jarvis-plug-{Guid.NewGuid():N}.db");
    private JarvisDatabase _db = null!;
    private readonly RecordingBus _bus = new();

    public async Task InitializeAsync()
    {
        _db = new JarvisDatabase(_dbPath, NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        _db.Dispose();
        try { File.Delete(_dbPath); } catch { /* ignore */ }
        return Task.CompletedTask;
    }

    private PluginLifecycleService Svc(IAuthenticodeVerifier? verifier = null) =>
        new(_db, _bus, NullLogger<PluginLifecycleService>.Instance, verifier ?? new FakeAuthenticodeVerifier());

    [Fact]
    public async Task BuiltInClaimDoesNotAuthorizeAnExternalBinary()
    {
        var svc = Svc();
        var result = await svc.InstallAsync(new PluginPackage
        {
            PluginId = "external.claimed-builtin",
            Version = "1.0.0",
            DeclaredTrustTier = PluginTrustTier.BuiltInTrusted,
            ManifestJson = """
                {
                    "PluginId": "external.claimed-builtin",
                    "Version": "1.0.0",
                    "TrustTier": "BuiltInTrusted",
                    "Capabilities": [],
                    "Permissions": [],
                    "Description": "Trust gate test",
                    "Author": "JARVIS QA"
                }
                """,
            AuthenticodeSignature = "",
            BinaryPath = typeof(PluginLifecycleServiceTests).Assembly.Location
        });

        Assert.Equal(PluginLifecycleFailureReason.SignatureInvalid, result.FailureReason);
        Assert.Null(svc.GetPluginHealth("external.claimed-builtin"));
    }

    [Fact]
    public async Task DormantTier_IsRejectedNotDowngraded()
    {
        var svc = Svc();
        var result = await svc.InstallAsync(new PluginPackage
        {
            PluginId = "community.foo",
            Version = "1.0.0",
            DeclaredTrustTier = PluginTrustTier.Community,
            ManifestJson = "{}",
            AuthenticodeSignature = "sig"
        });

        Assert.False(result.Succeeded);
        Assert.Equal(PluginLifecycleFailureReason.DormantTrustTierDeclared, result.FailureReason);
        Assert.Null(svc.GetPluginHealth("community.foo"));
    }

    [Fact]
    public async Task SignedFirstParty_WithoutSignature_Rejected()
    {
        var svc = Svc();
        var result = await svc.InstallAsync(new PluginPackage
        {
            PluginId = "jarvis.notes",
            Version = "1.0.0",
            DeclaredTrustTier = PluginTrustTier.SignedFirstParty,
            ManifestJson = """
                {
                    "PluginId": "jarvis.notes",
                    "Version": "1.0.0",
                    "TrustTier": "SignedFirstParty",
                    "Capabilities": [],
                    "Permissions": [],
                    "Description": "Test",
                    "Author": "JARVIS"
                }
                """,
            AuthenticodeSignature = ""
        });

        Assert.False(result.Succeeded);
        Assert.Equal(PluginLifecycleFailureReason.SignatureInvalid, result.FailureReason);
    }

    [Fact]
    public async Task BuiltInTrusted_InstallsAndIsHealthy()
    {
        var svc = Svc();
        var result = await svc.InstallAsync(new PluginPackage
        {
            PluginId = "jarvis.builtin",
            Version = "1.0.0",
            DeclaredTrustTier = PluginTrustTier.BuiltInTrusted,
            ManifestJson = """
                {
                    "PluginId": "jarvis.builtin",
                    "Name": "JARVIS Builtin",
                    "Version": "1.0.0",
                    "TrustTier": "BuiltInTrusted",
                    "Capabilities": [],
                    "Permissions": [],
                    "Description": "Test",
                    "Author": "JARVIS"
                }
                """,
            AuthenticodeSignature = ""
        });

        Assert.True(result.Succeeded);
        Assert.Equal(PluginStatus.Healthy, svc.GetPluginHealth("jarvis.builtin")!.Status);
    }

    [Fact]
    public async Task ThreeFaults_Quarantine_AndEnableRefusesToSelfClear()
    {
        var svc = Svc();
        await svc.InstallAsync(new PluginPackage
        {
            PluginId = "jarvis.builtin",
            Version = "1.0.0",
            DeclaredTrustTier = PluginTrustTier.BuiltInTrusted,
            ManifestJson = """
                {
                    "PluginId": "jarvis.builtin",
                    "Version": "1.0.0",
                    "TrustTier": "BuiltInTrusted",
                    "Capabilities": [],
                    "Permissions": [],
                    "Description": "Test",
                    "Author": "JARVIS"
                }
                """,
            AuthenticodeSignature = ""
        });

        await svc.RecordFaultAsync("jarvis.builtin", "crash");
        await svc.RecordFaultAsync("jarvis.builtin", "crash");
        await svc.RecordFaultAsync("jarvis.builtin", "crash");

        Assert.Equal(PluginStatus.Quarantined, svc.GetPluginHealth("jarvis.builtin")!.Status);
        Assert.Contains(_bus.Published, e => e is PluginQuarantined);

        var enable = await svc.EnableAsync("jarvis.builtin");
        Assert.False(enable.Succeeded);
        Assert.Equal(PluginStatus.Quarantined, svc.GetPluginHealth("jarvis.builtin")!.Status);
    }

    private sealed class RecordingBus : IEventBus
    {
        public List<JarvisEventBase> Published { get; } = [];
        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase => Published.Add(evt);
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase => new D();
        private sealed class D : IDisposable { public void Dispose() { } }
    }

    private sealed class FakeAuthenticodeVerifier : IAuthenticodeVerifier
    {
        public AuthenticodeVerdict ReturnValue { get; set; } = 
            new AuthenticodeVerdict(true, "Fake verification OK", "FAKETHUMBPRINT123");

        public AuthenticodeVerdict Verify(string filePath, string expectedThumbprint)
        {
            return ReturnValue;
        }
    }

    [Fact]
    public async Task Install_BuiltInTrusted_NoSignatureRequired_Succeeds()
    {
        var svc = Svc();
        var result = await svc.InstallAsync(new PluginPackage
        {
            PluginId = "jarvis.builtin.test",
            Version = "1.0.0",
            DeclaredTrustTier = PluginTrustTier.BuiltInTrusted,
            ManifestJson = """
                {
                    "PluginId": "jarvis.builtin.test",
                    "Version": "1.0.0",
                    "TrustTier": "BuiltInTrusted",
                    "Capabilities": [],
                    "Permissions": [],
                    "Description": "Test built-in plugin",
                    "Author": "JARVIS"
                }
                """,
            AuthenticodeSignature = "",
            BinaryPath = null
        });

        Assert.True(result.Succeeded);
        Assert.Equal(PluginStatus.Healthy, svc.GetPluginHealth("jarvis.builtin.test")!.Status);
    }

    [Fact]
    public async Task Install_SignedFirstParty_EmptySignature_Fails()
    {
        var svc = Svc();
        var result = await svc.InstallAsync(new PluginPackage
        {
            PluginId = "jarvis.signed.empty",
            Version = "1.0.0",
            DeclaredTrustTier = PluginTrustTier.SignedFirstParty,
            ManifestJson = """
                {
                    "PluginId": "jarvis.signed.empty",
                    "Version": "1.0.0",
                    "TrustTier": "SignedFirstParty",
                    "Capabilities": [],
                    "Permissions": [],
                    "Description": "Test",
                    "Author": "JARVIS"
                }
                """,
            AuthenticodeSignature = "",
            BinaryPath = "test.dll"
        });

        Assert.False(result.Succeeded);
        Assert.Equal(PluginLifecycleFailureReason.SignatureInvalid, result.FailureReason);
    }

    [Fact]
    public async Task Install_SignedFirstParty_VerifierReturnsInvalid_Fails()
    {
        var fakeVerifier = new FakeAuthenticodeVerifier
        {
            ReturnValue = new AuthenticodeVerdict(false, "Signature verification failed", "BadThumbprint")
        };
        var svc = Svc(fakeVerifier);

        var result = await svc.InstallAsync(new PluginPackage
        {
            PluginId = "jarvis.signed.invalid",
            Version = "1.0.0",
            DeclaredTrustTier = PluginTrustTier.SignedFirstParty,
            ManifestJson = """
                {
                    "PluginId": "jarvis.signed.invalid",
                    "Version": "1.0.0",
                    "TrustTier": "SignedFirstParty",
                    "Capabilities": [],
                    "Permissions": [],
                    "Description": "Test",
                    "Author": "JARVIS"
                }
                """,
            AuthenticodeSignature = "sig-data",
            BinaryPath = typeof(PluginLifecycleServiceTests).Assembly.Location
        });

        Assert.False(result.Succeeded);
        Assert.Equal(PluginLifecycleFailureReason.SignatureInvalid, result.FailureReason);
        Assert.Contains(_bus.Published, e => e is PluginSignatureVerificationFailed);
    }

    [Fact]
    public async Task Install_SignedFirstParty_ValidSignature_Succeeds()
    {
        var fakeVerifier = new FakeAuthenticodeVerifier
        {
            ReturnValue = new AuthenticodeVerdict(true, "WinVerifyTrust + thumbprint OK", "ValidThumbprint123")
        };
        var svc = Svc(fakeVerifier);

        var result = await svc.InstallAsync(new PluginPackage
        {
            PluginId = "jarvis.signed.valid",
            Version = "1.0.0",
            DeclaredTrustTier = PluginTrustTier.SignedFirstParty,
            ManifestJson = """
                {
                    "PluginId": "jarvis.signed.valid",
                    "Version": "1.0.0",
                    "TrustTier": "SignedFirstParty",
                    "Capabilities": [],
                    "Permissions": [],
                    "Description": "Test",
                    "Author": "JARVIS"
                }
                """,
            AuthenticodeSignature = "sig-data",
            BinaryPath = typeof(PluginLifecycleService).Assembly.Location
        });

        Assert.True(result.Succeeded);
        Assert.Equal(PluginStatus.Healthy, svc.GetPluginHealth("jarvis.signed.valid")!.Status);
    }

    [Fact]
    public async Task Install_SignedBinaryThatCannotLoad_IsNotInstalled()
    {
        var svc = Svc(new FakeAuthenticodeVerifier());

        var result = await svc.InstallAsync(new PluginPackage
        {
            PluginId = "jarvis.signed.broken",
            Version = "1.0.0",
            DeclaredTrustTier = PluginTrustTier.SignedFirstParty,
            ManifestJson = """
                {
                    "PluginId": "jarvis.signed.broken",
                    "Version": "1.0.0",
                    "TrustTier": "SignedFirstParty",
                    "Capabilities": [],
                    "Permissions": [],
                    "Description": "Test",
                    "Author": "JARVIS"
                }
                """,
            AuthenticodeSignature = "sig-data",
            BinaryPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.dll")
        });

        Assert.False(result.Succeeded);
        Assert.Equal(PluginLifecycleFailureReason.InstallationFailed, result.FailureReason);
        Assert.Null(svc.GetPluginHealth("jarvis.signed.broken"));
        var rows = await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM plugins WHERE id='jarvis.signed.broken'";
            return Convert.ToInt32(await cmd.ExecuteScalarAsync());
        });
        Assert.Equal(0, rows);
    }

    [Fact]
    public async Task Install_InvalidManifestJson_Fails()
    {
        var svc = Svc();
        var result = await svc.InstallAsync(new PluginPackage
        {
            PluginId = "jarvis.bad.json",
            Version = "1.0.0",
            DeclaredTrustTier = PluginTrustTier.BuiltInTrusted,
            ManifestJson = "{invalid json syntax",
            AuthenticodeSignature = "",
            BinaryPath = null
        });

        Assert.False(result.Succeeded);
        Assert.Equal(PluginLifecycleFailureReason.ManifestSchemaInvalid, result.FailureReason);
    }

    [Fact]
    public async Task Install_MissingManifestFields_Fails()
    {
        var svc = Svc();
        var result = await svc.InstallAsync(new PluginPackage
        {
            PluginId = "jarvis.missing.fields",
            Version = "1.0.0",
            DeclaredTrustTier = PluginTrustTier.BuiltInTrusted,
            ManifestJson = """
                {
                    "PluginId": "jarvis.missing.fields"
                }
                """,
            AuthenticodeSignature = "",
            BinaryPath = null
        });

        Assert.False(result.Succeeded);
        Assert.Equal(PluginLifecycleFailureReason.ManifestSchemaInvalid, result.FailureReason);
        Assert.Contains("Version is required", result.FailureDetail!);
    }

    [Fact]
    public async Task Install_ValidManifestAndSignature_StoresMetadata()
    {
        var fakeVerifier = new FakeAuthenticodeVerifier
        {
            ReturnValue = new AuthenticodeVerdict(true, "WinVerifyTrust + thumbprint OK", "StoredThumbprint123")
        };
        var svc = Svc(fakeVerifier);

        var result = await svc.InstallAsync(new PluginPackage
        {
            PluginId = "jarvis.with.metadata",
            Version = "1.0.0",
            DeclaredTrustTier = PluginTrustTier.SignedFirstParty,
            ManifestJson = """
                {
                    "PluginId": "jarvis.with.metadata",
                    "Version": "1.0.0",
                    "TrustTier": "SignedFirstParty",
                    "Capabilities": ["file.read"],
                    "Permissions": ["file.local"],
                    "Description": "Test with permissions",
                    "Author": "JARVIS"
                }
                """,
            AuthenticodeSignature = "sig-data",
            BinaryPath = typeof(PluginLifecycleService).Assembly.Location
        });

        Assert.True(result.Succeeded);
        var health = svc.GetPluginHealth("jarvis.with.metadata");
        Assert.NotNull(health);
        Assert.Equal(PluginStatus.Healthy, health.Status);
    }

    [Fact]
    public async Task Install_SignedFirstParty_NoBinaryPath_SkipsFileVerification()
    {
        var fakeVerifier = new FakeAuthenticodeVerifier
        {
            ReturnValue = new AuthenticodeVerdict(false, "Should not be called", null)
        };
        var svc = Svc(fakeVerifier);

        var result = await svc.InstallAsync(new PluginPackage
        {
            PluginId = "jarvis.no.binary",
            Version = "1.0.0",
            DeclaredTrustTier = PluginTrustTier.SignedFirstParty,
            ManifestJson = """
                {
                    "PluginId": "jarvis.no.binary",
                    "Version": "1.0.0",
                    "TrustTier": "SignedFirstParty",
                    "Capabilities": [],
                    "Permissions": [],
                    "Description": "No binary path",
                    "Author": "JARVIS"
                }
                """,
            AuthenticodeSignature = "sig-string-only",
            BinaryPath = null
        });

        // Should succeed because BinaryPath is null, so file verification is skipped
        Assert.True(result.Succeeded);
    }
}
