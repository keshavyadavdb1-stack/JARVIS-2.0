using JARVIS.Contracts.Common;
using JARVIS.CapabilityPlatform.Browser;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>A click is confirmed every time, and only the control named in the prompt can be clicked.</summary>
public sealed class UiClickApprovalTests
{
    private static readonly UiClickTarget Target = new(4242, "shop", 77, "Cart", "Next", "Button", "42.77.1");

    [Fact]
    public void ClickingAControl_NeedsItsOwnConfirmation()
    {
        Assert.True(ClickUiElementHandler.Metadata.RiskTier >= RiskTier.Medium);
        Assert.True(ClickUiElementHandler.Metadata.ConfirmEachUse);
    }

    [Fact]
    public async Task WithoutAConfirmedControl_NothingIsClicked()
    {
        var result = await new ClickUiElementHandler(NullLogger<ClickUiElementHandler>.Instance).ExecuteAsync(
            new Dictionary<string, object> { ["name"] = "Save", ["windowTitle"] = "no such window" }, CancellationToken.None);
        Assert.Equal(CapabilityFailureCause.Unauthorized, result.FailureCause);
    }

    [Fact]
    public void AConfirmedControl_IsUsedOnceAndOnlyForTheSameRequest()
    {
        var args = new ClickUiElementArgs { Name = Guid.NewGuid().ToString(), WindowTitle = "Cart" };
        UiClickApprovals.Remember(args, Target);
        Assert.Null(UiClickApprovals.Take(args with { WindowTitle = "Mail" }));
        Assert.Equal(Target, UiClickApprovals.Take(args));
        Assert.Null(UiClickApprovals.Take(args));

        // A later prompt that finds nothing must not leave the earlier control clickable.
        UiClickApprovals.Remember(args, Target);
        UiClickApprovals.Remember(args, null);
        Assert.Null(UiClickApprovals.Take(args));
    }

    [Fact]
    public void AnyChangeOfApplicationWindowOrControl_IsADifferentTarget()
    {
        Assert.Equal(Target, Target with { });
        Assert.NotEqual(Target, Target with { ProcessId = 1 });
        Assert.NotEqual(Target, Target with { WindowHandle = 1 });
        Assert.NotEqual(Target, Target with { WindowTitle = "Bank" });
        Assert.NotEqual(Target, Target with { ElementName = "Delete" });
        Assert.NotEqual(Target, Target with { RuntimeId = "42.77.2" });
    }

    [Fact]
    public void SecurityPromptsAndJarvisItself_AreNeverClicked()
    {
        Assert.Null(Target.Refusal);
        Assert.NotNull((Target with { ProcessName = "consent" }).Refusal);
        Assert.NotNull((Target with { ProcessName = "CredentialUIBroker" }).Refusal);
        Assert.NotNull((Target with { ProcessName = "" }).Refusal);
        Assert.NotNull((Target with { ProcessId = Environment.ProcessId }).Refusal);
    }

    [Fact]
    public void Prompt_SaysWhenTheControlDoesNotExist() =>
        Assert.Contains("not found", new ActionApprovalDetails(new BrowserSessionStore()).Describe(CapabilityId.ClickUiElement,
            new Dictionary<string, object> { ["name"] = "Save", ["windowTitle"] = $"no window {Guid.NewGuid():N}" }));
}
