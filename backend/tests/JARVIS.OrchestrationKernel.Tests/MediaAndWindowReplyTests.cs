using System.Reflection;
using JARVIS.Contracts.Capabilities;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// Replies for media and window-arrangement commands say what actually happened
/// (play/pause skipped because the state was already in effect; minimize vs restore vs tile).
/// </summary>
public sealed class MediaAndWindowReplyTests
{
    private static readonly MethodInfo _compose = typeof(TurnOrchestrator)
        .GetMethod("ComposeCapabilityResponse", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static string Compose(string intent, object? payload) =>
        (string)_compose.Invoke(null, new object[] { intent, CapabilityResult.Success(payload) })!;

    [Theory]
    [InlineData("Pause", "executed", "Paused.")]
    [InlineData("Play", "executed", "Playing.")]
    [InlineData("Play", "alreadyPlaying", "It's already playing.")]
    [InlineData("Pause", "alreadyPaused", "Nothing is playing right now.")]
    [InlineData("Play", "noPlayer", "I sent play, but nothing started. Open the player or press play in it once.")]
    [InlineData("TogglePlayPause", "executed", "Toggled play/pause.")]
    [InlineData("Next", "executed", "Skipped to the next track.")]
    public void MediaReply_ReflectsWhatHappened(string command, string status, string expected) =>
        Assert.Equal(expected, Compose("ControlMediaPlayback", new { command, status }));

    [Theory]
    [InlineData("minimizeall", "Minimized all windows.")]
    [InlineData("restoreall", "Restored 3 windows.")]
    [InlineData("tile", "Tiled the windows.")]
    public void ArrangeReply_UsesHandlerMessage(string layout, string message) =>
        Assert.Equal(message, Compose("ArrangeWindows", new { layout, message }));
}
