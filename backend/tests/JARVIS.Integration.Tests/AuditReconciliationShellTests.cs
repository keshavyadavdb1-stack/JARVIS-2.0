using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Shell.ViewModels;
using JARVIS.VoiceRuntime;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.Integration.Tests;

public sealed class AuditReconciliationShellTests
{
    [Theory]
    [InlineData(TurnOutcomeKind.Denied, "denied")]
    [InlineData(TurnOutcomeKind.Failed, "couldn't complete")]
    [InlineData(TurnOutcomeKind.Cancelled, "canceled")]
    public void EmptyTerminalResponseUsesOutcome(TurnOutcomeKind kind, string explanation)
    {
        var outcome = new TurnOutcome { Kind = kind, CorrelationId = CorrelationId.New(), AssistantText = " " };
        Assert.Contains(explanation, TurnOutcome.ResolveResponseText(" ", outcome));
        Assert.Contains("canceled", TurnOutcome.ResolveResponseText(null, null, cancelled: true));
        Assert.Contains("final result", TurnOutcome.ResolveResponseText(null, null));
    }

    [Fact]
    public void VoiceSavePersistsSettingsForReopenedDialog()
    {
        var path = Path.Combine(Path.GetTempPath(), $"jarvis-voice-{Guid.NewGuid():N}.json");
        try
        {
            var model = path + "-model";
            var vm = new VoiceSettingsViewModel(new VoiceSettingsStore(path),
                NullLogger<VoiceSettingsViewModel>.Instance);
            vm.SelectedVoiceProvider = vm.VoiceProviders[1];
            vm.UsePushToTalk = true;
            vm.WakeWordSensitivity = 0.8;
            vm.VoskModelPath = "test-vosk";
            vm.SaveCommand.Execute(null);
            Assert.Contains("Not saved", vm.SaveStatus);
            Assert.False(File.Exists(path));
            vm.ClearVoskModelCommand.Execute(null);
            Assert.Empty(vm.SaveStatus);

            foreach (var part in new[] { "am", "conf" }) Directory.CreateDirectory(Path.Combine(model, part));
            vm.VoskModelPath = model;
            vm.SaveCommand.Execute(null);

            var reopened = new VoiceSettingsViewModel(new VoiceSettingsStore(path),
                NullLogger<VoiceSettingsViewModel>.Instance);
            Assert.True(reopened.UsePythonWorkers);
            Assert.True(reopened.UsePushToTalk);
            Assert.Equal(0.8, reopened.WakeWordSensitivity);
            Assert.Equal(vm.VoskModelPath, reopened.VoskModelPath);
            Assert.Contains("saved", vm.SaveStatus);
        }
        finally
        {
            File.Delete(path);
            if (Directory.Exists(path + "-model")) Directory.Delete(path + "-model", recursive: true);
        }
    }
}
