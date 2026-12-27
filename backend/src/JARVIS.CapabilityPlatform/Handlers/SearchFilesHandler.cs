using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-FILE-001 — SearchFiles
/// Searches for files matching a query pattern within an authorized scope.
///
/// Risk: Low (read-only, no side effects).
/// Idempotent: yes.
///
/// Argument contract:
///   { "query": string }               — filename pattern (supports * and ?)
///   { "searchPath": string? }         — root path (defaults to user profile)
///   { "maxResults": int? }            — cap on results (default 20, max 100)
///   { "includeHidden": bool? }        — include hidden files (default false)
/// </summary>
public sealed class SearchFilesHandler : CapabilityHandlerBase<SearchFilesArgs>
{
    public SearchFilesHandler(ILogger<SearchFilesHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(
        SearchFilesArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(args.query))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "SearchFiles requires a non-empty 'query'.");

        var searchPath = args.searchPath;
        if (searchPath is not null)
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(searchPath,
                @"^(downloads|documents|desktop|pictures|music|videos)$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                searchPath = IntelligentSystemControlHandler.ResolveSpecialFolder(searchPath);
            if (searchPath is null || !Path.IsPathFullyQualified(searchPath) || !Directory.Exists(searchPath))
                return CapabilityResult.Failure(CapabilityFailureCause.NotFound, "The requested search folder is unavailable.");
            if (!UserProfilePaths.TryResolveUnderProfile(searchPath, out var resolved, out _))
                return CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope,
                    "The requested search folder is outside the user-profile FILE.Read scope.");
            searchPath = resolved;
        }

        var roots = ResolveSearchRoots(searchPath);
        int maxResults = Math.Clamp(args.maxResults ?? 20, 1, 100);

        var results = new List<FileSearchResult>();
        var pattern = NormalizePattern(args.query);

        try
        {
            await Task.Run(() =>
            {
                foreach (var root in roots)
                {
                    if (!Directory.Exists(root))
                    {
                        if (searchPath is not null) throw new DirectoryNotFoundException();
                        continue;
                    }

                    var options = new EnumerationOptions
                    {
                        IgnoreInaccessible      = true,
                        RecurseSubdirectories   = true,
                        AttributesToSkip        = args.includeHidden == true
                                                    ? FileAttributes.System
                                                    : FileAttributes.Hidden | FileAttributes.System,
                        MatchCasing             = MatchCasing.CaseInsensitive,
                        MaxRecursionDepth       = 10  // Limit recursion for performance
                    };
                    options.AttributesToSkip |= FileAttributes.ReparsePoint;

                    foreach (var file in Directory.EnumerateFiles(root, pattern, options))
                    {
                        ct.ThrowIfCancellationRequested();
                        
                        // Collect file info for intelligent ranking
                        var fileInfo = new FileInfo(file);
                        var matchScore = CalculateMatchScore(fileInfo.Name, args.query);
                        var isRecent = fileInfo.LastWriteTime > DateTime.Now.AddDays(-7);
                        
                        results.Add(new FileSearchResult
                        {
                            Path = file,
                            Name = fileInfo.Name,
                            Size = fileInfo.Length,
                            LastModified = fileInfo.LastWriteTime,
                            IsRecent = isRecent,
                            MatchScore = matchScore
                        });
                        
                        // Stop if we have enough results (we'll rank them later)
                        if (results.Count >= maxResults * 2) break;
                    }

                    if (results.Count >= maxResults * 2) break;
                }
            }, ct);

            // INTELLIGENT RANKING:
            // 1. Recent files (modified in last 7 days) ranked higher
            // 2. Better match score (exact match > partial match)
            // 3. Shorter file paths (closer to root)
            // 4. Alphabetical
            // Search roots overlap (Desktop/Documents are also under the profile root),
            // so the same file can be found twice.
            results = results
                .GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            var rankedResults = results
                .OrderByDescending(r => r.IsRecent)           // Recent files first
                .ThenByDescending(r => r.MatchScore)          // Better matches
                .ThenBy(r => r.Path.Length)                   // Shorter paths
                .ThenBy(r => r.Name)                          // Alphabetical
                .Take(maxResults)
                .ToList();

            sw.Stop();
            Logger.LogInformation("[CAP-FILE-001] Search '{Query}' returned {Count} results in {Ms}ms",
                args.query, rankedResults.Count, sw.ElapsedMilliseconds);

            return CapabilityResult.Success(new SearchFilesResult
            {
                Files       = rankedResults.Select(r => r.Path).ToList(),
                FileDetails = rankedResults,
                TotalFound  = results.Count,
                WasTruncated= results.Count >= maxResults,
                SearchPattern = pattern,
                SearchRoots = roots
            }, sw.Elapsed);
        }
        catch (DirectoryNotFoundException) when (searchPath is not null && !Directory.Exists(searchPath))
        {
            return CapabilityResult.Failure(CapabilityFailureCause.NotFound, "The requested search folder is unavailable.");
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            // Return partial results on cancellation
            var partialResults = results.Take(maxResults).Select(r => r.Path).ToList();
            return CapabilityResult.Success(new SearchFilesResult
            {
                Files        = partialResults,
                FileDetails  = results.Take(maxResults).ToList(),
                TotalFound   = results.Count,
                WasTruncated = true,
                SearchPattern= pattern,
                SearchRoots  = roots
            }, sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-FILE-001] File search failed for query '{Query}'", args.query);
            return CapabilityResult.Failure(CapabilityFailureCause.Unknown,
                $"File search error: {ex.Message}", sw.Elapsed);
        }
    }

    /// <summary>
    /// Calculate match quality score (0-100)
    /// Exact match = 100, starts with = 80, contains = 60, fuzzy = 40
    /// </summary>
    private static int CalculateMatchScore(string fileName, string query)
    {
        var nameLower = fileName.ToLowerInvariant();
        var queryLower = query.ToLowerInvariant().Replace("*", "").Replace("?", "");

        // Exact match
        if (nameLower == queryLower)
            return 100;

        // Starts with query
        if (nameLower.StartsWith(queryLower))
            return 80;

        // Contains exact query
        if (nameLower.Contains(queryLower))
            return 60;

        // Fuzzy match (all query chars present in order)
        if (IsFuzzyMatch(nameLower, queryLower))
            return 40;

        // Partial word match
        var nameWords = nameLower.Split(new[] { ' ', '_', '-', '.' }, StringSplitOptions.RemoveEmptyEntries);
        if (nameWords.Any(w => w.StartsWith(queryLower)))
            return 50;

        return 20; // Wildcard matched but low relevance
    }

    /// <summary>
    /// Check if all characters from query appear in fileName in order (fuzzy matching)
    /// </summary>
    private static bool IsFuzzyMatch(string fileName, string query)
    {
        int queryIndex = 0;
        foreach (char c in fileName)
        {
            if (queryIndex < query.Length && c == query[queryIndex])
                queryIndex++;
        }
        return queryIndex == query.Length;
    }

    internal static List<string> ResolveSearchRoots(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return [explicitPath];

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Path.Combine(profile, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)
        };

        return roots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r))
            .Distinct()
            .ToList();
    }

    private static string NormalizePattern(string query)
    {
        // If query has no wildcard treat it as a contains pattern
        if (!query.Contains('*') && !query.Contains('?'))
            return $"*{query}*";
        return query;
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.SearchFiles,
        Version          = SemanticVersion.V1,
        DisplayName      = "Search Files",
        Description      = "Searches for files by name pattern within authorized paths.",
        OutputSchema     = "{Files: string[] (absolute paths), TotalFound: integer, WasTruncated: boolean}",
        OutputType       = typeof(SearchFilesResult),
        CategoryCode     = "FILE",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "FILE.Read(scope:UserProfile)",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(10),
        MaxTimeout       = TimeSpan.FromSeconds(30),
        SupportsCancellation         = true,
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record SearchFilesArgs
{
    public required string query       { get; init; }
    public string?   searchPath        { get; init; }
    public int?      maxResults        { get; init; }
    public bool?     includeHidden     { get; init; }
}

public sealed record SearchFilesResult
{
    public required IReadOnlyList<string> Files     { get; init; }
    public required IReadOnlyList<FileSearchResult> FileDetails { get; init; }
    public required int    TotalFound               { get; init; }
    public required bool   WasTruncated             { get; init; }
    public required string SearchPattern            { get; init; }
    public required IReadOnlyList<string> SearchRoots { get; init; }
}

public sealed record FileSearchResult
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required long Size { get; init; }
    public required DateTime LastModified { get; init; }
    public required bool IsRecent { get; init; }
    public required int MatchScore { get; init; }
}

