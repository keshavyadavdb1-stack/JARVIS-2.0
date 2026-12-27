namespace JARVIS.CapabilityPlatform.Handlers;

internal static class UserProfilePaths
{
    public static string ProfileRoot =>
        Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public static bool TryResolveUnderProfile(string raw, out string full, out string? error)
    {
        full = "";
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Path is required.";
            return false;
        }
        
        try { full = Normalize(raw); }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        var desktop = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
        bool underProfile = IsUnder(full, ProfileRoot);
        bool underDesktop = IsUnder(full, desktop);
        if (!underProfile && !underDesktop)
        {
            error = $"Path '{full}' is outside the user-profile/Desktop FILE scope.";
            return false;
        }

        var info = new FileInfo(full);
        if (info.LinkTarget is not null || (Directory.Exists(full) && new DirectoryInfo(full).LinkTarget is not null))
        {
            error = "Refusing to operate on a symbolic-link path (§11.4).";
            return false;
        }
        return true;
    }

    /// <summary>The profile itself, and the folders Windows keeps in it, hold everything the user has.</summary>
    public static bool IsProtectedFolder(string full)
    {
        Environment.SpecialFolder[] known =
        [
            Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyDocuments,
            Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyVideos,
            Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData
        ];
        // A folder that contains one of them (AppData, OneDrive) takes it along.
        return known.Select(Environment.GetFolderPath).Where(p => p.Length > 0).Append(Path.Combine(ProfileRoot, "Downloads"))
            .Any(p => IsUnder(Path.GetFullPath(p), full));
    }

    private static Environment.SpecialFolder? MapLocationToSpecialFolder(string location)
    {
        return location switch
        {
            "desktop" => Environment.SpecialFolder.Desktop,
            "documents" or "document" or "docs" => Environment.SpecialFolder.MyDocuments,
            "pictures" or "picture" or "photos" => Environment.SpecialFolder.MyPictures,
            "music" => Environment.SpecialFolder.MyMusic,
            "videos" or "video" => Environment.SpecialFolder.MyVideos,
            _ => null
        };
    }
    
    private static string GetSpecialFolderPath(string location)
    {
        // Handle Downloads separately since it doesn't have a SpecialFolder enum
        if (location == "downloads" || location == "download")
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
        
        var folder = MapLocationToSpecialFolder(location);
        return folder.HasValue ? Environment.GetFolderPath(folder.Value) : string.Empty;
    }
    
    private static bool IsUnder(string full, string root)
    {
        var rel = Path.GetRelativePath(root, full);
        return rel != ".." && !rel.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
               && !Path.IsPathRooted(rel);
    }
/// <summary>
    /// Turns a spoken/AI path into an absolute path: honours location hints
    /// ("notes.txt in the JarvisTest folder on my desktop"), a leading special-folder
    /// segment ("Desktop\JarvisTest\notes.txt"), and resolves any other relative path
    /// against the user profile — never against the process working directory.
    /// Scope checks remain the caller's responsibility.
    /// </summary>
    public static string Normalize(string raw)
    {
        // AI-produced paths can contain variables such as %USERPROFILE%.
        var expanded = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"', '\'').Trim());
        var processed = ParseLocationHints(expanded);
        return Path.GetFullPath(processed, ProfileRoot);
    }

    private static readonly System.Text.RegularExpressions.Regex HintSplit =
        new(@"\s+(?:in|on|from|inside|under|within)\s+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static string CleanSegment(string segment)
    {
        var s = segment.Trim();
        s = System.Text.RegularExpressions.Regex.Replace(s,
            @"^(?:(?:for|of|about)\s+)?(?:(?:the|my|a)\s+)?(?:(?:file|folder|directory)\s+)?(?:(?:called|named)\s+)?", "",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+(?:folder|directory|dir)$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return s.Trim();
    }

    private static string ParseLocationHints(string raw)
    {
        if (Path.IsPathRooted(raw)) return raw;

        // "X in the Y folder on my desktop" → segments [X, Y, desktop], outermost last.
        var segments = HintSplit.Split(raw).Select(CleanSegment).Where(x => x.Length > 0).ToList();
        if (segments.Count >= 2)
        {
            var outer = segments[^1];
            var basePath = GetSpecialFolderPath(outer.ToLowerInvariant());
            int folderEnd = segments.Count - 1;
            if (string.IsNullOrEmpty(basePath))
            {
                // Outermost hint is not a known location: accept an absolute folder,
                // or an existing folder of that name on the Desktop / in Documents /
                // in the profile root. Otherwise the hint is not a location at all.
                basePath = Path.IsPathRooted(outer) ? outer : FindExistingFolder(outer);
                if (basePath == null) return ResolveLeadingSpecialFolder(CleanSegment(raw));
            }
            var parts = new List<string> { basePath };
            for (int i = folderEnd - 1; i >= 1; i--) parts.Add(segments[i]);
            parts.Add(segments[0]);
            return Path.Combine(parts.ToArray());
        }

        return ResolveLeadingSpecialFolder(segments.Count == 1 ? segments[0] : raw);
    }

    private static string? FindExistingFolder(string name)
    {
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                     Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                     ProfileRoot
                 })
        {
            var candidate = Path.Combine(root, name);
            if (Directory.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>"Documents", "Desktop\X\y.txt" or "desktop/x" → the real special folder.</summary>
    private static string ResolveLeadingSpecialFolder(string raw)
    {
        var whole = GetSpecialFolderPath(raw.ToLowerInvariant());
        if (!string.IsNullOrEmpty(whole)) return whole;

        var parts = raw.Split(new[] { '\\', '/' }, 2);
        if (parts.Length == 2)
        {
            var folder = GetSpecialFolderPath(CleanSegment(parts[0]).ToLowerInvariant());
            if (!string.IsNullOrEmpty(folder)) return Path.Combine(folder, parts[1]);
        }
        return raw;
    }
}
