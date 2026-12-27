using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-FILE-002 — ReadFileContent. User-profile scoped, 64 KiB cap.</summary>
public sealed class ReadFileContentHandler : CapabilityHandlerBase<ReadFileContentArgs>
{
    public const int MaxBytes = 64 * 1024;

    public ReadFileContentHandler(ILogger<ReadFileContentHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(ReadFileContentArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(args.Path))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "ReadFileContent requires 'path'.");

        string full;
        try { full = UserProfilePaths.Normalize(args.Path); }
        catch (Exception ex)
        {
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, ex.Message);
        }

        var profile = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var rel = Path.GetRelativePath(profile, full);
        if (rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel))
            return CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope,
                "Path is outside the user-profile FILE.Read scope.");

        if (!File.Exists(full))
            return CapabilityResult.Failure(CapabilityFailureCause.NotFound, $"File not found: {full}");

        var info = new FileInfo(full);
        if (info.LinkTarget is not null)
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "Refusing to read a symbolic link (§11.4).");

        var len = (int)Math.Min(info.Length, MaxBytes);
        var bytes = new byte[len];
        await using var fs = File.OpenRead(full);
        var read = await fs.ReadAsync(bytes.AsMemory(0, len), ct);
        sw.Stop();
        return CapabilityResult.Success(new ReadFileContentResult
        {
            path = full,
            truncated = info.Length > MaxBytes,
            text = System.Text.Encoding.UTF8.GetString(bytes, 0, read)
        }, sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.ReadFileContent,
        Version = SemanticVersion.V1,
        DisplayName = "Read File Content",
        Description = "Reads a text file under the user profile (64 KiB cap). Refuses symlinks.",
        OutputSchema = "{path: string (absolute), truncated: boolean, text: string}",
        OutputType = typeof(ReadFileContentResult),
        CategoryCode = "FILE",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "FILE.Read(scope:UserProfile)",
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

public sealed record ReadFileContentArgs
{
    public required string Path { get; init; }
}

/// <summary>Result payload of CAP-FILE-002; its text field is bindable by AI plans.</summary>
public sealed record ReadFileContentResult
{
    public required string path { get; init; }
    public required bool truncated { get; init; }
    public required string text { get; init; }
}
