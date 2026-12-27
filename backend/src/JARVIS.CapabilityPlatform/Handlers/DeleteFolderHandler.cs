using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-FILE-006 — DeleteFolder.
/// Path-scoped to the user profile (Capability Spec §11.4). Rejects symlink roots
/// and paths that escape the profile after GetFullPath.
/// Sends the folder and its contents to the Recycle Bin; never deletes permanently.
/// </summary>
public sealed class DeleteFolderHandler : CapabilityHandlerBase<DeleteFolderArgs>
{
    public DeleteFolderHandler(ILogger<DeleteFolderHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(DeleteFolderArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(args.Path))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "DeleteFolder requires a non-empty 'path'."));

        string full;
        try { full = UserProfilePaths.Normalize(args.Path); }
        catch (Exception ex)
        {
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, ex.Message));
        }

        var profile = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (!IsUnder(full, profile))
        {
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope,
                $"Path '{full}' is outside the user-profile FILE.Write scope."));
        }

        // F18: a missing folder was "Success" and the reply said "Folder deleted."
        if (!Directory.Exists(full))
        {
            sw.Stop();
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                $"I couldn't find the folder {full}.", sw.Elapsed));
        }

        var info = new DirectoryInfo(full);
        if (info.LinkTarget is not null)
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "Refusing to operate on a symbolic-link path (§11.4)."));

        if (UserProfilePaths.IsProtectedFolder(full))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope,
                $"I won't delete {full}: it is one of your main folders."));

        try
        {
            if (args.Recursive == false && info.EnumerateFileSystemInfos().Any())
                return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                    $"The folder {info.Name} is not empty, so I didn't delete it."));

            // F18: a folder was deleted permanently, with everything in it, while a single file
            // went to the Recycle Bin. Both can now be restored.
            var outcome = Recycle(full);
            sw.Stop();
            if (outcome == DeleteFileHandler.RecycleOutcome.Recycled && !Directory.Exists(full))
            {
                Logger.LogInformation("[CAP-FILE-006] sent folder {Path} to the Recycle Bin", full);
                return Task.FromResult(CapabilityResult.Success(new { path = full, deleted = true, existed = true, recycled = true }, sw.Elapsed));
            }
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.Unsupported,
                !Directory.Exists(full)
                    ? $"The folder {info.Name} is gone, but I couldn't confirm that it went to the Recycle Bin."
                    : outcome == DeleteFileHandler.RecycleOutcome.Aborted
                        ? $"I didn't delete {info.Name}: it can't go to the Recycle Bin, so it would have been deleted permanently."
                        : $"I couldn't delete all of {info.Name}. A file in it may be open. Anything already removed is in the Recycle Bin.",
                sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.Unknown, ex.Message));
        }
    }

    /// <summary>Seam for tests; production uses the shell's Recycle Bin operation.</summary>
    internal Func<string, DeleteFileHandler.RecycleOutcome> Recycle { get; init; } = DeleteFileHandler.TryRecycle;

    private static bool IsUnder(string full, string root)
    {
        var rel = Path.GetRelativePath(root, full);
        return rel != ".." && !rel.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
               && !Path.IsPathRooted(rel);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.DeleteFolder,
        Version = SemanticVersion.V1,
        DisplayName = "Delete Folder",
        Description = "Sends a folder under the user profile, with its contents, to the Recycle Bin. Refuses symlink and out-of-scope paths.",
        CategoryCode = "FILE",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.High,
        PermissionScope = "FILE.Write(scope:UserProfile)",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(10),
        MaxTimeout = TimeSpan.FromSeconds(30),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record DeleteFolderArgs
{
    public required string Path { get; init; }
    public bool? Recursive { get; init; }
}
