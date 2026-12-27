using JARVIS.Contracts.Common;
using JARVIS.Host;
using JARVIS.VoiceRuntime;
using Microsoft.Extensions.Logging;
using Xunit;

namespace JARVIS.Integration.Tests;

public sealed class PackagingTests
{
    [Fact]
    public void SecondStart_IsRecognised_AndAllowedAgainAfterTheFirstEnds()
    {
        var name = $@"Local\JARVIS.Test.{Guid.NewGuid():N}";

        var first = SingleInstance.TryAcquire(name);
        Assert.NotNull(first);
        Assert.Null(SingleInstance.TryAcquire(name));

        first.Dispose();
        using var afterwards = SingleInstance.TryAcquire(name);
        Assert.NotNull(afterwards);
    }

    [Fact]
    public void LogFile_LeavesOutWhatTheUserSaid_ButKeepsTheRest()
    {
        var folder = Directory.CreateTempSubdirectory("jarvis-log-").FullName;
        try
        {
            using (var provider = new FileLoggerProvider(folder))
                provider.CreateLogger("Test").LogInformation("Recognized '{Text}' conf={Confidence} file={Path}",
                    "my secret plan", 0.9, "C:/a.txt");

            var log = File.ReadAllText(Assert.Single(Directory.GetFiles(folder)));
            Assert.DoesNotContain("secret", log);
            Assert.Contains("<text, 14 characters>", log);
            Assert.Contains("C:/a.txt", log);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void GoogleSpeech_WithoutPython_IsNotInstalled() =>
        Assert.False(GoogleSpeechHelper.IsInstalled("no-such-python"));

    [Fact]
    public void ShippedData_IsFoundInTheCheckout_AndNextToAnInstalledProgram()
    {
        var root = Directory.CreateTempSubdirectory("jarvis-paths-").FullName;
        try
        {
            var output = Path.Combine(root, "src", "JARVIS.Host", "bin", "Release", "net10.0-windows");
            Directory.CreateDirectory(output);

            Assert.Equal(Path.Combine(output, "models", "vosk"), InstallPaths.Find(output, ["models", "vosk"]));

            File.WriteAllText(Path.Combine(root, "JARVIS.slnx"), "");
            Assert.Equal(Path.Combine(root, "models", "vosk"), InstallPaths.Find(output, ["models", "vosk"]));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
