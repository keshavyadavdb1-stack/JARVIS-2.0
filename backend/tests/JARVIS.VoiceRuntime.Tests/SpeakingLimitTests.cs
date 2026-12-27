using JARVIS.VoiceRuntime;
using Xunit;

namespace JARVIS.VoiceRuntime.Tests;

/// <summary>
/// F27: a reminder's speaking limit must not be used up while another reply holds the
/// speech lock. Runs the real Windows synthesizer with its output sent nowhere.
/// </summary>
public sealed class SpeakingLimitTests
{
    [Fact]
    public async Task WaitingBehindAnotherReply_DoesNotCountAgainstTheLimit()
    {
        using var tts = new WindowsTtsVoiceRuntime();
        tts.SilenceOutputForTests();
        await tts.SpeakAsync("Ready.", null); // loading the voice can take longer than the limit below

        await tts.SpeakLockForTests.WaitAsync();          // another reply is being spoken
        var reminder = tts.SpeakAsync("Sir, it's time to call mom.", null, TimeSpan.FromSeconds(3));
        await Task.Delay(TimeSpan.FromSeconds(3.5));       // longer than the reminder's limit
        Assert.False(reminder.IsCompleted);
        tts.SpeakLockForTests.Release();

        await reminder.WaitAsync(TimeSpan.FromSeconds(30)); // spoken, not cancelled
    }

    [Fact]
    public async Task CallerCancellation_StillStopsTheWait()
    {
        using var tts = new WindowsTtsVoiceRuntime();
        tts.SilenceOutputForTests();
        await tts.SpeakLockForTests.WaitAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => tts.SpeakAsync("never mind", null, TimeSpan.FromSeconds(30), cts.Token));
        tts.SpeakLockForTests.Release();
    }
}
