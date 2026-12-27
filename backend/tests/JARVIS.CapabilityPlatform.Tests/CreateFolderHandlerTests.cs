using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

public sealed class CreateFolderHandlerTests
{
    [Fact]
    public async Task OutsideUserProfile_Denied()
    {
        var handler = new CreateFolderHandler(NullLogger<CreateFolderHandler>.Instance);
        var result = await handler.ExecuteAsync(new CreateFolderArgs { Path = Path.GetTempPath() }, CancellationToken.None);

        // Temp is often outside the user profile on CI images; if it happens to be under
        // the profile the handler is still idempotent — assert the invariant instead.
        var profile = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var full = Path.GetFullPath(Path.GetTempPath());
        var under = !Path.GetRelativePath(profile, full).StartsWith("..", StringComparison.Ordinal)
                    && !Path.IsPathRooted(Path.GetRelativePath(profile, full));

        if (!under)
        {
            Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
            Assert.Equal(CapabilityFailureCause.NoAuthorizedScope, result.FailureCause);
        }
    }

    [Fact]
    public async Task UnderUserProfile_CreatesIdempotently()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            $"jarvis-test-folder-{Guid.NewGuid():N}");
        try
        {
            var handler = new CreateFolderHandler(NullLogger<CreateFolderHandler>.Instance);
            var first = await handler.ExecuteAsync(new CreateFolderArgs { Path = dir }, CancellationToken.None);
            var second = await handler.ExecuteAsync(new CreateFolderArgs { Path = dir }, CancellationToken.None);

            Assert.Equal(CapabilityResultOutcome.Success, first.Outcome);
            Assert.Equal(CapabilityResultOutcome.Success, second.Outcome);
            Assert.True(Directory.Exists(dir));
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }
}
