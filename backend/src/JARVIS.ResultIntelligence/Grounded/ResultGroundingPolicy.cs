using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.ResultIntelligence.Grounded;

/// <summary>
/// Default-deny result eligibility policy. A result is grounded only when its capability has
/// an explicitly registered read-only descriptor; mutating and unknown capabilities are excluded.
/// </summary>
public sealed class ResultGroundingPolicy
{
    private static readonly HashSet<string> KnownMutatingCapabilityValues = new(StringComparer.OrdinalIgnoreCase)
    {
        CapabilityId.LaunchApplication.Value,
        CapabilityId.TerminateProcess.Value,
        CapabilityId.FocusWindow.Value,
        CapabilityId.CloseWindow.Value,
        CapabilityId.MinimizeWindow.Value,
        CapabilityId.MaximizeWindow.Value,
        CapabilityId.RestoreWindow.Value,
        CapabilityId.ArrangeWindows.Value,
        CapabilityId.ShowDesktop.Value,
        CapabilityId.CloseAllWindows.Value,
        CapabilityId.TypeText.Value,
        CapabilityId.SendKeystrokes.Value,
        CapabilityId.SendKeyboardShortcut.Value,
        CapabilityId.MoveMouse.Value,
        CapabilityId.ClickMouse.Value,
        CapabilityId.ScrollMouse.Value,
        CapabilityId.CreateFile.Value,
        CapabilityId.DeleteFile.Value,
        CapabilityId.MoveFile.Value,
        CapabilityId.RenameFile.Value,
        CapabilityId.CopyFile.Value,
        CapabilityId.OpenFile.Value,
        CapabilityId.CreateFolder.Value,
        CapabilityId.DeleteFolder.Value,
        CapabilityId.SetSystemVolume.Value,
        CapabilityId.SetDisplayBrightness.Value,
        CapabilityId.SetPowerState.Value,
        CapabilityId.ToggleSystemSetting.Value,
        CapabilityId.CreateReminder.Value,
        CapabilityId.CancelSchedule.Value,
        CapabilityId.ModifyReminder.Value,
        CapabilityId.SnoozeReminder.Value,
        CapabilityId.CorrectMemory.Value,
        CapabilityId.DeleteMemory.Value,
        CapabilityId.SetConfigValue.Value,
        CapabilityId.CaptureClipboardNote.Value,
        CapabilityId.CreateQuickNote.Value,
        CapabilityId.InstallPlugin.Value,
        CapabilityId.EnableDisablePlugin.Value,
        CapabilityId.SendEmail.Value,
        CapabilityId.RunWorkflow.Value,
        CapabilityId.CancelWorkflowRun.Value,
    };

    private readonly Dictionary<string, ResultCapabilityDescriptor> _descriptors;

    public ResultGroundingPolicy(IEnumerable<ResultCapabilityDescriptor>? descriptors = null)
    {
        var map = new Dictionary<string, ResultCapabilityDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in BuiltInResultDescriptors.All.Concat(BuiltInResultDescriptors.NeverCollectedPrivacyCritical))
            map[descriptor.CapabilityId.Value] = descriptor;
        foreach (var descriptor in descriptors ?? [])
            map[descriptor.CapabilityId.Value] = descriptor;
        _descriptors = map;
    }

    public static ResultGroundingPolicy Default { get; } = new();

    public IReadOnlyCollection<ResultCapabilityDescriptor> Descriptors => _descriptors.Values;

    public bool TryGetDescriptor(CapabilityId capabilityId, out ResultCapabilityDescriptor descriptor)
    {
        if (!capabilityId.IsEmpty && _descriptors.TryGetValue(capabilityId.Value, out var found))
        {
            descriptor = found;
            return true;
        }
        descriptor = default!;
        return false;
    }

    public bool IsReadOnly(CapabilityId capabilityId) =>
        TryGetDescriptor(capabilityId, out var descriptor) && descriptor.IsReadOnly;

    public bool IsMutating(CapabilityId capabilityId) =>
        !capabilityId.IsEmpty && KnownMutatingCapabilityValues.Contains(capabilityId.Value);

    /// <summary>Classify a capability result's data sensitivity. Unknown capabilities fail closed.</summary>
    public PrivacyTier Classify(CapabilityId capabilityId) =>
        TryGetDescriptor(capabilityId, out var descriptor) ? descriptor.Sensitivity : PrivacyTier.CloudExcluded;
}
