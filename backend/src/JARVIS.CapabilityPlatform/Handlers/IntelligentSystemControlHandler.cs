using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SYS-010 — Intelligent System Control
/// AI-powered natural language system control for files, folders, apps, and system operations.
/// 
/// Understands requests like:
/// - "find my invoice from last month"
/// - "open chrome" 
/// - "show me my pictures folder"
/// - "launch notepad"
/// - "find all pdf files"
/// - "open downloads"
/// 
/// Features:
/// - Real-time search (refreshes every time)
/// - Natural language understanding
/// - Smart app detection (checks registry, PATH, common locations)
/// - File type recognition
/// - Fuzzy matching
/// 
/// Risk: Medium (can launch apps and access files)
/// </summary>
public sealed class IntelligentSystemControlHandler : CapabilityHandlerBase<IntelligentSystemControlArgs>
{
    private static readonly string[] _commonAppPaths = new[]
    {
        @"C:\Program Files",
        @"C:\Program Files (x86)",
        @"D:\Program Files",
        @"D:\Program Files (x86)",
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
        @"C:\Windows\System32",
    };

    private static readonly string[] _searchRoots = new[]
    {
        @"D:\",  // PRIMARY: Always search D:\ drive first
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "OneDrive"),
        @"C:\",  // Also search C:\ drive
    };

    public IntelligentSystemControlHandler(ILogger<IntelligentSystemControlHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(
        IntelligentSystemControlArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var query = args.Query?.Trim() ?? "";

        if (string.IsNullOrWhiteSpace(query))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "Query cannot be empty.");

        Logger.LogInformation("[CAP-SYS-010] Processing: '{Query}'", query);

        try
        {
            // Parse intent from natural language
            var intent = ParseIntent(query);
            Logger.LogDebug("[CAP-SYS-010] Intent: {Intent}, Target: {Target}", intent.Type, intent.Target);

            switch (intent.Type)
            {
                case IntentType.OpenApp:
                    return await LaunchApplication(intent.Target, sw, ct);

                case IntentType.OpenFolder:
                    return await OpenFolder(intent.Target, sw, ct);

                case IntentType.SearchFiles:
                    return await SearchFiles(intent.Target, intent.FileType, sw, ct);

                case IntentType.OpenFile:
                    return await OpenSpecificFile(intent.Target, sw, ct);

                case IntentType.ListFolderContents:
                    return await ListFolderContents(intent.Target, sw, ct);

                default:
                    return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                        "Specify an application, file or folder and the action to perform.", sw.Elapsed);
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-SYS-010] Failed to process query '{Query}'", query);
            return CapabilityResult.Failure(CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed);
        }
    }

    private ParsedIntent ParseIntent(string query)
    {
        var lowerQuery = query.ToLowerInvariant();

        // Explicit disambiguation keywords (PRIORITY 1)
        bool explicitFolder = Regex.IsMatch(lowerQuery, @"\b(?:folder|directory)\b");
        bool explicitFile = Regex.IsMatch(lowerQuery, @"\bfiles?\b");
        bool explicitApp = Regex.IsMatch(lowerQuery, @"\b(?:app|application|program)\b");

        // Extract verb and target
        var verbMatch = Regex.Match(lowerQuery, @"^(open|launch|start|run|show|find|search|locate|go to|navigate to|take me to|look for|where (?:is|are)|list)\s+(.+)");
        
        if (!verbMatch.Success)
        {
            return new ParsedIntent(IntentType.Unknown, query);
        }

        var verb = verbMatch.Groups[1].Value;
        var target = verbMatch.Groups[2].Value.Trim();
        target = target.Replace("my ", "").Replace("the ", "").Trim();

        // === CLASSIFICATION LOGIC (4-PRIORITY SYSTEM) ===

        // PRIORITY 1: Explicit Keywords Override Everything
        if (explicitFolder)
        {
            var cleanTarget = target.Replace("folder", "").Replace("directory", "").Trim();
            return new ParsedIntent(IntentType.OpenFolder, cleanTarget);
        }
        
        if (explicitFile)
        {
            var cleanTarget = target.Replace(" files", "").Replace(" file", "").Trim();
            return new ParsedIntent(IntentType.SearchFiles, cleanTarget, null);
        }
        
        if (explicitApp)
        {
            var cleanTarget = Regex.Replace(target, @"\b(?:app|application|program)\b", "").Trim();
            return new ParsedIntent(IntentType.OpenApp, cleanTarget);
        }

        // PRIORITY 2: Known Folder Names (Special Folders + Common Windows Folders)
        if (IsFolderKeyword(target) || Path.IsPathFullyQualified(target))
        {
            return new ParsedIntent(IntentType.OpenFolder, target);
        }

        // PRIORITY 3: File Extension Detection
        if (Regex.IsMatch(target, @"\.\w{2,5}$")) // Has extension like .pdf, .docx, .txt
        {
            return new ParsedIntent(IntentType.SearchFiles, target, null);
        }

        // PRIORITY 4: Verb Context (Different verbs suggest different intents)
        switch (verb)
        {
            case "show":
            case "go to":
            case "navigate to":
            case "take me to":
                return new ParsedIntent(IntentType.Unknown, target);

            case "find":
            case "search":
            case "locate":
            case "look for":
            case "where is":
            case "where are":
                // These verbs suggest file search (unless folder keyword detected above)
                var fileType = ExtractFileType(target);
                return new ParsedIntent(IntentType.SearchFiles, target.Replace(" files", "").Replace(" file", "").Trim(), fileType);

            case "list":
                // List folder contents
                return new ParsedIntent(IntentType.ListFolderContents, target);

            case "open":
            case "launch":
            case "start":
            case "run":
            default:
                // Ambiguous - try smart classification
                // Check if it looks like an app name (no spaces usually, or known apps)
                if (IsLikelyAppName(target))
                    return new ParsedIntent(IntentType.OpenApp, target);
                
                return new ParsedIntent(IntentType.Unknown, target);
        }
    }

    private bool IsLikelyAppName(string name)
    {
        // Single word names are likely apps
        if (!name.Contains(' '))
            return true;

        // Known app keywords
        var appKeywords = new[] { "chrome", "firefox", "edge", "notepad", "calculator", "paint", 
                                   "word", "excel", "powerpoint", "outlook", "vscode", "teams", 
                                   "discord", "spotify", "zoom", "slack", "code" };
        
        return appKeywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase));
    }

    private string? ExtractFileType(string target)
    {
        if (target.Contains("pdf")) return "pdf";
        if (target.Contains("doc")) return "doc";
        if (target.Contains("xls") || target.Contains("excel") || target.Contains("spreadsheet")) return "excel";
        if (target.Contains("ppt") || target.Contains("powerpoint") || target.Contains("presentation")) return "powerpoint";
        if (target.Contains("image") || target.Contains("picture") || target.Contains("photo") || target.Contains("jpg") || target.Contains("png")) return "image";
        if (target.Contains("video") || target.Contains("mp4") || target.Contains("movie")) return "video";
        if (target.Contains("music") || target.Contains("audio") || target.Contains("mp3") || target.Contains("song")) return "audio";
        return null;
    }

    private bool IsFolderKeyword(string target)
    {
        var keywords = new[] { 
            "desktop", "documents", "downloads", "pictures", "videos", "music", 
            "onedrive", "downloads folder", "my documents", "temp", "temporary",
            "appdata", "program files", "windows", "system", "users", "public",
            "startup", "recent", "favorites", "recyclebin", "recycle bin"
        };
        return keywords.Contains(target, StringComparer.OrdinalIgnoreCase);
    }

    private async Task<CapabilityResult> LaunchApplication(string appName, Stopwatch sw, CancellationToken ct)
    {
        Logger.LogInformation("[CAP-SYS-010] Launching app: '{AppName}'", appName);

        // 1. Try quick alias match first
        var app = FindApplicationQuick(appName);
        
        // 2. If not found, do deep search
        if (app == null)
        {
            Logger.LogDebug("[CAP-SYS-010] Quick match failed, performing deep search...");
            app = await FindApplicationDeep(appName, ct);
        }

        if (app == null)
        {
            sw.Stop();
            return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                $"I couldn't find {appName}. Try checking the name", sw.Elapsed);
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = app,
                UseShellExecute = true
            };

            var process = Process.Start(psi);
            sw.Stop();

            Logger.LogInformation("[CAP-SYS-010] Launched '{App}' PID={Pid}", app, process?.Id);
            
            return CapabilityResult.Success(new
            {
                action = "launched_app",
                app = Path.GetFileNameWithoutExtension(app),
                path = app,
                pid = process?.Id,
                message = $"{Path.GetFileNameWithoutExtension(app)} is open"
            }, sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-SYS-010] Failed to launch '{App}'", app);
            return CapabilityResult.Failure(CapabilityFailureCause.Unknown, 
                $"Failed to launch {app}: {ex.Message}", sw.Elapsed);
        }
    }

    private string? FindApplicationQuick(string appName)
    {
        // Built-in Windows apps
        var builtIn = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["notepad"] = "notepad.exe",
            ["calculator"] = "calc.exe",
            ["paint"] = "mspaint.exe",
            ["cmd"] = "cmd.exe",
            ["powershell"] = "powershell.exe",
            ["terminal"] = "wt.exe",
            ["explorer"] = "explorer.exe",
            ["task manager"] = "taskmgr.exe",
            ["control panel"] = "control.exe",
            ["settings"] = "ms-settings:",
        };

        if (builtIn.TryGetValue(appName, out var exe))
            return exe;

        // Check PATH
        var pathExt = Environment.GetEnvironmentVariable("PATHEXT")?.Split(';') ?? new[] { ".exe", ".cmd", ".bat" };
        var paths = Environment.GetEnvironmentVariable("PATH")?.Split(';') ?? Array.Empty<string>();

        foreach (var path in paths)
        {
            foreach (var ext in pathExt)
            {
                var fullPath = Path.Combine(path, appName + ext);
                if (File.Exists(fullPath))
                    return fullPath;
            }
        }

        return null;
    }

    private async Task<string?> FindApplicationDeep(string appName, CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            // Search common application directories
            var pattern = $"*{appName}*.exe";
            
            foreach (var root in _commonAppPaths.Where(Directory.Exists))
            {
                ct.ThrowIfCancellationRequested();
                
                try
                {
                    var files = Directory.EnumerateFiles(root, pattern, new EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = true,
                        MaxRecursionDepth = 3,  // Don't go too deep
                        MatchCasing = MatchCasing.CaseInsensitive
                    });

                    var match = files.FirstOrDefault(f =>
                        Path.GetFileNameWithoutExtension(f).Contains(appName, StringComparison.OrdinalIgnoreCase));

                    if (match != null)
                        return match;
                }
                catch
                {
                    // Ignore access denied, continue searching
                }
            }

            return null;
        }, ct);
    }

    private async Task<CapabilityResult> OpenFolder(string folderName, Stopwatch sw, CancellationToken ct)
    {
        Logger.LogInformation("[CAP-SYS-010] Opening folder: '{FolderName}'", folderName);

        var expanded = Environment.ExpandEnvironmentVariables(folderName);
        string? path;
        bool hasFixedLocation;
        // A concrete path already names one folder; never remap it by a folder word inside the path.
        if ((Path.IsPathFullyQualified(expanded) || expanded.Contains('\\') || expanded.Contains('/')) && Directory.Exists(expanded))
        {
            path = Path.GetFullPath(expanded);
            hasFixedLocation = true;
        }
        else
        {
            path = ResolveSpecialFolder(folderName);
            hasFixedLocation = path is not null || folderName.Equals("downloads", StringComparison.OrdinalIgnoreCase);
            if (path == null && (folderName.Contains('\\') || folderName.Contains('/')))
            {
                path = expanded;
                hasFixedLocation = true;
            }
        }

        if (path != null && Directory.Exists(path))
        {
            Process.Start("explorer.exe", $"\"{path}\"");
            sw.Stop();

            Logger.LogInformation("[CAP-SYS-010] Opened folder '{Path}'", path);
            
            return CapabilityResult.Success(new
            {
                action = "opened_folder",
                folder = Path.GetFileName(path) ?? path,
                path = path,
                message = $"Opened {Path.GetFileName(path) ?? "folder"}."
            }, sw.Elapsed);
        }

        if (hasFixedLocation)
            return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                $"The requested {folderName} folder is unavailable.", sw.Elapsed);

        // Search for a folder whose location was not specified.
        path = await FindFolderByName(folderName, ct);
        
        if (path != null)
        {
            Process.Start("explorer.exe", $"\"{path}\"");
            sw.Stop();

            return CapabilityResult.Success(new
            {
                action = "opened_folder",
                folder = Path.GetFileName(path),
                path = path,
                message = $"{Path.GetFileName(path)} is open"
            }, sw.Elapsed);
        }

        sw.Stop();
        return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
            $"I couldn't find that folder", sw.Elapsed);
    }

    internal static string? ResolveSpecialFolder(string name)
    {
        var lower = name.ToLowerInvariant();
        
        // Exact mapping with proper Downloads path
        if (lower.Contains("desktop"))
            return Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        if (lower.Contains("document"))
            return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (lower.Contains("download"))
            return ResolveDownloads();
        if (lower.Contains("picture") || lower.Contains("photo"))
            return Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (lower.Contains("video"))
            return Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (lower.Contains("music"))
            return Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);

        return null;
    }

    private static string? ResolveDownloads()
    {
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        var status = SHGetKnownFolderPath(in id, 0, IntPtr.Zero, out var path);
        try { return status == 0 ? System.Runtime.InteropServices.Marshal.PtrToStringUni(path) : null; }
        finally { System.Runtime.InteropServices.Marshal.FreeCoTaskMem(path); }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token, out IntPtr path);

    private async Task<string?> FindFolderByName(string folderName, CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            foreach (var root in _searchRoots.Where(Directory.Exists))
            {
                ct.ThrowIfCancellationRequested();
                
                try
                {
                    var dirs = Directory.EnumerateDirectories(root, "*", new EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = true,
                        MaxRecursionDepth = 3,
                        MatchCasing = MatchCasing.CaseInsensitive
                    });

                    var match = dirs.FirstOrDefault(d =>
                        Path.GetFileName(d).Contains(folderName, StringComparison.OrdinalIgnoreCase));

                    if (match != null)
                        return match;
                }
                catch
                {
                    // Continue searching
                }
            }

            return null;
        }, ct);
    }

    private async Task<CapabilityResult> SearchFiles(string query, string? fileType, Stopwatch sw, CancellationToken ct)
    {
        Logger.LogInformation("[CAP-SYS-010] Searching files: '{Query}', FileType: {FileType}", query, fileType ?? "any");

        var results = new List<FileSearchResult>();
        var extensions = GetExtensionsForFileType(fileType);

        await Task.Run(() =>
        {
            foreach (var root in _searchRoots.Where(Directory.Exists))
            {
                ct.ThrowIfCancellationRequested();
                
                try
                {
                    var files = Directory.EnumerateFiles(root, "*", new EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = true,
                        MaxRecursionDepth = 5,
                        MatchCasing = MatchCasing.CaseInsensitive
                    });

                    foreach (var file in files)
                    {
                        ct.ThrowIfCancellationRequested();
                        
                        var fileName = Path.GetFileName(file);
                        var ext = Path.GetExtension(file).ToLower();

                        // Match query and file type
                        bool matchesQuery = fileName.Contains(query, StringComparison.OrdinalIgnoreCase);
                        bool matchesType = extensions.Length == 0 || extensions.Contains(ext);

                        if (matchesQuery && matchesType)
                        {
                            var fileInfo = new FileInfo(file);
                            results.Add(new FileSearchResult
                            {
                                Path = file,
                                Name = fileName,
                                Size = fileInfo.Length,
                                LastModified = fileInfo.LastWriteTime,
                                IsRecent = fileInfo.LastWriteTime > DateTime.Now.AddDays(-7),
                                // Calculate relevance score for sorting
                                MatchScore = CalculateRelevanceScore(fileName, query, root)
                            });

                            if (results.Count >= 100)  // Collect more, then sort and trim
                                break;
                        }
                    }

                    if (results.Count >= 100)
                        break;
                }
                catch
                {
                    // Continue searching other roots
                }
            }
        }, ct);

        sw.Stop();

        if (results.Count == 0)
        {
            return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                $"I couldn't find any files matching '{query}'", sw.Elapsed);
        }

        // === INTELLIGENT SORTING ===
        // Sort by: 1. Match score, 2. Modified date (recent first)
        var sortedResults = results
            .OrderByDescending(r => r.MatchScore)
            .ThenByDescending(r => r.LastModified)
            .Take(50)  // Limit to top 50 results
            .ToList();

        Logger.LogInformation("[CAP-SYS-010] Found {Count} files, showing top {Top}", results.Count, sortedResults.Count);

        // Format results as readable text
        var sb = new StringBuilder();
        
        if (sortedResults.Count == 1)
        {
            var file = sortedResults[0];
            sb.AppendLine($"Found: {file.Name}");
            sb.AppendLine($"Location: {Path.GetDirectoryName(file.Path)}");
            sb.AppendLine($"Modified: {file.LastModified:yyyy-MM-dd HH:mm}");
        }
        else if (sortedResults.Count <= 5)
        {
            sb.AppendLine($"Found {sortedResults.Count} file{(sortedResults.Count > 1 ? "s" : "")}:");
            foreach (var file in sortedResults)
                sb.AppendLine($"  • {file.Name} - {Path.GetDirectoryName(file.Path)}");
        }
        else
        {
            sb.AppendLine($"Found {results.Count} file{(results.Count > 1 ? "s" : "")}. Top {Math.Min(10, sortedResults.Count)} matches:");
            foreach (var file in sortedResults.Take(10))
                sb.AppendLine($"  • {file.Name}");
        }

        return CapabilityResult.Success(new
        {
            action = "searched_files",
            query = query,
            fileType = fileType,
            totalCount = results.Count,
            showingCount = sortedResults.Count,
            files = sortedResults.Select(r => new 
            { 
                r.Name, 
                r.Path, 
                Size = FormatFileSize(r.Size), 
                Modified = r.LastModified.ToString("yyyy-MM-dd HH:mm"),
                MatchScore = r.MatchScore,
                IsRecent = r.IsRecent
            }),
            message = sb.ToString().TrimEnd()
        }, sw.Elapsed);
    }

    /// <summary>
    /// Calculate match score (0-100) for intelligent sorting.
    /// Higher score = better match
    /// </summary>
    private int CalculateRelevanceScore(string fileName, string query, string searchRoot)
    {
        int score = 0;
        var lowerFileName = fileName.ToLowerInvariant();
        var lowerQuery = query.ToLowerInvariant();

        // EXACT NAME MATCH (highest priority)
        if (lowerFileName.Equals(lowerQuery, StringComparison.OrdinalIgnoreCase))
            score += 100;
        
        // EXACT NAME WITHOUT EXTENSION
        var nameWithoutExt = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
        if (nameWithoutExt.Equals(lowerQuery, StringComparison.OrdinalIgnoreCase))
            score += 90;

        // STARTS WITH QUERY (very relevant)
        if (lowerFileName.StartsWith(lowerQuery))
            score += 50;
        else if (nameWithoutExt.StartsWith(lowerQuery))
            score += 45;

        // CONTAINS QUERY AS WHOLE WORD (better than partial match)
        if (Regex.IsMatch(lowerFileName, $@"\b{Regex.Escape(lowerQuery)}\b"))
            score += 30;

        // CONTAINS QUERY (partial match)
        if (lowerFileName.Contains(lowerQuery))
            score += 10;

        // LOCATION BONUS (prioritize user folders over system folders)
        if (searchRoot.Contains(@"D:\", StringComparison.OrdinalIgnoreCase))
            score += 20;  // D:\ drive files get priority
        else if (searchRoot.Contains("Downloads", StringComparison.OrdinalIgnoreCase))
            score += 15;
        else if (searchRoot.Contains("Documents", StringComparison.OrdinalIgnoreCase))
            score += 12;
        else if (searchRoot.Contains("Desktop", StringComparison.OrdinalIgnoreCase))
            score += 10;
        else if (searchRoot.Contains(@"C:\", StringComparison.OrdinalIgnoreCase))
            score += 5;   // C:\ drive files get lower priority

        // LENGTH PENALTY (shorter names are usually more relevant)
        // Penalize very long filenames (likely system/temp files)
        if (fileName.Length > 50)
            score -= 5;
        else if (fileName.Length < 20)
            score += 5;

        return score;
    }

    private string[] GetExtensionsForFileType(string? fileType)
    {
        if (fileType == null) return Array.Empty<string>();

        return fileType.ToLower() switch
        {
            "image" or "picture" or "photo" => new[] { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".svg" },
            "video" => new[] { ".mp4", ".avi", ".mkv", ".mov", ".wmv", ".flv" },
            "audio" or "music" => new[] { ".mp3", ".wav", ".flac", ".m4a", ".aac", ".wma" },
            "pdf" => new[] { ".pdf" },
            "doc" or "document" => new[] { ".doc", ".docx", ".txt", ".rtf", ".odt" },
            "excel" or "spreadsheet" => new[] { ".xls", ".xlsx", ".csv" },
            "powerpoint" or "presentation" => new[] { ".ppt", ".pptx" },
            _ => Array.Empty<string>()
        };
    }

    private Task<CapabilityResult> OpenSpecificFile(string fileName, Stopwatch sw, CancellationToken ct)
    {
        // Search and open a specific file
        // Implementation similar to SearchFiles but opens the first match
        return SearchFiles(fileName, null, sw, ct);
    }

    private async Task<CapabilityResult> ListFolderContents(string folderName, Stopwatch sw, CancellationToken ct)
    {
        var path = ResolveSpecialFolder(folderName) ?? folderName;
        
        if (!Directory.Exists(path))
        {
            path = await FindFolderByName(folderName, ct);
            if (path == null)
            {
                sw.Stop();
                return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                    $"Folder '{folderName}' not found.", sw.Elapsed);
            }
        }

        var files = Directory.GetFiles(path).Take(20).Select(Path.GetFileName).ToList();
        var folders = Directory.GetDirectories(path).Take(20).Select(Path.GetFileName).ToList();

        sw.Stop();

        var sb = new StringBuilder();
        sb.AppendLine($"Contents of {Path.GetFileName(path)}:");
        sb.AppendLine();
        
        if (folders.Any())
        {
            sb.AppendLine("Folders:");
            foreach (var folder in folders)
                sb.AppendLine($"  📁 {folder}");
            sb.AppendLine();
        }

        if (files.Any())
        {
            sb.AppendLine("Files:");
            foreach (var file in files)
                sb.AppendLine($"  📄 {file}");
        }

        return CapabilityResult.Success(new
        {
            action = "listed_folder",
            path = path,
            folders = folders,
            files = files,
            message = sb.ToString()
        }, sw.Elapsed);
    }

    private string FormatFileSize(long bytes)
    {
        string[] sizes = { "B", "KB", "MB", "GB" };
        double len = bytes;
        int order = 0;
        while (len >= 1024 && order < sizes.Length - 1)
        {
            order++;
            len /= 1024;
        }
        return $"{len:0.##} {sizes[order]}";
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.IntelligentSystemControl,
        Version = SemanticVersion.V1,
        DisplayName = "Intelligent System Control",
        Description = "AI-powered natural language system control for files, folders, apps, and operations.",
        CategoryCode = "SYS",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Medium,
        PermissionScope = "SYS.Control,FILE.Read,PROC.Launch",
        IdempotencyClass = IdempotencyClass.NonIdempotent,
        DefaultTimeout = TimeSpan.FromSeconds(15),
        MaxTimeout = TimeSpan.FromSeconds(30),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Experimental
    };
}

public sealed record IntelligentSystemControlArgs
{
    public required string Query { get; init; }
}

// Note: FileSearchResult is now defined in SearchFilesHandler.cs

enum IntentType
{
    OpenApp,
    OpenFolder,
    SearchFiles,
    OpenFile,
    ListFolderContents,
    Unknown
}

record ParsedIntent(IntentType Type, string Target, string? FileType = null);
