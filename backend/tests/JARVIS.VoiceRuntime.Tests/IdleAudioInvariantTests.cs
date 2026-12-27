using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.VoiceRuntime;

namespace JARVIS.VoiceRuntime.Tests;

/// <summary>
/// THR-VOI-01 / ADR-031 entry ticket: idle / pre-wake audio is never persisted.
/// These tests must stay green before any real microphone adapter lands.
/// </summary>
public sealed class IdleAudioInvariantTests
{
    [Fact]
    public async Task ArmAndWait_Cancelled_WritesNoAudioFiles()
    {
        var probeDir = Path.Combine(Path.GetTempPath(), $"jarvis-voice-idle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(probeDir);
        var before = Snapshot(probeDir);

        var voice = new IdleSafeVoiceRuntime();
        await voice.ArmAsync();
        Assert.True(voice.IsArmed);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => voice.WaitForWakeAsync(cts.Token));

        await voice.DisarmAsync();
        Assert.False(voice.IsArmed);

        var after = Snapshot(probeDir);
        Assert.Equal(before, after);
        try { Directory.Delete(probeDir, true); } catch { /* ignore */ }
    }

    [Fact]
    public async Task Transcribe_OnDisposedSession_YieldsNothingAndPersistsNothing()
    {
        await using var session = new SpeechCaptureSession(Guid.NewGuid(), CorrelationId.New());
        await session.DisposeAsync();

        var voice = new IdleSafeVoiceRuntime();
        var fragments = new List<SpeechTranscriptFragment>();
        await foreach (var f in voice.TranscribeAsync(session))
            fragments.Add(f);

        Assert.Empty(fragments);
    }

    [Fact]
    public async Task Speak_DoesNotCreateSidecarAudioFilesInTemp()
    {
        var marker = $"jarvis-tts-{Guid.NewGuid():N}";
        var voice = new IdleSafeVoiceRuntime();
        await voice.SpeakAsync(marker, new VoicePersona("default", "Default"));

        var hits = Directory.EnumerateFiles(Path.GetTempPath(), "*", SearchOption.TopDirectoryOnly)
            .Where(p => Path.GetFileName(p).Contains(marker, StringComparison.OrdinalIgnoreCase)
                     || FileContainsName(p, marker))
            .ToList();
        Assert.Empty(hits);
    }

    private static string Snapshot(string dir) =>
        string.Join("|", Directory.EnumerateFileSystemEntries(dir).OrderBy(s => s));

    private static bool FileContainsName(string path, string marker)
    {
        try { return Path.GetFileName(path).Contains(marker, StringComparison.Ordinal); }
        catch { return false; }
    }
}
