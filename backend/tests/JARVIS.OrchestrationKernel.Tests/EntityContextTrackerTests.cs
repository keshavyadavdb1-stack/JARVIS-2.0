using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// Unit tests for EntityContextTracker — capability result extraction and entity tracking.
/// Tests DECISION 3 (LaunchApplication polymorphism) and DECISION 4 (dual Application+Window tracking).
/// </summary>
public sealed class EntityContextTrackerTests
{
    private static readonly CorrelationId DefaultCorr = CorrelationId.New();
    private static readonly Guid DefaultSession = Guid.NewGuid();

    private static (EntityContextTracker tracker, EntityContextStack stack) Build()
    {
        var stack = new EntityContextStack();
        var tracker = new EntityContextTracker(stack, NullLogger<EntityContextTracker>.Instance);
        return (tracker, stack);
    }

    private static object MakePayload(object anonymousPayload)
    {
        // Serialize and deserialize to match runtime behavior (anonymous types → Dictionary)
        var json = JsonSerializer.Serialize(anonymousPayload);
        return JsonSerializer.Deserialize<Dictionary<string, object>>(json)!;
    }

    // ── LaunchApplication — DECISION 4 ───────────────────────────────────────

    [Fact]
    public async Task TrackEntityAsync_LaunchApplication_TracksApplicationAndWindow()
    {
        // DECISION 4: Should push TWO entities — one Application, one Window
        var (tracker, stack) = Build();
        var payload = MakePayload(new { target = "notepad.exe" });

        await tracker.TrackEntityAsync(
            DefaultSession,
            CapabilityId.LaunchApplication,
            payload,
            DefaultCorr);

        var allEntities = stack.Query(DefaultSession, typeFilter: null, limit: 10);
        Assert.Equal(2, allEntities.Count);

        var appEntity    = allEntities.FirstOrDefault(e => e.Type == EntityType.Application);
        var windowEntity = allEntities.FirstOrDefault(e => e.Type == EntityType.Window);

        Assert.NotNull(appEntity);
        Assert.NotNull(windowEntity);
        Assert.Equal("notepad.exe", appEntity!.Identifier);
        Assert.Equal("notepad.exe", windowEntity!.Identifier);
    }

    // ── LaunchApplication — DECISION 3 (type='folder') ───────────────────────

    [Fact]
    public async Task TrackEntityAsync_LaunchApplication_FolderType_TracksFolder()
    {
        // DECISION 3: type='folder' → single EntityType.Folder entity
        var (tracker, stack) = Build();
        var payload = MakePayload(new { target = @"C:\Users\test\Documents", type = "folder" });

        await tracker.TrackEntityAsync(
            DefaultSession,
            CapabilityId.LaunchApplication,
            payload,
            DefaultCorr);

        var entities = stack.Query(DefaultSession, typeFilter: null, limit: 10);
        Assert.Single(entities);
        Assert.Equal(EntityType.Folder, entities[0].Type);
        Assert.Equal(@"C:\Users\test\Documents", entities[0].Identifier);
    }

    // ── LaunchApplication — DECISION 3 (type='file') ─────────────────────────

    [Fact]
    public async Task TrackEntityAsync_LaunchApplication_FileType_TracksFile()
    {
        // DECISION 3: type='file' → single EntityType.File entity
        var (tracker, stack) = Build();
        var payload = MakePayload(new { target = @"C:\Users\test\report.docx", type = "file" });

        await tracker.TrackEntityAsync(
            DefaultSession,
            CapabilityId.LaunchApplication,
            payload,
            DefaultCorr);

        var entities = stack.Query(DefaultSession, typeFilter: null, limit: 10);
        Assert.Single(entities);
        Assert.Equal(EntityType.File, entities[0].Type);
        Assert.Equal(@"C:\Users\test\report.docx", entities[0].Identifier);
    }

    // ── CreateFile ────────────────────────────────────────────────────────────

    [Fact]
    public async Task TrackEntityAsync_CreateFile_ExtractsPath()
    {
        var (tracker, stack) = Build();
        var payload = MakePayload(new { path = @"C:\temp\output.txt", size = 0 });

        await tracker.TrackEntityAsync(
            DefaultSession,
            CapabilityId.CreateFile,
            payload,
            DefaultCorr);

        var entities = stack.Query(DefaultSession, typeFilter: EntityType.File);
        Assert.Single(entities);
        Assert.Equal(@"C:\temp\output.txt", entities[0].Identifier);
        Assert.Equal(EntityType.File, entities[0].Type);
    }

    // ── CreateFolder ──────────────────────────────────────────────────────────

    [Fact]
    public async Task TrackEntityAsync_CreateFolder_ExtractsPath()
    {
        var (tracker, stack) = Build();
        var payload = MakePayload(new { path = @"C:\temp\myfolder" });

        await tracker.TrackEntityAsync(
            DefaultSession,
            CapabilityId.CreateFolder,
            payload,
            DefaultCorr);

        var entities = stack.Query(DefaultSession, typeFilter: EntityType.Folder);
        Assert.Single(entities);
        Assert.Equal(@"C:\temp\myfolder", entities[0].Identifier);
        Assert.Equal(EntityType.Folder, entities[0].Type);
    }

    // ── NavigateBrowser ───────────────────────────────────────────────────────

    [Fact]
    public async Task TrackEntityAsync_NavigateBrowser_ExtractsUrl()
    {
        var (tracker, stack) = Build();
        // MEDIUM-2: Only 'url' is tracked; other keys (host, opened, chars) are ignored
        var payload = MakePayload(new { url = "https://example.com", host = "example.com", opened = true, chars = 100 });

        await tracker.TrackEntityAsync(
            DefaultSession,
            CapabilityId.NavigateBrowser,
            payload,
            DefaultCorr);

        var entities = stack.Query(DefaultSession, typeFilter: EntityType.Browser);
        Assert.Single(entities);
        Assert.Equal("https://example.com", entities[0].Identifier);
        Assert.Equal(EntityType.Browser, entities[0].Type);
    }

    // ── Missing required key ──────────────────────────────────────────────────

    [Fact]
    public async Task TrackEntityAsync_MissingRequiredKey_LogsWarningAndSkips()
    {
        var (tracker, stack) = Build();
        // LaunchApplication payload without 'target' key
        var payload = MakePayload(new { appIdentifier = "notepad.exe" }); // wrong key name

        await tracker.TrackEntityAsync(
            DefaultSession,
            CapabilityId.LaunchApplication,
            payload,
            DefaultCorr);

        var entities = stack.Query(DefaultSession);
        Assert.Empty(entities); // Nothing tracked when 'target' is missing
    }

    // ── Null payload ──────────────────────────────────────────────────────────

    [Fact]
    public async Task TrackEntityAsync_NullOutputPayload_Skips()
    {
        var (tracker, stack) = Build();

        await tracker.TrackEntityAsync(
            DefaultSession,
            CapabilityId.LaunchApplication,
            outputPayload: null,
            DefaultCorr);

        var entities = stack.Query(DefaultSession);
        Assert.Empty(entities);
    }

    // ── Unknown capability ────────────────────────────────────────────────────

    [Fact]
    public async Task TrackEntityAsync_UnknownCapability_Skips()
    {
        var (tracker, stack) = Build();
        var payload = MakePayload(new { target = "something" });

        await tracker.TrackEntityAsync(
            DefaultSession,
            new CapabilityId("SetSystemVolume"), // not tracked
            payload,
            DefaultCorr);

        var entities = stack.Query(DefaultSession);
        Assert.Empty(entities);
    }

    // ── Privacy tier derivation ───────────────────────────────────────────────

    [Fact]
    public async Task DerivePrivacyTier_UserProfilePath_ReturnsSensitive()
    {
        var (tracker, stack) = Build();
        var userProfilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "documents", "secret.txt");
        var payload = MakePayload(new { path = userProfilePath });

        await tracker.TrackEntityAsync(
            DefaultSession,
            CapabilityId.CreateFile,
            payload,
            DefaultCorr);

        var entities = stack.Query(DefaultSession, typeFilter: EntityType.File);
        Assert.Single(entities);
        Assert.Equal(PrivacyTier.Sensitive, entities[0].PrivacyTier);
    }

    [Fact]
    public async Task DerivePrivacyTier_SystemPath_ReturnsInternal()
    {
        var (tracker, stack) = Build();
        var payload = MakePayload(new { path = @"C:\Windows\System32\notepad.exe" });

        await tracker.TrackEntityAsync(
            DefaultSession,
            CapabilityId.CreateFile,
            payload,
            DefaultCorr);

        var entities = stack.Query(DefaultSession, typeFilter: EntityType.File);
        Assert.Single(entities);
        Assert.Equal(PrivacyTier.Internal, entities[0].PrivacyTier);
    }

    // ── Query delegation ─────────────────────────────────────────────────────

    [Fact]
    public async Task Query_DelegatesToStack_ReturnsTrackedEntities()
    {
        var (tracker, _) = Build();
        var payload = MakePayload(new { target = "calc.exe" });

        await tracker.TrackEntityAsync(DefaultSession, CapabilityId.LaunchApplication, payload, DefaultCorr);

        var windowEntities = tracker.Query(DefaultSession, EntityType.Window);
        Assert.Single(windowEntities);
        Assert.Equal("calc.exe", windowEntities[0].Identifier);
    }

    [Fact]
    public async Task ClearSession_RemovesAllTrackedEntities()
    {
        var (tracker, _) = Build();
        var payload = MakePayload(new { target = "notepad.exe" });

        await tracker.TrackEntityAsync(DefaultSession, CapabilityId.LaunchApplication, payload, DefaultCorr);
        tracker.ClearSession(DefaultSession);

        var entities = tracker.Query(DefaultSession);
        Assert.Empty(entities);
    }
}
