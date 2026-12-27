using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-FILE-008 — GetFileInfo
/// Retrieves metadata for a file or directory (size, dates, attributes).
/// </summary>
public sealed class GetFileInfoHandler : CapabilityHandlerBase<GetFileInfoArgs>
{
    public GetFileInfoHandler(ILogger<GetFileInfoHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(GetFileInfoArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (!UserProfilePaths.TryResolveUnderProfile(args.path, out var full, out var err))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope, err!));

        try
        {
            if (File.Exists(full))
            {
                var info = new FileInfo(full);
                sw.Stop();

                var result = new FileInfoResult(full, "file", info.CreationTimeUtc, info.LastWriteTimeUtc,
                    info.LastAccessTimeUtc, info.Attributes.ToString(), info.Length, info.IsReadOnly);

                Logger.LogInformation("[CAP-FILE-008] Retrieved info for file '{Path}'", full);
                return Task.FromResult(CapabilityResult.Success(result, sw.Elapsed));
            }
            else if (Directory.Exists(full))
            {
                if (args.SizeRequested == true)
                    return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.Unsupported,
                        "I can report file sizes. Calculating the total size of a folder isn't supported."));
                var info = new DirectoryInfo(full);
                sw.Stop();

                var result = new FileInfoResult(full, "directory", info.CreationTimeUtc,
                    info.LastWriteTimeUtc, info.LastAccessTimeUtc, info.Attributes.ToString());

                Logger.LogInformation("[CAP-FILE-008] Retrieved info for directory '{Path}'", full);
                return Task.FromResult(CapabilityResult.Success(result, sw.Elapsed));
            }
            else
            {
                return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NotFound, $"Not found: {full}"));
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-FILE-008] Failed to get info for '{Path}'", full);
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed));
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.GetFileInfo,
        Version = SemanticVersion.V1,
        DisplayName = "Get File Info",
        Description = "Retrieves metadata for a file or directory (size, dates, attributes).",
        OutputSchema = "{path: string (absolute), type: string, size: number (file only), createdUtc: string, modifiedUtc: string}",
        OutputType = typeof(FileInfoResult),
        CategoryCode = "FILE",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "FILE.Read(scope:UserProfile)",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(5),
        MaxTimeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = false,
        CancellationUnsupportedReason = "Single synchronous operation.",
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

internal sealed record FileInfoResult(string path, string type, DateTime createdUtc, DateTime modifiedUtc,
    DateTime accessedUtc, string attributes,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    long? size = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    bool? isReadOnly = null);

public sealed record GetFileInfoArgs
{
    public bool? SizeRequested { get; init; }
    public required string path { get; init; }
}
