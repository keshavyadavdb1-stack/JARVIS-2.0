using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

public sealed class VerifyContentHandler : CapabilityHandlerBase<VerifyContentArgs>
{
    public VerifyContentHandler(ILogger<VerifyContentHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(VerifyContentArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(args.Path))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "VerifyContent requires 'path'."));
        if (args.ExpectedContent is null)
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "VerifyContent requires 'expectedContent'."));

        string full;
        try { full = UserProfilePaths.Normalize(args.Path); }
        catch (Exception ex)
        {
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, ex.Message));
        }

        var profile = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var desktop = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
        bool ok = Path.GetRelativePath(profile, full) == Path.GetRelativePath(profile, full) && !Path.IsPathRooted(Path.GetRelativePath(profile, full));
        // scope check: under profile or desktop
        if (!IsUnder(full, profile) && !IsUnder(full, desktop))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope, $"Path '{full}' is outside FILE scope."));

        if (!File.Exists(full))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NotFound, $"File not found: {full}"));

        var actual = File.ReadAllText(full);
        var matched = string.Equals(actual, args.ExpectedContent, StringComparison.Ordinal);
        sw.Stop();
        return Task.FromResult(CapabilityResult.Success(new { path = full, matched, actual }, sw.Elapsed));
    }

    private static bool IsUnder(string full, string root)
    {
        var rel = Path.GetRelativePath(root, full);
        return rel != ".." && !rel.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
               && !Path.IsPathRooted(rel);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.VerifyContent,
        Version = SemanticVersion.V1,
        DisplayName = "Verify File Content",
        Description = "Verifies that a file's exact contents match the expected text.",
        CategoryCode = "FILE",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "FILE.Read(scope:UserProfile/Desktop)",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(5),
        MaxTimeout = TimeSpan.FromSeconds(15),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record VerifyContentArgs
{
    public required string Path { get; init; }
    [System.ComponentModel.DataAnnotations.Required(AllowEmptyStrings = true)]
    public required string ExpectedContent { get; init; }
}
