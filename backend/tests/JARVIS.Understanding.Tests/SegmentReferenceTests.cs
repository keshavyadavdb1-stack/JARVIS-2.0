using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// A later step that points back at an earlier one ("bring it into focus"): the words of the command
/// must never end up as the argument, and the reference must be found whatever the verb or language.
/// </summary>
public sealed class SegmentReferenceTests
{
    // ── RRF-002: a command without an argument has no argument ────────────────

    [Theory]
    [InlineData("bring it into focus", "focus")]
    [InlineData("focus", "focus")]
    [InlineData("rename file.", "rename file")]
    public void NothingAfterTheKeyword_IsNoArgument(string text, string keyword) =>
        Assert.Equal("", EntityExtractor.ExtractStringArg(text, keyword));

    [Theory]
    [InlineData("focus chrome", "chrome")]
    [InlineData("focus on the calculator", "the calculator")]
    [InlineData("focus \"Bring it into focus\"", "Bring it into focus")]
    public void NamedArgument_IsKept(string text, string expected) =>
        Assert.Equal(expected, EntityExtractor.ExtractStringArg(text, "focus"));

    [Theory]
    [InlineData("delete folder on desktop")]
    [InlineData("delete folder")]
    public void FolderCommandWithoutAName_NeverTargetsTheLocationItself(string text) =>
        Assert.Equal("", EntityExtractor.ExtractFolderPath(text, "delete folder"));

    [Theory]
    [InlineData("close window")]
    [InlineData("close the app")]
    [InlineData("minimize")]
    public void WindowCommandWithoutAName_HasNoTitleToMatch(string text) =>
        Assert.Equal("", EntityExtractor.ExtractWindowTarget(text));

    // ── Verb and target are told apart ────────────────────────────────────────

    [Theory]
    [InlineData("bring calculator into focus", "Calculator")]
    [InlineData("bring calc.exe back into focus", "calc.exe")]
    [InlineData("bring the Project Plan window to the front", "Project Plan")]
    [InlineData("bring \"To the front\" to the front", "To the front")]
    [InlineData("put notepad in the foreground", "Notepad")]
    [InlineData("bring notepad forward", "Notepad")]
    public void BringIntoFocus_TakesTheWindowNotTheVerb(string text, string window)
    {
        var match = DeterministicCommandMatcher.TryMatch(text)!;
        Assert.Equal(CapabilityId.FocusWindow, match.CapabilityId);
        Assert.Equal(window, match.Entities["windowPattern"]);
    }

    [Theory]
    [InlineData("bring the volume up")]
    [InlineData("bring the meeting forward")]
    [InlineData("bring my windows back")]
    [InlineData("get my money back")]
    public void OtherMeaningsOfBring_AreNotWindowCommands(string text) =>
        Assert.NotEqual(CapabilityId.FocusWindow, DeterministicCommandMatcher.TryMatch(text)?.CapabilityId);

    // ── References ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("bring it into focus", "FocusWindow", "windowPattern", ReferredEntity.Any)]
    [InlineData("focus on it", "FocusWindow", "windowPattern", ReferredEntity.Any)]
    [InlineData("switch to it", "FocusWindow", "windowPattern", ReferredEntity.Any)]
    [InlineData("bring that window to the front", "FocusWindow", "windowPattern", ReferredEntity.Application)]
    [InlineData("close that application", "CloseWindow", "windowPattern", ReferredEntity.Application)]
    [InlineData("close the same app", "CloseWindow", "windowPattern", ReferredEntity.Application)]
    [InlineData("minimize it", "MinimizeWindow", "windowPattern", ReferredEntity.Any)]
    [InlineData("isko saamne lao", "FocusWindow", "windowPattern", ReferredEntity.Any)]
    [InlineData("use minimize karo", "MinimizeWindow", "windowPattern", ReferredEntity.Any)]
    [InlineData("us app ko band karo", "CloseWindow", "windowPattern", ReferredEntity.Application)]
    [InlineData("उसे सामने लाओ", "FocusWindow", "windowPattern", ReferredEntity.Any)]
    [InlineData("इसे मिनिमाइज़ करो", "MinimizeWindow", "windowPattern", ReferredEntity.Any)]
    [InlineData("उसको बंद करो", "CloseWindow", "windowPattern", ReferredEntity.Any)]
    [InlineData("read it", "ReadFileContent", "path", ReferredEntity.Any)]
    [InlineData("read its contents", "ReadFileContent", "path", ReferredEntity.File)]
    [InlineData("show the contents of that file", "ReadFileContent", "path", ReferredEntity.File)]
    [InlineData("copy C:\\T\\a.txt into it", "CopyFile", "destinationPath", ReferredEntity.Any)]
    [InlineData("copy that file to C:\\T\\b.txt", "CopyFile", "sourcePath", ReferredEntity.File)]
    public void Reference_FillsTheRightArgument(string clause, string intent, string argument, ReferredEntity entity)
    {
        var reference = SegmentReference.Find(clause)!;
        var match = DeterministicCommandMatcher.TryMatch(reference.Text)!;

        Assert.Equal(entity, reference.Entity);
        Assert.Equal(intent, match.IntentName);
        Assert.True(SegmentReference.IsPlaceholder(match.Entities[argument]));
        Assert.True(SegmentReference.IsCommand(clause));
    }

    [Theory]
    [InlineData("save it")]                                  // a key press on the window in front
    [InlineData("copy that")]
    [InlineData("focus \"that application\"")]               // a quoted name
    [InlineData("create file \"it.txt\"")]
    [InlineData("remember that my desk is blue")]
    [InlineData("it is already open")]
    [InlineData("minimize this window")]                     // the one on screen now
    [InlineData("use chrome")]                               // English "use"
    [InlineData("open the folder Reports")]
    public void NotAReference(string clause) => Assert.Null(SegmentReference.Find(clause));

    [Theory]
    [InlineData("Open Calculator and then bring it into focus", "open Calculator", "bring it into focus")]
    [InlineData("calculator kholo aur isko saamne lao", "calculator kholo", "isko saamne lao")]
    [InlineData("notepad kholo phir use minimize karo", "notepad kholo", "use minimize karo")]
    [InlineData("open notepad aur use minimize karo", "open notepad", "use minimize karo")]
    [InlineData("नोटपैड खोलो और इसे मिनिमाइज़ करो", "नोटपैड खोलो", "इसे मिनिमाइज़ करो")]
    public void ReferringClause_IsAStepOfItsOwn(string command, string first, string second) =>
        Assert.Equal([first, second], CompoundCommandParser.TrySplitActionable(command)!.Segments);

    [Fact]
    public void BringItForward_DoesNotInheritTheVerbBeforeIt() =>
        Assert.Equal(["open Notepad", "bring it forward", "minimize it"],
            CompoundCommandParser.TrySplitActionable("Open Notepad, bring it forward and then minimize it")!.Segments);

    [Fact]
    public void HindiReference_InASeparateTurn_UsesTheSessionsWindow()
    {
        var session = Guid.NewGuid();
        var resolver = new PronounResolver(NullLogger<PronounResolver>.Instance);
        var tracker = new OneWindow(session, @"C:\Windows\System32\notepad.exe");

        Assert.Equal("notepad.exe minimize karo", resolver.TryResolve("isko minimize karo", session, tracker));
        Assert.Equal("bring notepad.exe into focus", resolver.TryResolve("bring it into focus", session, tracker));
        Assert.Equal("isko minimize karo", resolver.TryResolve("isko minimize karo", Guid.NewGuid(), tracker));
    }

    private static EntityReference Entity(EntityType type, string identifier) => new()
    {
        SessionId = Guid.Empty, Type = type, Identifier = identifier,
        CapabilityId = CapabilityId.LaunchApplication, PrivacyTier = PrivacyTier.Internal,
        TrackedAt = DateTimeOffset.UtcNow, CorrelationId = JARVIS.Contracts.Common.CorrelationId.New()
    };

    [Theory]
    [InlineData("Isko rename karo", "C:\\T\\purani.txt rename karo")]
    [InlineData("इसे rename करो", "C:\\T\\purani.txt rename करो")]
    [InlineData("us file ko rename karo", "C:\\T\\purani.txt rename karo")]
    public void HindiBareReference_ResolvesToTheSessionsFile(string input, string expected)
    {
        var session = Guid.NewGuid();
        var resolver = new PronounResolver(NullLogger<PronounResolver>.Instance);
        var tracker = new Tracked(session,
            Entity(EntityType.File, @"C:\T\purani.txt"), Entity(EntityType.Window, "notepad.exe"));

        Assert.Equal(expected, resolver.TryResolve(input, session, tracker));
    }

    [Fact]
    public void HindiNounReference_ResolvesToTheSessionsFolder()
    {
        var session = Guid.NewGuid();
        var resolver = new PronounResolver(NullLogger<PronounResolver>.Instance);
        var tracker = new Tracked(session,
            Entity(EntityType.File, @"C:\T\newer.txt"), Entity(EntityType.Folder, @"C:\T\purana"));

        Assert.Equal(@"C:\T\purana delete karo", resolver.TryResolve("us folder ko delete karo", session, tracker));
    }

    [Theory]
    [InlineData("इसे बंद करो", "notepad.exe बंद करो")]
    [InlineData("उसे सामने लाओ", "notepad.exe सामने लाओ")]
    [InlineData("usko band karo", "notepad.exe band karo")]
    [InlineData("usko minimize karo", "notepad.exe minimize karo")]
    public void HindiBareReference_ToAWindow_IgnoresANewerFile(string input, string expected)
    {
        var session = Guid.NewGuid();
        var resolver = new PronounResolver(NullLogger<PronounResolver>.Instance);
        var tracker = new Tracked(session,
            Entity(EntityType.File, @"C:\T\purani.txt"), Entity(EntityType.Window, @"C:\Windows\System32\notepad.exe"));

        Assert.Equal(expected, resolver.TryResolve(input, session, tracker));
    }

    [Fact]
    public void HindiAmbiguousReference_UsesTheMostRecentEntity()
    {
        var session = Guid.NewGuid();
        var resolver = new PronounResolver(NullLogger<PronounResolver>.Instance);
        var tracker = new Tracked(session,
            Entity(EntityType.Folder, @"C:\T\newer"), Entity(EntityType.File, @"C:\T\older.txt"));

        Assert.Equal(@"C:\T\newer rename karo", resolver.TryResolve("Isko rename karo", session, tracker));
    }

    [Fact]
    public void HindiBareReference_WithNoTrackedEntity_IsLeftUnresolved()
    {
        var session = Guid.NewGuid();
        var resolver = new PronounResolver(NullLogger<PronounResolver>.Instance);
        var tracker = new Tracked(session);

        Assert.Equal("इसे बंद करो", resolver.TryResolve("इसे बंद करो", session, tracker));
    }

    private sealed class Tracked(Guid session, params EntityReference[] entities) : IEntityContextTracker
    {
        public IReadOnlyList<EntityReference> Query(Guid sessionId, EntityType? typeFilter = null, int limit = 5) =>
            sessionId != session ? [] :
            entities.Where(e => typeFilter is null || e.Type == typeFilter).Take(limit).ToArray();

        public Task TrackEntityAsync(Guid sessionId, CapabilityId capabilityId, object? outputPayload,
            JARVIS.Contracts.Common.CorrelationId correlationId, CancellationToken ct = default) => Task.CompletedTask;
        public void ClearSession(Guid sessionId) { }
    }

    private sealed class OneWindow(Guid session, string identifier) : IEntityContextTracker
    {
        public IReadOnlyList<EntityReference> Query(Guid sessionId, EntityType? typeFilter = null, int limit = 5) =>
            sessionId != session || typeFilter is not (null or EntityType.Window) ? [] :
            [
                new EntityReference
                {
                    SessionId = session, Type = EntityType.Window, Identifier = identifier,
                    CapabilityId = CapabilityId.LaunchApplication, PrivacyTier = PrivacyTier.Internal,
                    TrackedAt = DateTimeOffset.UtcNow, CorrelationId = JARVIS.Contracts.Common.CorrelationId.New()
                }
            ];

        public Task TrackEntityAsync(Guid sessionId, CapabilityId capabilityId, object? outputPayload,
            JARVIS.Contracts.Common.CorrelationId correlationId, CancellationToken ct = default) => Task.CompletedTask;
        public void ClearSession(Guid sessionId) { }
    }

    // ── File commands keep the paths as written ───────────────────────────────

    [Fact]
    public void Copy_KeepsCasingAndQuotedPaths()
    {
        var match = DeterministicCommandMatcher.TryMatch("copy \"C:\\My Files\\Notes to Keep.txt\" to C:\\Out")!;
        Assert.Equal("C:\\My Files\\Notes to Keep.txt", match.Entities["sourcePath"]);
        Assert.Equal("C:\\Out", match.Entities["destinationPath"]);
    }

    [Fact]
    public void CopyWithoutADestination_LeavesItOut() =>
        Assert.False(DeterministicCommandMatcher.TryMatch("copy file report.txt")!.Entities.ContainsKey("destinationPath"));

    /// <summary>Not turned into 100: the capability's own limit refuses it.</summary>
    [Theory]
    [InlineData("set volume to 900")]
    [InlineData("set brightness to 900")]
    public void LevelOutOfRange_IsPassedOnAsSaid(string text) =>
        Assert.Equal(900d, Convert.ToDouble(DeterministicCommandMatcher.TryMatch(text)!.Entities["level"]));

    // ── Cut-off AI replies ────────────────────────────────────────────────────

    [Theory]
    [InlineData("{\"intent\":\"SetSystemVolume\",\"confidence\":0.9,\"args\":{\"level\":50},\"reasoning\":\"the us", true)]
    [InlineData("{\"intent\":\"SetSystemVolume\",\"confidence\":0.9,\"args\":{\"level\":5", false)]
    [InlineData("{\"intent\":\"DeleteFile\",\"confidence\":0.9,\"args\":{\"path\":\"C:\\\\Work", false)]
    [InlineData("{\"intent\":\"DeleteFile\",\"confidence\":0.9", false)]
    [InlineData("{\"args\":{},\"confidence\":0.9,\"intent\":\"Close", false)]
    [InlineData("{\"intent\":\"A\",\"intent\":\"B\",\"confidence\":0.9,\"args\":{},\"reasoning\":\"x", false)]
    public void CutOffReply_IsUsedOnlyWhenTheActionArrivedWhole(string reply, bool usable) =>
        Assert.Equal(usable, AIIntentClassifier.HasCompleteIntent(reply));
}
