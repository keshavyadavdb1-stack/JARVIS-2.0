using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

public sealed class MoveFileHandlerTests
{
    [Fact]
    public async Task OutsideProfile_Denied()
    {
        var handler = new MoveFileHandler(NullLogger<MoveFileHandler>.Instance);
        var outsideProfile = Path.Combine(
            Path.GetPathRoot(Environment.SystemDirectory)!,
            $"jarvis-outside-{Guid.NewGuid():N}.txt");
        var result = await handler.ExecuteAsync(
            new MoveFileArgs { Source = outsideProfile, Destination = outsideProfile },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.NoAuthorizedScope, result.FailureCause);
    }

    [Fact]
    public async Task UnderProfile_MovesWithoutOverwrite()
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            $"jarvis-move-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var src = Path.Combine(root, "a.txt");
        var dest = Path.Combine(root, "b.txt");
        await File.WriteAllTextAsync(src, "ok");
        try
        {
            var handler = new MoveFileHandler(NullLogger<MoveFileHandler>.Instance);
            var first = await handler.ExecuteAsync(new MoveFileArgs { Source = src, Destination = dest }, CancellationToken.None);
            Assert.Equal(CapabilityResultOutcome.Success, first.Outcome);
            Assert.False(File.Exists(src));
            Assert.True(File.Exists(dest));

            await File.WriteAllTextAsync(src, "again");
            var collide = await handler.ExecuteAsync(new MoveFileArgs { Source = src, Destination = dest }, CancellationToken.None);
            Assert.Equal(CapabilityResultOutcome.Failure, collide.Outcome);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* ignore */ }
        }
    }
}
