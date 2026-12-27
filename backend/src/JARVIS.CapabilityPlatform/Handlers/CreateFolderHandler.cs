using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-FILE-005 — CreateFolder.
/// Path-scoped to the user profile (Capability Spec §11.4). Rejects symlink roots
/// and paths that escape the profile after GetFullPath.
/// </summary>
public sealed class CreateFolderHandler : CapabilityHandlerBase<CreateFolderArgs>
{
    public CreateFolderHandler(ILogger<CreateFolderHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(CreateFolderArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(args.Path))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "CreateFolder requires a non-empty 'path'."));

        string full;
        try { full = UserProfilePaths.Normalize(args.Path); }
        catch (Exception ex)
        {
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, ex.Message));
        }

        var profile = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var desktop = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
        if (!IsUnder(full, profile) && !IsUnder(full, desktop))
        {
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope,
                $"Path '{full}' is outside the user-profile/Desktop FILE.Write scope."));
        }

        if (Directory.Exists(full) || File.Exists(full))
        {
            var info = new DirectoryInfo(full);
            if (info.Exists && info.LinkTarget is not null)
                return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                    "Refusing to operate on a symbolic-link path (§11.4)."));

            sw.Stop();
            return Task.FromResult(CapabilityResult.Success(new FolderResult(full, false, true), sw.Elapsed));
        }

        Directory.CreateDirectory(full);
        sw.Stop();
        Logger.LogInformation("[CAP-FILE-005] created folder {Path}", full);
        return Task.FromResult(CapabilityResult.Success(new FolderResult(full, true, false), sw.Elapsed));
    }

    private static bool IsUnder(string full, string root)
    {
        var rel = Path.GetRelativePath(root, full);
        return rel != ".." && !rel.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
               && !Path.IsPathRooted(rel);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.CreateFolder,
        OutputSchema = "{path: string (absolute), created: boolean, existed: boolean}",
        OutputType = typeof(FolderResult),
        Version = SemanticVersion.V1,
        DisplayName = "Create Folder",
        Description = "Creates a folder under the user profile. Refuses symlink and out-of-scope paths.",
        CategoryCode = "FILE",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Medium,
        PermissionScope = "FILE.Write(scope:UserProfile)",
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

internal sealed record FolderResult(string path, bool created, bool existed);

public sealed record CreateFolderArgs
{
    public required string Path { get; init; }
}
