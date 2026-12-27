using System.Text.Json;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>CloseAllWindowsHandler with fake windows — nothing on the real desktop is touched.</summary>
public sealed class CloseAllWindowsHandlerTests
{
    private static (CloseAllWindowsHandler Handler, List<IntPtr> Asked) Make(
        ShellWindowCommands.AppWindowInfo[] windows, params IntPtr[] staysOpen)
    {
        var asked = new List<IntPtr>();
        var handler = new CloseAllWindowsHandler(NullLogger<CloseAllWindowsHandler>.Instance,
            () => windows, h => asked.Add(h), h => staysOpen.Contains(h), TimeSpan.FromMilliseconds(400));
        return (handler, asked);
    }

    private static readonly ShellWindowCommands.AppWindowInfo[] Three =
    [
        new(1, "Untitled - Notepad"), new(2, "Untitled - Paint"), new(3, "Downloads"),
    ];

    private static string Message(CapabilityResult r) =>
        JsonDocument.Parse(JsonSerializer.Serialize(r.OutputPayload!)).RootElement.GetProperty("message").GetString()!;

    [Fact]
    public async Task AllClose()
    {
        var (handler, asked) = Make(Three);
        var r = await handler.ExecuteAsync(new CloseAllWindowsArgs(), CancellationToken.None);

        Assert.Equal(new IntPtr[] { 1, 2, 3 }, asked);
        Assert.Equal("Closed all 3 windows.", Message(r));
    }

    [Fact]
    public async Task OneAsksToSave_IsReported()
    {
        var (handler, _) = Make(Three, staysOpen: 1);
        var r = await handler.ExecuteAsync(new Dictionary<string, object>(), CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, r.Outcome);
        Assert.Equal("Closed 2 of 3 windows. Still open (may be asking to save): Untitled - Notepad.", Message(r));
    }

    [Fact]
    public async Task NoWindows()
    {
        var (handler, asked) = Make([]);
        var r = await handler.ExecuteAsync(new CloseAllWindowsArgs(), CancellationToken.None);

        Assert.Empty(asked);
        Assert.Equal("There are no open windows to close.", Message(r));
    }

    [Fact]
    public void IsHighRisk_SoItAlwaysAsksFirst()
    {
        Assert.Equal(RiskTier.High, CloseAllWindowsHandler.Metadata.RiskTier);
    }
}
