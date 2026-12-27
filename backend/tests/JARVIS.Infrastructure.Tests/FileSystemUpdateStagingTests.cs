using System.Security.Cryptography;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Updates;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Infrastructure.Tests;

public sealed class FileSystemUpdateStagingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"jarvis-upd-{Guid.NewGuid():N}");
    private readonly RecordingBus _bus = new();

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { /* ignore */ }
    }

    [Fact]
    public async Task HashMismatch_DiscardsPayload()
    {
        var payload = WritePayload("hello");
        var staging = Staging();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            staging.StageUpdateAsync(Manifest(payload, "DEADBEEF"), NullProgress.Instance));
    }

    [Fact]
    public async Task StageActivateRollback_PublishesEvents()
    {
        var v1 = WritePayload("version-one");
        var v2 = WritePayload("version-two");
        var staging = Staging();

        await staging.StageUpdateAsync(Manifest(v1, Sha(v1), "1.0.0"), NullProgress.Instance);
        var a1 = await staging.ActivateAsync("core");
        Assert.True(a1.Committed);

        await staging.StageUpdateAsync(Manifest(v2, Sha(v2), "2.0.0"), NullProgress.Instance);
        var a2 = await staging.ActivateAsync("core");
        Assert.True(a2.Committed);

        await staging.RollbackAsync("core");

        Assert.Contains(_bus.Published, e => e is UpdateActivated ua && ua.NewVersion == "2.0.0");
        Assert.Contains(_bus.Published, e => e is UpdateRolledBack rb && rb.RestoredToVersion == "1.0.0");
        Assert.Contains(_bus.Published, e => e is JARVIS.Contracts.Events.UpdateStagingProgress);
    }

    [Fact]
    public async Task UnsignedPayload_RejectedByWinVerifyTrust()
    {
        var payload = WritePayload("not-a-pe");
        var staging = new FileSystemUpdateStaging(
            _root, _bus, NullLogger<FileSystemUpdateStaging>.Instance, new WindowsAuthenticodeVerifier());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            staging.StageUpdateAsync(Manifest(payload, Sha(payload)), NullProgress.Instance));
        Assert.Contains("Authenticode", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private FileSystemUpdateStaging Staging() =>
        new(_root, _bus, NullLogger<FileSystemUpdateStaging>.Instance, new AllowAllAuthenticode());

    private sealed class AllowAllAuthenticode : IAuthenticodeVerifier
    {
        public AuthenticodeVerdict Verify(string filePath, string expectedThumbprint) =>
            new(true, "test", expectedThumbprint);
    }

    private string WritePayload(string text)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, $"p-{Guid.NewGuid():N}.bin");
        File.WriteAllText(path, text);
        return path;
    }

    private static string Sha(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static UpdateManifest Manifest(string path, string sha, string version = "1.0.0") => new()
    {
        Channel = "core",
        Version = version,
        DownloadUrl = path,
        AuthenticodeThumbprint = "TEST-THUMB",
        Sha256Hash = sha
    };

    private sealed class RecordingBus : IEventBus
    {
        public List<JarvisEventBase> Published { get; } = [];
        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase => Published.Add(evt);
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase => new D();
        private sealed class D : IDisposable { public void Dispose() { } }
    }

    private sealed class NullProgress : IProgress<JARVIS.Contracts.Interfaces.UpdateStagingProgress>
    {
        public static readonly NullProgress Instance = new();
        public void Report(JARVIS.Contracts.Interfaces.UpdateStagingProgress value) { }
    }
}
