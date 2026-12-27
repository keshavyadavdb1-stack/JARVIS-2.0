using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-SRCH-001 — LocalSearch. Memory + user-profile filenames. No network.</summary>
public sealed class LocalSearchHandler : CapabilityHandlerBase<LocalSearchArgs>
{
    private readonly IMemoryRetrieve _memory;

    public LocalSearchHandler(IMemoryRetrieve memory, ILogger<LocalSearchHandler> logger)
        : base(logger) => _memory = memory;

    protected override async Task<CapabilityResult> ExecuteAsync(LocalSearchArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(args.Query))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "LocalSearch requires 'query'.");

        var mem = await _memory.RetrieveAsync(new MemoryRetrievalQuery
        {
            Query = args.Query,
            SensitivityCeiling = PrivacyTier.Sensitive,
            CorrelationId = CorrelationId.New(),
            Deadline = TimeSpan.FromSeconds(2),
            MaxResults = 8
        }, ct);

        var files = new List<FileSearchResult>();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        
        // IMPROVED: D:\ drive first, then user folders
        var roots = new List<string>();
        
        // 1. D:\ drive (PRIMARY)
        if (Directory.Exists("D:\\"))
            roots.Add("D:\\");
        
        // 2. User folders
        roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
        roots.Add(Path.Combine(profile, "Downloads"));
        
        var pattern = args.Query.Contains('*') ? args.Query : $"*{args.Query}*";
        
        foreach (var root in roots.Where(Directory.Exists))
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var f in Directory.EnumerateFiles(root, pattern,
                             new EnumerationOptions
                             {
                                 RecurseSubdirectories = true,
                                 IgnoreInaccessible = true,
                                 AttributesToSkip = FileAttributes.System | FileAttributes.Hidden,
                                 MaxRecursionDepth = 8  // Performance limit
                             }))
                {
                    var fileInfo = new FileInfo(f);
                    files.Add(new FileSearchResult
                    {
                        Path = f,
                        Name = fileInfo.Name,
                        Size = fileInfo.Length,
                        LastModified = fileInfo.LastWriteTime,
                        IsRecent = fileInfo.LastWriteTime > DateTime.Now.AddDays(-7),
                        MatchScore = CalculateMatchScore(fileInfo.Name, args.Query)
                    });
                    
                    if (files.Count >= 20) break;
                }
            }
            catch { /* ignore inaccessible roots */ }
            if (files.Count >= 20) break;
        }

        // Rank results intelligently
        var rankedFiles = files
            .OrderByDescending(f => f.IsRecent)
            .ThenByDescending(f => f.MatchScore)
            .ThenBy(f => f.Path.Length)
            .Take(15)
            .ToList();

        sw.Stop();
        return CapabilityResult.Success(new
        {
            query = args.Query,
            memoryHits = mem.Candidates.Select(c => new { c.RecordId, c.Content }),
            files = rankedFiles.Select(f => new
            {
                path = f.Path,
                name = f.Name,
                size = FormatFileSize(f.Size),
                modified = f.LastModified.ToString("yyyy-MM-dd HH:mm"),
                isRecent = f.IsRecent
            })
        }, sw.Elapsed);
    }

    private static int CalculateMatchScore(string fileName, string query)
    {
        var nameLower = fileName.ToLowerInvariant();
        var queryLower = query.ToLowerInvariant().Replace("*", "");

        if (nameLower == queryLower) return 100;
        if (nameLower.StartsWith(queryLower)) return 80;
        if (nameLower.Contains(queryLower)) return 60;
        
        return 20;
    }

    private static string FormatFileSize(long bytes)
    {
        string[] sizes = { "B", "KB", "MB", "GB", "TB" };
        double len = bytes;
        int order = 0;
        while (len >= 1024 && order < sizes.Length - 1)
        {
            order++;
            len = len / 1024;
        }
        return $"{len:0.##} {sizes[order]}";
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.LocalSearch,
        Version = SemanticVersion.V1,
        DisplayName = "Local Search",
        Description = "Searches memory and user-profile filenames. Never leaves the machine.",
        CategoryCode = "SRCH",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "SRCH.Local",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(8),
        MaxTimeout = TimeSpan.FromSeconds(20),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record LocalSearchArgs
{
    public required string Query { get; init; }
}
