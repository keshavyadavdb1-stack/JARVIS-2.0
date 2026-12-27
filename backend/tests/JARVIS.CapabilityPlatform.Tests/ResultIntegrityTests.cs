using System.Text.Json;
using JARVIS.CapabilityPlatform.Browser;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

/// <summary>
/// F10, F13, F15, F18, F28: a capability reports what actually happened, not what it asked
/// Windows to do. Fakes stand in for the window, input, WMI and shell APIs.
/// </summary>
public sealed class ResultIntegrityTests
{
    [Theory]
    [InlineData("show my cpu info")]
    [InlineData("show my system information")]
    [InlineData("unknown operation")]
    [InlineData("open an unknown resource")]
    public async Task UnknownSystemControlDoesNotSearchOrOpenFolders(string query)
    {
        var handler = new IntelligentSystemControlHandler(NullLogger<IntelligentSystemControlHandler>.Instance);
        var result = await handler.ExecuteAsync(new IntelligentSystemControlArgs { Query = query }, default);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
    }

    [Theory]
    [InlineData("Windows.UI.Core.CoreWindow", true)]
    [InlineData("ApplicationFrameWindow", false)]
    [InlineData("Notepad", false)]
    public void FocusWindowSkipsHostedContentButKeepsTheActivatableFrame(string className, bool expected)
    {
        Assert.Equal(expected, FocusWindowHandler.IsHostedContentWindow(className));
    }

    [Theory]
    [InlineData("ApplicationFrameHost", "calculator", "CalculatorApp", true)]
    [InlineData("ApplicationFrameHost", "calculator.exe", "CalculatorApp", true)]
    [InlineData("ApplicationFrameHost", "calculator", "Photos", false)]
    [InlineData("explorer", "calculator", "CalculatorApp", false)]
    [InlineData("Notepad", "notepad", "", true)]
    public void FocusWindowMatchesTheApplicationInsideItsOwnFrame(string owner, string requested, string child, bool expected)
    {
        var lookedInside = false;
        var matches = FocusWindowHandler.MatchesProcess(owner, requested, () =>
        {
            lookedInside = true;
            return [child];
        });
        Assert.Equal(expected, matches);
        Assert.Equal(owner == "ApplicationFrameHost", lookedInside);
    }

    [Fact]
    public async Task FocusWindow_WindowsRefusesForeground_IsFailure()   // F10
    {
        var h = new FocusWindowHandler(NullLogger<FocusWindowHandler>.Instance)
        {
            FindTarget = (_, _) => 42, Activate = _ => { }, ConfirmForeground = _ => false, TitleOf = _ => "Notepad"
        };

        var r = await h.ExecuteAsync(new FocusWindowArgs { WindowPattern = "Notepad" }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, r.Outcome);
        Assert.Contains("did not let me bring Notepad to the front", r.FailureMessage);
    }

    [Fact]
    public async Task FocusWindow_ComesToFront_IsSuccess()
    {
        var h = new FocusWindowHandler(NullLogger<FocusWindowHandler>.Instance)
        {
            FindTarget = (_, _) => 42, Activate = _ => { }, ConfirmForeground = _ => true, TitleOf = _ => "Notepad"
        };

        Assert.Equal(CapabilityResultOutcome.Success,
            (await h.ExecuteAsync(new FocusWindowArgs { WindowPattern = "Notepad" }, default)).Outcome);
    }

    [Fact]
    public async Task SendKeystrokes_NoKeySent_IsFailure()   // F13
    {
        var h = new SendKeystrokesHandler(NullLogger<SendKeystrokesHandler>.Instance);

        var r = await h.ExecuteAsync(new SendKeystrokesArgs { Keys = ["notakey", "alsonotakey"], DelayMs = 0 }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, r.Outcome);
    }

    [Fact]
    public async Task Brightness_NoWmiInstances_IsUnsupported()   // F15
    {
        var wrote = false;
        var h = new SetDisplayBrightnessHandler(NullLogger<SetDisplayBrightnessHandler>.Instance)
        {
            ReadBrightness = () => null, WriteBrightness = _ => wrote = true
        };

        var r = await h.ExecuteAsync(new SetDisplayBrightnessArgs { Delta = 10 }, default);

        Assert.Equal(CapabilityFailureCause.Unsupported, r.FailureCause);
        Assert.False(wrote);
    }

    [Fact]
    public async Task Brightness_NothingAcceptedTheLevel_IsUnsupported()   // F15
    {
        var h = new SetDisplayBrightnessHandler(NullLogger<SetDisplayBrightnessHandler>.Instance)
        {
            ReadBrightness = () => 40, WriteBrightness = _ => false
        };

        var r = await h.ExecuteAsync(new SetDisplayBrightnessArgs { Level = 70 }, default);

        Assert.Equal(CapabilityFailureCause.Unsupported, r.FailureCause);
    }

    [Fact]
    public async Task DeleteFolder_Missing_IsNotFound()   // F18
    {
        var missing = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"jarvis-missing-{Guid.NewGuid():N}");
        var h = new DeleteFolderHandler(NullLogger<DeleteFolderHandler>.Instance);

        var r = await h.ExecuteAsync(new DeleteFolderArgs { Path = missing }, default);

        Assert.Equal(CapabilityFailureCause.NotFound, r.FailureCause);
    }

    [Theory]
    [InlineData("recycled")]
    [InlineData("aborted")]       // no Recycle Bin there: it would have been permanent
    [InlineData("still there")]   // the shell reported done, but the folder remains
    public async Task DeleteFolder_WithContents_IsRecycledOrKept(string shell)   // F18
    {
        var dir = TempFolder(files: 1);
        try
        {
            var h = new DeleteFolderHandler(NullLogger<DeleteFolderHandler>.Instance)
            {
                Recycle = path =>
                {
                    if (shell == "recycled") Directory.Delete(path, recursive: true);
                    return shell == "aborted" ? DeleteFileHandler.RecycleOutcome.Aborted : DeleteFileHandler.RecycleOutcome.Recycled;
                }
            };

            var refused = await h.ExecuteAsync(new DeleteFolderArgs { Path = dir, Recursive = false }, default);
            Assert.Contains("not empty", refused.FailureMessage);

            var r = await h.ExecuteAsync(new DeleteFolderArgs { Path = dir, Recursive = true }, default);

            Assert.Equal(shell == "recycled", r.Outcome == CapabilityResultOutcome.Success);
            Assert.Equal(shell != "recycled", Directory.Exists(dir));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData(Environment.SpecialFolder.UserProfile)]
    [InlineData(Environment.SpecialFolder.Desktop)]
    [InlineData(Environment.SpecialFolder.MyDocuments)]
    public async Task MainUserFolders_AreNeverDeleted(Environment.SpecialFolder folder)
    {
        var path = Environment.GetFolderPath(folder);
        var asked = 0;
        DeleteFileHandler.RecycleOutcome Recycle(string _) { asked++; return DeleteFileHandler.RecycleOutcome.Failed; }

        await new DeleteFolderHandler(NullLogger<DeleteFolderHandler>.Instance) { Recycle = Recycle }
            .ExecuteAsync(new DeleteFolderArgs { Path = path, Recursive = true }, default);
        await new DeleteFileHandler(NullLogger<DeleteFileHandler>.Instance) { Recycle = Recycle }
            .ExecuteAsync(new DeleteFileArgs { Path = path }, default);

        Assert.Equal(0, asked);
    }

    [Fact]
    public void DeletionPrompt_NamesTheFolderAndCountsItsFiles()   // F18
    {
        var dir = TempFolder(files: 2);
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "sub"));
            File.WriteAllText(Path.Combine(dir, "sub", "deep.txt"), "x");
            var details = new ActionApprovalDetails(new BrowserSessionStore());

            var text = details.Describe(CapabilityId.DeleteFolder, new Dictionary<string, object> { ["Path"] = dir })!;

            Assert.Contains(dir, text);
            Assert.Contains("3 files", text);
            Assert.Null(details.Describe(CapabilityId.DeleteFolder, new Dictionary<string, object> { ["path"] = dir + "-missing" }));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void EveryOtherPrompt_NamesWhatWasAskedFor()
    {
        var details = new ActionApprovalDetails(new BrowserSessionStore());

        Assert.Equal(@"Path: C:\work\New folder",
            details.Describe(CapabilityId.CreateFolder, new Dictionary<string, object> { ["path"] = @"C:\work\New folder" }));
        Assert.Equal($"Source path: a.txt{Environment.NewLine}Overwrite: true",
            details.Describe(CapabilityId.CopyFile, new Dictionary<string, object>
            {
                ["sourcePath"] = JsonSerializer.SerializeToElement("a.txt"), ["overwrite"] = true, ["note"] = " ", ["sessionId"] = "internal"
            }));
        // A value cannot add a line of its own to the prompt.
        Assert.DoesNotContain("\n", details.Describe(CapabilityId.LaunchApplication,
            new Dictionary<string, object> { ["applicationName"] = "calc\nRisk: none" })!);
        Assert.Null(details.Describe(CapabilityId.LaunchApplication, new Dictionary<string, object>()));
    }

    [Theory]
    [InlineData("renamed-{0}.txt")]
    [InlineData("\"renamed {0}.txt\"")]
    public async Task RenameToABareName_StaysInTheSameFolder(string name)
    {
        var dir = TempFolder(files: 0);
        name = string.Format(name, Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(Path.Combine(dir, "note.txt"), "hello");

            var result = await new RenameFileHandler(NullLogger<RenameFileHandler>.Instance)
                .ExecuteAsync(new RenameFileArgs { oldPath = Path.Combine(dir, "note.txt"), newPath = name }, default);

            Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
            Assert.Equal("hello", File.ReadAllText(Path.Combine(dir, name.Trim('"'))));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static string TempFolder(int files)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"jarvis-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        for (var i = 0; i < files; i++) File.WriteAllText(Path.Combine(dir, $"{i}.txt"), "x");
        return dir;
    }

    [Fact]
    public async Task CloseAllWindows_NoneClosed_IsNotSuccess()   // F18
    {
        ShellWindowCommands.AppWindowInfo[] one = [new(1, "Untitled - Notepad")];
        var h = new CloseAllWindowsHandler(NullLogger<CloseAllWindowsHandler>.Instance,
            () => one, _ => { }, _ => true, TimeSpan.FromMilliseconds(200));

        var r = await h.ExecuteAsync(new CloseAllWindowsArgs(), default);

        Assert.Equal(CapabilityResultOutcome.PartialSuccess, r.Outcome);
        Assert.Contains("still open", r.CompensationRequired);
    }

    [Theory]
    [InlineData(true)]    // the user declined the permanent-delete warning
    [InlineData(false)]   // the shell reported done, but the file is still there
    public async Task DeleteFile_NotActuallyRecycled_IsNotSuccess(bool aborted)   // F28
    {
        var reported = aborted ? DeleteFileHandler.RecycleOutcome.Aborted : DeleteFileHandler.RecycleOutcome.Recycled;
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"jarvis-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "keep.txt");
        File.WriteAllText(file, "x");
        try
        {
            var h = new DeleteFileHandler(NullLogger<DeleteFileHandler>.Instance) { Recycle = _ => reported };

            var r = await h.ExecuteAsync(new DeleteFileArgs { Path = file }, default);

            Assert.NotEqual(CapabilityResultOutcome.Success, r.Outcome);
            Assert.True(File.Exists(file));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
