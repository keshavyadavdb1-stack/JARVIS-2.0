using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.OrchestrationKernel;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.OrchestrationKernel.Tests;

/// <summary>
/// Phase 3 RC-7: entity references follow actual completed results (rename/cancel),
/// and failed operations never reach the tracker so the previous reference stays valid.
/// </summary>
public sealed class Phase3ResultStateTests
{
    private static (Guid Session, EntityContextStack Stack, EntityContextTracker Tracker) Build()
    {
        var stack = new EntityContextStack(capacity: 16, agingThreshold: TimeSpan.FromHours(1));
        var tracker = new EntityContextTracker(stack, NullLogger<EntityContextTracker>.Instance);
        return (Guid.NewGuid(), stack, tracker);
    }

    [Fact]
    public async Task SuccessfulRename_ReplacesTrackedFileReference()
    {
        var (session, _, tracker) = Build();
        await tracker.TrackEntityAsync(session, CapabilityId.CreateFile,
            new { path = @"C:\Users\Synthetic\Temp\draft.txt" }, CorrelationId.New());

        await tracker.TrackEntityAsync(session, CapabilityId.RenameFile,
            new { oldPath = @"C:\Users\Synthetic\Temp\draft.txt", newPath = @"C:\Users\Synthetic\Temp\final.txt", type = "file" },
            CorrelationId.New());

        var files = tracker.Query(session, EntityType.File);
        var only = Assert.Single(files);
        Assert.Equal(@"C:\Users\Synthetic\Temp\final.txt", only.Identifier);
    }

    [Fact]
    public async Task UnsuccessfulRenamePayload_DoesNotMoveTrackedFileReference()
    {
        var (session, _, tracker) = Build();
        await tracker.TrackEntityAsync(session, CapabilityId.CreateFile,
            new { path = @"C:\Users\Synthetic\Temp\draft.txt" }, CorrelationId.New());

        // A failure never reaches TrackEntityAsync; even an incomplete payload must not invent state.
        await tracker.TrackEntityAsync(session, CapabilityId.RenameFile,
            new { oldPath = @"C:\Users\Synthetic\Temp\draft.txt" }, CorrelationId.New());

        var only = Assert.Single(tracker.Query(session, EntityType.File));
        Assert.Equal(@"C:\Users\Synthetic\Temp\draft.txt", only.Identifier);
    }

    [Fact]
    public async Task SuccessfulCancel_RemovesCancelledReminderReference()
    {
        var (session, _, tracker) = Build();
        var reminderId = Guid.NewGuid().ToString();
        await tracker.TrackEntityAsync(session, CapabilityId.CreateReminder,
            new { scheduleId = reminderId }, CorrelationId.New());

        await tracker.TrackEntityAsync(session, CapabilityId.CancelSchedule,
            new { scheduleId = reminderId }, CorrelationId.New());

        Assert.Empty(tracker.Query(session, EntityType.Reminder));
    }

    [Fact]
    public async Task EntityReferencesAreIsolatedBetweenSessions()
    {
        var (sessionA, _, tracker) = Build();
        var sessionB = Guid.NewGuid();
        var reminderId = Guid.NewGuid().ToString();
        await tracker.TrackEntityAsync(sessionA, CapabilityId.CreateReminder,
            new { scheduleId = reminderId }, CorrelationId.New());

        Assert.Single(tracker.Query(sessionA, EntityType.Reminder));
        Assert.Empty(tracker.Query(sessionB, EntityType.Reminder));
    }
}
