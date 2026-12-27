using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-FILE-007 — OpenFile
/// Opens a file with its default application using the system shell.
/// </summary>
public sealed class OpenFileHandler : CapabilityHandlerBase<OpenFileArgs>
{
    public OpenFileHandler(ILogger<OpenFileHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(OpenFileArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        var path = args.path;
        if (args.searchPath is { } scope)
        {
            var result = ResolveScopedFile(path, scope, ct);
            if (result.Failure is not null)
                return result.Failure;
            path = result.Path!;
        }

        if (!UserProfilePaths.TryResolveUnderProfile(path, out var full, out var err))
            return CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope, err!);

        // A bare name ("notes.txt") is looked up where users keep files, not only in the profile root.
        if (args.searchPath is null && !File.Exists(full) && Path.GetFileName(args.path.Trim().Trim('"', '\'')) == args.path.Trim().Trim('"', '\''))
        {
            var name = Path.GetFileName(full);
            full = new[]
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    Path.Combine(UserProfilePaths.ProfileRoot, "Downloads")
                }
                .Select(dir => Path.Combine(dir, name))
                .FirstOrDefault(File.Exists) ?? full;
        }

        if (!File.Exists(full))
            return CapabilityResult.Failure(CapabilityFailureCause.NotFound, $"File not found: {full}");

        try
        {
            var fileName = Path.GetFileName(full);
            var session = new ListOpenWindowsHandler(NullLogger<ListOpenWindowsHandler>.Instance);
            var before = args.searchPath is not null ? await FindDocumentWindowsAsync(session, fileName, ct) : [];
            ct.ThrowIfCancellationRequested();
            var psi = new ProcessStartInfo
            {
                FileName = full,
                UseShellExecute = true
            };
            using var process = Process.Start(psi);
            if (args.searchPath is not null)
            {
                var window = await WaitForDocumentWindowAsync(session, fileName, before, ct);
                if (window is null && process is null && Path.GetExtension(full).Equals(".csv", StringComparison.OrdinalIgnoreCase))
                {
                    var viewCsv = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"));
                    viewCsv.ArgumentList.Add(full);
                    using var viewer = Process.Start(viewCsv);
                    window = await WaitForDocumentWindowAsync(session, fileName, before, ct);
                }

                if (window is null)
                    return CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                        $"I found {fileName}, but Windows didn't show a document window.", sw.Elapsed);

                Logger.LogInformation("[CAP-FILE-007] Verified document window for '{Path}' in {App}", full, window.ProcessName);
                return CapabilityResult.Success(new { path = full, pid = window.Pid, documentWindowVerified = true }, sw.Elapsed);
            }
            sw.Stop();

            Logger.LogInformation("[CAP-FILE-007] Opened file '{Path}' PID={Pid}", full, process?.Id);
            return CapabilityResult.Success(new { path = full, pid = process?.Id, documentWindowVerified = false }, sw.Elapsed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-FILE-007] Failed to open file '{Path}'", full);
            return CapabilityResult.Failure(CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed);
        }
    }

    private static async Task<WindowInfo[]> FindDocumentWindowsAsync(ListOpenWindowsHandler windows, string fileName, CancellationToken ct)
    {
        var result = await windows.ExecuteAsync(new ListOpenWindowsArgs { Filter = Path.GetFileNameWithoutExtension(fileName) }, ct);
        if (result.OutputPayload is not IEnumerable<WindowInfo> visible)
            return [];

        var stem = Path.GetFileNameWithoutExtension(fileName);
        return visible.Where(window => window.ProcessName is not ("explorer" or "JARVIS.Host") &&
            (window.Title.Equals(fileName, StringComparison.OrdinalIgnoreCase) ||
             window.Title.StartsWith(fileName + " ", StringComparison.OrdinalIgnoreCase) ||
             window.Title.StartsWith(stem + " - ", StringComparison.OrdinalIgnoreCase) ||
             window.Title.EndsWith(" - " + fileName, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    private static async Task<WindowInfo?> WaitForDocumentWindowAsync(ListOpenWindowsHandler windows, string fileName,
        WindowInfo[] before, CancellationToken ct)
    {
        var wait = Stopwatch.StartNew();
        do
        {
            var visible = await FindDocumentWindowsAsync(windows, fileName, ct);
            var opened = visible.FirstOrDefault(window => !before.Any(old => old.Handle == window.Handle && old.Title == window.Title));
            if (opened is not null) return opened;
            await Task.Delay(150, ct);
        } while (wait.Elapsed < TimeSpan.FromSeconds(2));
        return null;
    }

    internal static (string? Path, CapabilityResult? Failure) ResolveScopedFile(string name, string scope, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or "..")
            return (null, CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "What is the exact filename?"));

        var folder = Path.IsPathFullyQualified(scope) ? scope : IntelligentSystemControlHandler.ResolveSpecialFolder(scope);
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return (null, CapabilityResult.Failure(CapabilityFailureCause.NotFound, "The requested folder is unavailable."));
        if (!UserProfilePaths.TryResolveUnderProfile(folder, out var root, out var reason))
            return (null, CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope, reason!));

        try
        {
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
            string? match = null;
            bool ambiguous = false;
            foreach (var candidate in Directory.EnumerateFiles(root, "*", options))
            {
                ct.ThrowIfCancellationRequested();
                if (Path.GetFileName(candidate).Equals(name, StringComparison.OrdinalIgnoreCase))
                    return (candidate, null);
                if (!Path.GetFileNameWithoutExtension(candidate).Equals(name, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (match is not null)
                    ambiguous = true;
                match = candidate;
            }

            if (ambiguous)
                return (null, CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                    $"Several files are named '{name}'. Which filename, including the extension, should I open?"));
            return match is not null ? (match, null) :
                (null, CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                    $"I couldn't find '{name}' in the requested folder. What is the exact filename?"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, CapabilityResult.Failure(CapabilityFailureCause.NotFound, "I couldn't read the requested folder."));
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.OpenFile,
        Version = SemanticVersion.V1,
        DisplayName = "Open File",
        Description = "Opens a file with its default application.",
        CategoryCode = "FILE",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "FILE.Read(scope:UserProfile)",
        IdempotencyClass = IdempotencyClass.NonIdempotent,
        DefaultTimeout = TimeSpan.FromSeconds(8),
        MaxTimeout = TimeSpan.FromSeconds(15),
        SupportsCancellation = false,
        CancellationUnsupportedReason = "Process.Start is synchronous.",
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record OpenFileArgs
{
    public required string path { get; init; }
    public string? searchPath { get; init; }
}
