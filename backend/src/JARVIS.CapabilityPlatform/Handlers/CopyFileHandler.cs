using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-FILE-011 — CopyFile
/// Copies a file or directory. Supports recursive directory copying.
/// </summary>
public sealed class CopyFileHandler : CapabilityHandlerBase<CopyFileArgs>
{
    public CopyFileHandler(ILogger<CopyFileHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(CopyFileArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Validate source path
        if (!UserProfilePaths.TryResolveUnderProfile(args.sourcePath, out var fullSource, out var err))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope, err!));

        // Validate destination path
        if (!UserProfilePaths.TryResolveUnderProfile(args.destinationPath, out var fullDest, out var errDest))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope, errDest!));

        try
        {
            // Check if source exists
            bool isFile = File.Exists(fullSource);
            bool isDirectory = Directory.Exists(fullSource);

            if (!isFile && !isDirectory)
                return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NotFound, $"Not found: {fullSource}"));

            if (isFile)
            {
                // "copy a.txt to Documents": an existing folder is the target directory.
                if (Directory.Exists(fullDest))
                    fullDest = Path.Combine(fullDest, Path.GetFileName(fullSource));

                // Check if destination exists
                if (File.Exists(fullDest) && args.overwrite != true)
                {
                    return Task.FromResult(CapabilityResult.Failure(
                        CapabilityFailureCause.InvalidValue,
                        $"Destination file already exists: {fullDest}. Set overwrite=true to replace."));
                }

                // Create destination directory if needed
                var destDir = Path.GetDirectoryName(fullDest);
                if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                    Directory.CreateDirectory(destDir);

                // Copy file
                File.Copy(fullSource, fullDest, args.overwrite ?? false);
                sw.Stop();

                var size = new FileInfo(fullDest).Length;
                Logger.LogInformation("[CAP-FILE-011] Copied file '{Source}' to '{Dest}' ({Size} bytes)", 
                    fullSource, fullDest, size);
                return Task.FromResult(CapabilityResult.Success(
                    new { sourcePath = fullSource, destinationPath = fullDest, type = "file", size }, sw.Elapsed));
            }
            else
            {
                // Check if destination exists
                if (Directory.Exists(fullDest) && args.overwrite != true)
                {
                    return Task.FromResult(CapabilityResult.Failure(
                        CapabilityFailureCause.InvalidValue,
                        $"Destination directory already exists: {fullDest}. Set overwrite=true to replace."));
                }

                // Copy directory recursively
                CopyDirectory(fullSource, fullDest, args.overwrite ?? false);
                sw.Stop();

                Logger.LogInformation("[CAP-FILE-011] Copied directory '{Source}' to '{Dest}'", fullSource, fullDest);
                return Task.FromResult(CapabilityResult.Success(
                    new { sourcePath = fullSource, destinationPath = fullDest, type = "directory" }, sw.Elapsed));
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-FILE-011] Failed to copy '{Source}' to '{Dest}'", fullSource, fullDest);
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed));
        }
    }

    /// <summary>
    /// Recursively copies a directory and all its contents.
    /// </summary>
    private static void CopyDirectory(string sourceDir, string destDir, bool overwrite)
    {
        // Create destination directory
        Directory.CreateDirectory(destDir);

        // Copy all files
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var fileName = Path.GetFileName(file);
            var destFile = Path.Combine(destDir, fileName);
            File.Copy(file, destFile, overwrite);
        }

        // Copy all subdirectories recursively
        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            var dirName = Path.GetFileName(dir);
            var destSubDir = Path.Combine(destDir, dirName);
            CopyDirectory(dir, destSubDir, overwrite);
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.CopyFile,
        Version = SemanticVersion.V1,
        DisplayName = "Copy File",
        Description = "Copies a file or directory. Supports recursive directory copying.",
        CategoryCode = "FILE",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "FILE.Write(scope:UserProfile)",
        IdempotencyClass = IdempotencyClass.NonIdempotent,
        DefaultTimeout = TimeSpan.FromSeconds(30),
        MaxTimeout = TimeSpan.FromMinutes(5),
        SupportsCancellation = false,
        CancellationUnsupportedReason = "Recursive copy operation cannot be safely cancelled mid-operation.",
        SupportsCompensation = true,
        CompensationCapabilityId = CapabilityId.DeleteFile,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record CopyFileArgs
{
    public required string sourcePath { get; init; }
    public required string destinationPath { get; init; }
    public bool? overwrite { get; init; }
}
