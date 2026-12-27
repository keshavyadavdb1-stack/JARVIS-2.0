using System.Runtime.InteropServices;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-FILE-004 — DeleteFile. Recycle-bin preferred (SHFileOperation + FOF_ALLOWUNDO).</summary>
public sealed class DeleteFileHandler : CapabilityHandlerBase<DeleteFileArgs>
{
    public DeleteFileHandler(ILogger<DeleteFileHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(DeleteFileArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (!UserProfilePaths.TryResolveUnderProfile(args.Path, out var full, out var err))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope, err!));
        if (!File.Exists(full) && !Directory.Exists(full))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NotFound, $"Not found: {full}"));
        if (Directory.Exists(full) && UserProfilePaths.IsProtectedFolder(full))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope,
                $"I won't delete {full}: it is one of your main folders."));

        var outcome = Recycle(full);
        // F28: the shell reports "done" even when the user declined the permanent-delete
        // warning (aborted) or nothing was removed; trust only what is actually gone.
        if (outcome == RecycleOutcome.Aborted)
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.Unsupported,
                $"I didn't delete {Path.GetFileName(full)}: this drive has no Recycle Bin, so it would have been deleted permanently."));
        var recycled = outcome == RecycleOutcome.Recycled && !File.Exists(full) && !Directory.Exists(full);
        if (!recycled)
        {
            if (args.AllowPermanent == true)
            {
                if (Directory.Exists(full)) Directory.Delete(full, recursive: false);
                else File.Delete(full);
            }
            else
            {
                return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.Unsupported,
                    "Recycle Bin unavailable. Pass allowPermanent=true to permanently delete."));
            }
        }
        sw.Stop();
        return Task.FromResult(CapabilityResult.Success(new { path = full, recycled }, sw.Elapsed));
    }

    internal enum RecycleOutcome { Recycled, Aborted, Failed }

    /// <summary>Seam for tests; production uses the shell's Recycle Bin operation.</summary>
    internal Func<string, RecycleOutcome> Recycle { get; init; } = TryRecycle;

    internal static RecycleOutcome TryRecycle(string path)
    {
        try
        {
            var op = new SHFILEOPSTRUCT
            {
                wFunc = FO_DELETE,
                pFrom = path + "\0\0",
                // F28: without FOF_WANTNUKEWARNING, a drive with no Recycle Bin (e.g. a profile
                // folder redirected to a network share) deletes permanently with no warning.
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI | FOF_WANTNUKEWARNING
            };
            var rc = SHFileOperation(ref op);
            if (op.fAnyOperationsAborted) return RecycleOutcome.Aborted;
            return rc == 0 ? RecycleOutcome.Recycled : RecycleOutcome.Failed;
        }
        catch { return RecycleOutcome.Failed; }
    }

    private const int FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;
    private const ushort FOF_WANTNUKEWARNING = 0x4000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.DeleteFile,
        Version = SemanticVersion.V1,
        DisplayName = "Delete File",
        Description = "Sends a user-profile file to the Recycle Bin. Permanent delete only if explicitly allowed.",
        CategoryCode = "FILE",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.High,
        PermissionScope = "FILE.Delete(scope:UserProfile)",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(10),
        MaxTimeout = TimeSpan.FromSeconds(30),
        SupportsCancellation = false,
        CancellationUnsupportedReason = "Single shell operation.",
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record DeleteFileArgs
{
    public required string Path { get; init; }
    public bool? AllowPermanent { get; init; }
}
