using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.CapabilityPlatform.Tests;

public sealed class SearchFilesScopeTests
{
    [Fact]
    public async Task ScopedOpen_RequestsAnExactNameWhenMissingOrAmbiguous()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var scope = Directory.CreateDirectory(Path.Combine(profile, "jarvis-scope-test-" + Guid.NewGuid().ToString("N"))).FullName;
        var first = Path.Combine(scope, "fixture.pdf");
        var second = Path.Combine(scope, "fixture.txt");
        try
        {
            await File.WriteAllTextAsync(first, "fixture");
            Assert.Equal(first, OpenFileHandler.ResolveScopedFile("fixture", scope, default).Path);
            await File.WriteAllTextAsync(second, "fixture");
            Assert.Equal(second, OpenFileHandler.ResolveScopedFile("fixture.txt", scope, default).Path);
            var handler = new OpenFileHandler(NullLogger<OpenFileHandler>.Instance);
            var ambiguous = await handler.ExecuteAsync(new OpenFileArgs { path = "fixture", searchPath = scope }, default);
            Assert.Equal(CapabilityResultOutcome.Failure, ambiguous.Outcome);
            Assert.Contains("including the extension", ambiguous.FailureMessage);
            var missing = await handler.ExecuteAsync(new OpenFileArgs { path = "missing", searchPath = scope }, default);
            Assert.Equal(CapabilityResultOutcome.Failure, missing.Outcome);
            Assert.Contains("exact filename", missing.FailureMessage);
        }
        finally
        {
            File.Delete(first);
            File.Delete(second);
            Directory.Delete(scope);
        }
    }

    [Fact]
    public async Task ExplicitScope_ExcludesDuplicateOutsideAndAnInvalidScopeFails()
    {
        var root = Path.Combine(Path.GetTempPath(), "jarvis-file-scope-" + Guid.NewGuid().ToString("N"));
        var downloads = Directory.CreateDirectory(Path.Combine(root, "downloads")).FullName;
        var documents = Directory.CreateDirectory(Path.Combine(root, "documents")).FullName;
        var expected = Path.Combine(downloads, "features_1.csv");
        await File.WriteAllTextAsync(expected, "fixture");
        await File.WriteAllTextAsync(Path.Combine(documents, "features_1.csv"), "decoy");
        try
        {
            var handler = new SearchFilesHandler(NullLogger<SearchFilesHandler>.Instance);
            var found = await handler.ExecuteAsync(new SearchFilesArgs
            {
                query = "features_1", searchPath = downloads
            }, default);
            Assert.Equal(CapabilityResultOutcome.Success, found.Outcome);
            var payload = Assert.IsType<SearchFilesResult>(found.OutputPayload);
            Assert.Equal(expected, Assert.Single(payload.Files));
            var missing = await handler.ExecuteAsync(new SearchFilesArgs
            {
                query = "features_1", searchPath = Path.Combine(root, "missing")
            }, default);
            Assert.Equal(CapabilityResultOutcome.Failure, missing.Outcome);
        }
        finally
        {
            File.Delete(expected);
            File.Delete(Path.Combine(documents, "features_1.csv"));
            Directory.Delete(downloads);
            Directory.Delete(documents);
            Directory.Delete(root);
        }
    }

    [Fact]
    public async Task ExplicitScopeOutsideUserProfile_IsRefused()
    {
        var profile = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var outside = Path.GetPathRoot(profile)!;
        var handler = new SearchFilesHandler(NullLogger<SearchFilesHandler>.Instance);
        var result = await handler.ExecuteAsync(new SearchFilesArgs
        {
            query = "*.txt", searchPath = outside
        }, default);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.NoAuthorizedScope, result.FailureCause);
        Assert.Contains("user-profile", result.FailureMessage);
    }

    [Fact]
    public void DefaultSearchRoots_StayInsideUserProfile()
    {
        var roots = SearchFilesHandler.ResolveSearchRoots(null);
        Assert.NotEmpty(roots);
        Assert.All(roots, root =>
            Assert.True(UserProfilePaths.TryResolveUnderProfile(root, out _, out var error), error));
    }
}
