using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-FILE-009 — CreateFile
/// Creates a file with optional content. Creates parent directories if needed.
/// </summary>
public sealed class CreateFileHandler : CapabilityHandlerBase<CreateFileArgs>
{
    public CreateFileHandler(ILogger<CreateFileHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(CreateFileArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (!UserProfilePaths.TryResolveUnderProfile(args.path, out var full, out var err))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope, err!));

        try
        {
            // Create parent directory if it doesn't exist
            var directory = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
                Logger.LogInformation("[CAP-FILE-009] Created parent directory '{Directory}'", directory);
            }

            // Check if file exists and handle overwrite policy
            if (File.Exists(full) && args.overwrite != true)
            {
                return Task.FromResult(CapabilityResult.Failure(
                    CapabilityFailureCause.InvalidValue,
                    $"File already exists: {full}. Set overwrite=true to replace."));
            }

            // Write content to file
            var content = args.content ?? string.Empty;
            File.WriteAllText(full, content);
            sw.Stop();

            Logger.LogInformation("[CAP-FILE-009] Created file '{Path}' ({Size} bytes)", full, content.Length);
            return Task.FromResult(CapabilityResult.Success(
                new { path = full, size = content.Length, overwritten = File.Exists(full) }, sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-FILE-009] Failed to create file '{Path}'", full);
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed));
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.CreateFile,
        Version = SemanticVersion.V1,
        DisplayName = "Create File",
        Description = "Creates a file with optional content. Creates parent directories if needed.",
        CategoryCode = "FILE",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "FILE.Write(scope:UserProfile)",
        IdempotencyClass = IdempotencyClass.NonIdempotent,
        DefaultTimeout = TimeSpan.FromSeconds(10),
        MaxTimeout = TimeSpan.FromSeconds(30),
        SupportsCancellation = false,
        CancellationUnsupportedReason = "Single synchronous write operation.",
        SupportsCompensation = true,
        CompensationCapabilityId = CapabilityId.DeleteFile,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record CreateFileArgs
{
    public required string path { get; init; }
    public string? content { get; init; }
    public bool? overwrite { get; init; }
}
