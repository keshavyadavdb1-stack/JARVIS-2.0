using System.Text.RegularExpressions;

namespace JARVIS.Understanding;

/// <summary>
/// Extracts named entities from natural language command text.
/// Used by DeterministicCommandMatcher to build the argument dictionary.
///
/// Entity types extracted:
///   Number      — "50", "two", "half"
///   Percentage  — "50%", "50 percent"
///   AppName     — quoted app name or after "open"/"launch"/"close"
///   FileName    — quoted filename or file pattern ("*.pdf", "report.docx")
///   WindowTitle — text after "focus"/"switch to"/"bring up"
///   Time        — delegated to NaturalLanguageTimeParser
///   Duration    — "for 2 hours", "for 30 minutes"
///   State       — power states, toggle states
/// </summary>
public static class EntityExtractor
{
    private static readonly Dictionary<string, string> _locationPathCache = InitializeLocationCache();

    private static Dictionary<string, string> InitializeLocationCache()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["desktop"] = Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            ["documents"] = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            ["downloads"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            ["pictures"] = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            ["music"] = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            ["videos"] = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)
        };
        return map;
    }

    /// <summary>Full path of a well-known folder ("desktop", "documents", ...).</summary>
    internal static string KnownFolder(string name) => _locationPathCache[name];

    private static readonly Dictionary<string, double> _wordNumbers =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4,
            ["five"] = 5, ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9,
            ["ten"] = 10, ["fifteen"] = 15, ["twenty"] = 20, ["thirty"] = 30,
            ["forty"] = 40, ["fifty"] = 50, ["sixty"] = 60, ["seventy"] = 70,
            ["eighty"] = 80, ["ninety"] = 90, ["hundred"] = 100,
            ["half"] = 50, ["quarter"] = 25, ["maximum"] = 100, ["max"] = 100,
            ["minimum"] = 0, ["min"] = 0, ["full"] = 100, ["mute"] = 0, ["silent"] = 0
        };

    /// <summary>
    /// Extract a numeric level from text, as it was said: "900" is not turned into 100 here, so the
    /// capability's own 0-100 limit refuses it instead of something else being set.
    /// Returns null if no number found.
    /// </summary>
    public static double? ExtractLevel(string text)
    {
        // Percentage: "50%", "50 percent"
        var pctMatch = Regex.Match(text, @"(\d+(?:\.\d+)?)\s*(?:%|percent(?:age)?)", RegexOptions.IgnoreCase);
        if (pctMatch.Success && double.TryParse(pctMatch.Groups[1].Value, out var pct))
            return pct;

        // Plain number: "50", "75"
        var numMatch = Regex.Match(text, @"\b(\d+(?:\.\d+)?)\b");
        if (numMatch.Success && double.TryParse(numMatch.Groups[1].Value, out var num))
            return num;

        // Word number: "fifty", "half"
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (_wordNumbers.TryGetValue(word.Trim('.', ','), out var val))
                return val;
        }

        // Delta: "up", "down", "louder", "quieter", "higher", "lower"
        var lower = text.ToLowerInvariant();
        if (lower.Contains("up") || lower.Contains("louder") || lower.Contains("higher"))
            return null; // Caller handles as delta
        if (lower.Contains("down") || lower.Contains("quieter") || lower.Contains("lower"))
            return null;

        return null;
    }

    /// <summary>
    /// A relative change stated with a number: "up by 10", "down 20", "increase by 15%",
    /// and with the object in between, "increase volume by 10", "lower the brightness by 20%".
    /// Returns null when no numeric delta is stated (a bare number is a level, not a delta).
    /// </summary>
    public static double? ExtractExplicitDelta(string text)
    {
        const string obj = @"(?:\s+(?:the\s+)?(?:volume|sound|audio|brightness|screen(?:\s+brightness)?|it)\s+by)?";
        var upMatch = Regex.Match(text,
            @"\b(?:up|increase|raise|higher|louder|brighter)" + obj + @"\s+(?:by\s+)?(\d+(?:\.\d+)?)\s*%?",
            RegexOptions.IgnoreCase);
        if (upMatch.Success && double.TryParse(upMatch.Groups[1].Value, out var up))
            return up;

        var downMatch = Regex.Match(text,
            @"\b(?:down|decrease|lower|reduce|quieter|dimmer|darker)" + obj + @"\s+(?:by\s+)?(\d+(?:\.\d+)?)\s*%?",
            RegexOptions.IgnoreCase);
        if (downMatch.Success && double.TryParse(downMatch.Groups[1].Value, out var down))
            return -down;

        return null;
    }

    /// <summary>Extract a relative delta (+/-) from text. Returns null if not found.</summary>
    public static double? ExtractDelta(string text)
    {
        var lower = text.ToLowerInvariant();

        // "up by 10", "down 20", "increase by 15%", "increase volume by 10"
        if (ExtractExplicitDelta(text) is double explicitDelta)
            return explicitDelta;

        // Simple directional
        if (lower.Contains("up") || lower.Contains("louder") || lower.Contains("brighter"))
            return +10;
        if (lower.Contains("down") || lower.Contains("quieter") || lower.Contains("dimmer"))
            return -10;

        return null;
    }

    /// <summary>
    /// Extract folder path with special handling for "from/on/in <location>" patterns.
    /// Converts common locations (desktop, documents) to full paths.
    /// </summary>
    public static string ExtractFolderPath(string text, params string[] removeKeywords)
    {
        var lower = text.ToLowerInvariant();
        
        // Extract base name and location
        var extracted = ExtractStringArg(text, removeKeywords);
        if (extracted.Length == 0) return extracted;
        
        // Check for "from/on/in <location>" pattern using cached paths
        foreach (var (locName, locPath) in _locationPathCache)
        {
            var patterns = new[] { $"from {locName}", $"on {locName}", $"in {locName}", $"from the {locName}", $"on the {locName}", $"in the {locName}" };
            foreach (var pattern in patterns)
            {
                if (lower.Contains(pattern))
                {
                    // Extract folder name before the location pattern
                    var idx = lower.IndexOf(pattern, StringComparison.Ordinal);
                    var folderName = extracted;
                    if (idx > 0)
                    {
                        // Remove the location part from extracted name
                        folderName = extracted.Replace(pattern, "", StringComparison.OrdinalIgnoreCase)
                                             .Replace(locName, "", StringComparison.OrdinalIgnoreCase)
                                             .Trim();
                    }
                    
                    // A location alone ("delete folder on desktop") names no folder: never the location itself.
                    if (folderName.Trim() is "" or "on" or "in" or "from") return string.Empty;

                    // Combine location path with folder name
                    return Path.Combine(locPath, folderName.Trim());
                }
            }
        }
        
        // No location pattern found, return as-is (might be full path or relative)
        return extracted;
    }

        /// <summary>
        /// Extract a quoted or tail string after a given set of keywords.
        /// Priority: quoted text > text after last keyword.
        /// Strips common prepositions (on, to, the, a, an) from the result.
        /// Empty when a keyword matched and nothing follows it: the command named no argument, and the
        /// sentence itself is never one ("bring it into focus" searched for a window of that title).
        /// </summary>
        public static string ExtractStringArg(string text, params string[] removeKeywords)
        {
            // Prefer double-quoted content
            var quoted = Regex.Match(text, "\"([^\"]+)\"");
            if (quoted.Success) return quoted.Groups[1].Value.Trim();

            // Prefer single-quoted content
            var singleQuoted = Regex.Match(text, "'([^']+)'");
            if (singleQuoted.Success) return singleQuoted.Groups[1].Value.Trim();

            // Take everything after the longest matching keyword
            var lower = text.ToLowerInvariant();
            string? best = null;
            foreach (var kw in removeKeywords.OrderByDescending(k => k.Length))
            {
                var idx = lower.IndexOf(kw.ToLowerInvariant(), StringComparison.Ordinal);
                if (idx < 0) continue;
                // The longest keyword that matches wins ("copy file x" -> "x", not "file x")
                best = text[(idx + kw.Length)..].Trim();
                break;
            }
            
            var result = best ?? text.Trim();
            if (Regex.IsMatch(result, @"^[.!?\s]*$")) return string.Empty;
            
            // Strip common prepositions and articles from the beginning
            result = Regex.Replace(result, @"^(?:on|to|the|a|an)\s+", "", RegexOptions.IgnoreCase).Trim();
            
            return result;
        }

    /// <summary>
    /// Extract a GUID from text if present.
    /// Returns null if no valid GUID found.
    /// </summary>
    public static Guid? ExtractGuid(string text)
    {
        var guidPattern = @"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b";
        var match = Regex.Match(text, guidPattern);
        if (match.Success && Guid.TryParse(match.Value, out var guid))
            return guid;
        return null;
    }

    /// <summary>
    /// Extract snooze duration in minutes from text.
    /// Handles: "5 minutes", "10 mins", "1 hour", "half an hour", "an hour"
    /// Returns null if no duration found.
    /// </summary>
    public static double? ExtractSnoozeMinutes(string text)
    {
        var lower = text.ToLowerInvariant();
        
        // "for X minutes/mins"
        var minMatch = Regex.Match(lower, @"for\s+(\d+(?:\.\d+)?)\s*(?:minutes?|mins?)");
        if (minMatch.Success && double.TryParse(minMatch.Groups[1].Value, out var mins))
            return mins;
        
        // "for X hours/hrs"
        var hrMatch = Regex.Match(lower, @"for\s+(\d+(?:\.\d+)?)\s*(?:hours?|hrs?)");
        if (hrMatch.Success && double.TryParse(hrMatch.Groups[1].Value, out var hrs))
            return hrs * 60;
        
        // "half an hour" / "half hour"
        if (lower.Contains("half an hour") || lower.Contains("half hour"))
            return 30;
        
        // "an hour" / "one hour"
        if (lower.Contains("an hour") || lower.Contains("one hour"))
            return 60;
        
        // "quarter hour" / "15 minutes"
        if (lower.Contains("quarter hour") || lower.Contains("quarter of an hour"))
            return 15;
        
        return null;
    }

    /// <summary>
    /// Extract file search pattern. Handles wildcards and common extensions.
    /// </summary>
    public static string ExtractFilePattern(string text)
    {
        // Explicit wildcard: "*.pdf", "report*.docx"
        var wildcard = Regex.Match(text, @"\*\.[a-z0-9]+|\w+\*\w*", RegexOptions.IgnoreCase);
        if (wildcard.Success) return wildcard.Value;

        // Extension filter: "pdf files", "docx documents", "excel sheets"
        var extMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["pdf"] = "*.pdf",  ["word"] = "*.docx", ["excel"] = "*.xlsx",
            ["powerpoint"] = "*.pptx", ["image"] = "*.jpg", ["photo"] = "*.jpg",
            ["video"] = "*.mp4", ["audio"] = "*.mp3", ["text"] = "*.txt",
            ["zip"] = "*.zip",  ["csv"] = "*.csv",   ["python"] = "*.py",
            ["code"] = "*.cs",  ["script"] = "*.ps1"
        };

        foreach (var (keyword, pattern) in extMap)
        {
            if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return pattern;
        }

        // BUG-016 FIX: Better handling of "find my X files" patterns
        // Strip possessives and common words before extracting query
        var cleaned = text
            .Replace(" my ", " ", StringComparison.OrdinalIgnoreCase)
            .Replace(" the ", " ", StringComparison.OrdinalIgnoreCase);
        
        // Fall through: extract after keyword, wrap in wildcard
        var query = ExtractStringArg(cleaned,
            "search for files", "search for", "find files", "find file",
            "search files", "look for", "find");

        return string.IsNullOrWhiteSpace(query) ? "*" : $"*{query}*";
    }

    /// <summary>Extract the reminder message and time from a natural language reminder request.</summary>
    public static (string Message, string? FireAtUtc, double? DelayMinutes, string? RecurrenceType, string? RecurrenceCron) ExtractReminderComponents(
        string text)
    {
        var (fireAt, cleanMessage, recurrenceType, recurrenceCron) = NaturalLanguageTimeParser.ExtractReminderTime(text);

        double? delayMinutes = null;
        string? fireAtUtc   = null;

        if (fireAt.HasValue)
        {
            var now = DateTimeOffset.UtcNow;
            if (fireAt.Value > now)
                fireAtUtc = fireAt.Value.ToString("O");
        }

        // Fallback: extract delay directly if NLP didn't produce a future absolute time
        if (fireAtUtc is null && recurrenceType is null)
        {
            // Seconds
            var secMatch = Regex.Match(text,
                @"\bin\s+(\d+(?:\.\d+)?)\s*s(?:ec(?:ond)?s?)?\b",
                RegexOptions.IgnoreCase);
            if (secMatch.Success && double.TryParse(secMatch.Groups[1].Value, out var ds))
                delayMinutes = ds / 60.0;

            // Minutes
            if (delayMinutes is null)
            {
                var minMatch = Regex.Match(text,
                    @"\bin\s+(\d+(?:\.\d+)?)\s*(?:min(?:ute)?s?|mins?)\b",
                    RegexOptions.IgnoreCase);
                if (minMatch.Success && double.TryParse(minMatch.Groups[1].Value, out var dm))
                    delayMinutes = dm;
            }

            // Hours
            if (delayMinutes is null)
            {
                var hourMatch = Regex.Match(text,
                    @"\bin\s+(\d+(?:\.\d+)?)\s*h(?:ours?|rs?)?\b",
                    RegexOptions.IgnoreCase);
                if (hourMatch.Success && double.TryParse(hourMatch.Groups[1].Value, out var dh))
                    delayMinutes = dh * 60.0;
            }

            // Days
            if (delayMinutes is null)
            {
                var dayMatch = Regex.Match(text,
                    @"\bin\s+(\d+)\s*days?\b", RegexOptions.IgnoreCase);
                if (dayMatch.Success && int.TryParse(dayMatch.Groups[1].Value, out var dd))
                    delayMinutes = dd * 1440.0;
            }

            // Weeks
            if (delayMinutes is null)
            {
                var weekMatch = Regex.Match(text,
                    @"\bin\s+(\d+)\s*weeks?\b", RegexOptions.IgnoreCase);
                if (weekMatch.Success && int.TryParse(weekMatch.Groups[1].Value, out var dw))
                    delayMinutes = dw * 10080.0;
            }
        }

        return (cleanMessage.Length > 0 ? cleanMessage : text, fireAtUtc, delayMinutes, recurrenceType, recurrenceCron);
    }

    /// <summary>Extract delay minutes from text as a fallback when NLP doesn't produce a future absolute time.</summary>
    public static double? ExtractDelayMinutes(string text)
    {
        var lower = text.ToLowerInvariant();

        // Seconds
        var secMatch = Regex.Match(lower, @"\bin\s+(\d+(?:\.\d+)?)\s*s(?:ec(?:ond)?s?)?\b", RegexOptions.IgnoreCase);
        if (secMatch.Success && double.TryParse(secMatch.Groups[1].Value, out var ds))
            return ds / 60.0;

        // Minutes
        var minMatch = Regex.Match(lower, @"\bin\s+(\d+(?:\.\d+)?)\s*(?:min(?:ute)?s?|mins?)\b", RegexOptions.IgnoreCase);
        if (minMatch.Success && double.TryParse(minMatch.Groups[1].Value, out var dm))
            return dm;

        // Hours
        var hourMatch = Regex.Match(lower, @"\bin\s+(\d+(?:\.\d+)?)\s*h(?:ours?|rs?)?\b", RegexOptions.IgnoreCase);
        if (hourMatch.Success && double.TryParse(hourMatch.Groups[1].Value, out var dh))
            return dh * 60.0;

        // Days
        var dayMatch = Regex.Match(lower, @"\bin\s+(\d+)\s*days?\b", RegexOptions.IgnoreCase);
        if (dayMatch.Success && int.TryParse(dayMatch.Groups[1].Value, out var dd))
            return dd * 1440.0;

        // Weeks
        var weekMatch = Regex.Match(lower, @"\bin\s+(\d+)\s*weeks?\b", RegexOptions.IgnoreCase);
        if (weekMatch.Success && int.TryParse(weekMatch.Groups[1].Value, out var dw))
            return dw * 10080.0;

        return null;
    }

    /// <summary>Extract process name from "kill/close/terminate X" commands.</summary>
    public static string ExtractProcessName(string text)
    {
        // Remove leading verb
        // "force close X" / "forcefully quit X" name X just like "close X".
        var clean = Regex.Replace(text.Trim().TrimEnd('.', '!', '?'),
            @"^(?:force(?:fully)?\s+)?(?:kill|close|quit|exit|terminate|end|stop)(?:\s+(?:the|a|an))?\s+(?:process\s+)?",
            string.Empty, RegexOptions.IgnoreCase).Trim();

        // BUG-008 FIX: Strip stop words from the beginning if still present
        clean = Regex.Replace(clean,
            @"^(?:the|a|an)\s+",
            string.Empty, RegexOptions.IgnoreCase).Trim();

        // Remove trailing noise
        clean = Regex.Replace(clean,
            @"\s+(?:process|app|application|program|window)s?$",
            string.Empty, RegexOptions.IgnoreCase).Trim();

        return clean;
    }

    /// <summary>
    /// Extract URL from text. Auto-adds https:// if missing.
    /// Handles: "open website google.com", "go to youtube.com", "navigate to https://github.com"
    /// </summary>
    public static string ExtractUrl(string text)
    {
        // First check for explicit URLs with protocol
        var urlMatch = Regex.Match(text, @"https?://[^\s]+", RegexOptions.IgnoreCase);
        if (urlMatch.Success)
            return urlMatch.Value.TrimEnd('.', ',', '!', '?');

        // Extract domain-like patterns (domain.com, subdomain.domain.com)
        var domainMatch = Regex.Match(text, 
            @"\b(?:www\.)?([a-z0-9][-a-z0-9]*\.)+[a-z]{2,}\b(?:/[^\s]*)?", 
            RegexOptions.IgnoreCase);
        
        if (domainMatch.Success)
        {
            var url = domainMatch.Value.TrimEnd('.', ',', '!', '?');
            // Auto-add https:// if missing
            return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || 
                   url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? url
                : $"https://{url}";
        }

        // Try extracting after keywords
        var afterKeyword = ExtractStringArg(text, 
            "open website", "go to", "browse to", "visit", "navigate to", 
            "open", "goto", "website");
        
        // Smart TLD completion for common single-word domains
        // This handles "go to youtube" -> "https://youtube.com"
        if (!string.IsNullOrWhiteSpace(afterKeyword))
        {
            // Remove common words that aren't part of URL
            var cleanKeyword = Regex.Replace(afterKeyword, 
                @"^(?:the\s+)?(?:website\s+)?(?:page\s+)?", 
                "", RegexOptions.IgnoreCase).Trim();
            
            // Check if it's a single word (no dots, no spaces)
            var words = cleanKeyword.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 1)
            {
                var singleWord = words[0].ToLowerInvariant();
                
                // Common domain mappings for top 20 sites
                var commonDomains = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["youtube"] = "youtube.com",
                    ["google"] = "google.com",
                    ["github"] = "github.com",
                    ["stackoverflow"] = "stackoverflow.com",
                    ["twitter"] = "twitter.com",
                    ["facebook"] = "facebook.com",
                    ["linkedin"] = "linkedin.com",
                    ["reddit"] = "reddit.com",
                    ["amazon"] = "amazon.com",
                    ["netflix"] = "netflix.com",
                    ["microsoft"] = "microsoft.com",
                    ["apple"] = "apple.com",
                    ["yahoo"] = "yahoo.com",
                    ["wikipedia"] = "wikipedia.org",
                    ["instagram"] = "instagram.com",
                    ["twitch"] = "twitch.tv",
                    ["discord"] = "discord.com",
                    ["slack"] = "slack.com",
                    ["zoom"] = "zoom.us",
                    ["teams"] = "teams.microsoft.com"
                };
                
                // Try exact match first
                if (commonDomains.TryGetValue(singleWord, out var fullDomain))
                {
                    return $"https://{fullDomain}";
                }
                
                // Fallback: single-word alphanumeric domains get .com appended
                // Example: "acme" -> "https://acme.com"
                if (Regex.IsMatch(singleWord, @"^[a-z0-9][-a-z0-9]*$", RegexOptions.IgnoreCase))
                {
                    return $"https://{singleWord}.com";
                }
            }
        }
        
        // Check if the extracted text looks like a domain
        if (!string.IsNullOrWhiteSpace(afterKeyword))
        {
            // Remove common words that aren't part of URL
            afterKeyword = Regex.Replace(afterKeyword, 
                @"^(?:the\s+)?(?:website\s+)?(?:page\s+)?", 
                "", RegexOptions.IgnoreCase).Trim();
            
            // If it looks like a domain, add https://
            if (Regex.IsMatch(afterKeyword, @"^[a-z0-9][-a-z0-9.]*\.[a-z]{2,}$", RegexOptions.IgnoreCase))
                return $"https://{afterKeyword}";
            
            // If it already has protocol, return as-is
            if (afterKeyword.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || 
                afterKeyword.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return afterKeyword;
            
            // Otherwise try to make a valid URL from it
            return $"https://{afterKeyword}";
        }

        // Fallback: return original text (let the handler validate)
        return text.Trim();
    }

    /// <summary>
    /// Extract search query from web search commands.
    /// Removes common web search prefixes and returns clean query.
    /// </summary>
    public static string ExtractSearchQuery(string text)
    {
        // Remove search command prefixes
        // ("search google for best laptops" kept "search google for" in the query.)
        var query = Regex.Replace(text,
            @"^(?:search\s+(?:(?:on\s+)?(?:the\s+)?(?:web|online|internet|google)\s+)?(?:for\s+)?|google\s+(?:for\s+)?|look\s+up\s+(?:online\s+)?)",
            string.Empty, RegexOptions.IgnoreCase).Trim();
        query = Regex.Replace(query, @"\s+(?:(?:on|in|using)\s+(?:google|the\s+web|the\s+internet)|online)$",
            string.Empty, RegexOptions.IgnoreCase).Trim();

        // Remove trailing question marks (natural in voice commands)
        query = query.TrimEnd('?').Trim();

        return string.IsNullOrWhiteSpace(query) ? text.Trim() : query;
    }

    /// <summary>
    /// Extract window target from window operation commands.
    /// Removes operation verbs, window/app/application suffixes, and normalizes app names.
    /// Examples: "minimize chrome" → "chrome", "close downloads window" → "downloads"
    /// </summary>
    public static string ExtractWindowTarget(string text)
    {
        // Remove leading operation verbs (minimize, maximize, close, etc.)
        var cleaned = Regex.Replace(text,
            @"^(?:minimize|maximise|maximize|maximise|close|restore|focus|hide|show|bring\s+up|switch\s+to)(?:\s+|$)",
            "", RegexOptions.IgnoreCase).Trim();
        
        // BUG-007 FIX: Handle "active", "current", "this" as foreground window
        var lower = cleaned.ToLowerInvariant();
        if (lower == "active" || lower == "the active" || 
            lower == "current" || lower == "the current" ||
            lower == "this" || lower == "the this" ||
            lower == "active window" || lower == "the active window" ||
            lower == "current window" || lower == "the current window" ||
            lower == "this window" || lower == "the this window")
        {
            return ""; // Empty = use foreground window
        }
        
        // Remove "window", "app", "application" suffixes (with optional plural 's')
        cleaned = Regex.Replace(cleaned,
            @"\s+(?:window|app|application)s?$",
            "", RegexOptions.IgnoreCase).Trim();
        
        // Remove common articles and prepositions at the start
        cleaned = Regex.Replace(cleaned,
            @"^(?:the|a|an)\s+",
            "", RegexOptions.IgnoreCase).Trim();
        
        // "close window" names none either; as a title it would match any window called "… window".
        if (Regex.IsMatch(cleaned, @"^(?:(?:window|app|application)s?|the|an?)$", RegexOptions.IgnoreCase))
            return string.Empty;

        // Normalize application name to canonical form
        cleaned = NormalizeApplicationName(cleaned);
        
        // Empty: no window was named. The handler acts on the window in front or refuses.
        return cleaned ?? string.Empty;
    }

    /// <summary>
    /// Normalizes application names to canonical forms for consistent matching.
    /// Handles variations: "chrome" = "google chrome" = "chrome browser" = "chrome.exe"
    /// Examples: "chrome browser" → "chrome", "microsoft word" → "word"
    /// </summary>
    private static string TrimApplicationSuffix(string appName) =>
        Regex.Replace(appName.ToLowerInvariant().Trim(),
            @"\s*(?:\.exe|\.app|\.lnk|\s+browser|\s+app|\s+application|\s+program|\s+window)s?$",
            "", RegexOptions.IgnoreCase).Trim();

    /// <summary>True when the target names a known application alias (including aliases with relational words).</summary>
    public static bool IsKnownApplicationName(string appName) =>
        !string.IsNullOrWhiteSpace(appName) && ApplicationAliases.ContainsKey(TrimApplicationSuffix(appName));

    public static string NormalizeApplicationName(string appName)
    {
        if (string.IsNullOrWhiteSpace(appName))
            return appName;
        
        var normalized = TrimApplicationSuffix(appName);
        
        // Canonical application name mappings (30 most common apps)
        if (ApplicationAliases.TryGetValue(normalized, out var canonical))
            return canonical;
        
        // No match: return cleaned version (suffix removed)
        return normalized;
    }

    private static readonly Dictionary<string, string> ApplicationAliases = new(StringComparer.OrdinalIgnoreCase)
    {
            // Browsers
            ["chrome"] = "chrome",
            ["google chrome"] = "chrome",
            ["chromium"] = "chrome",
            ["brave"] = "brave",
            ["brave browser"] = "brave",
            ["firefox"] = "firefox",
            ["mozilla firefox"] = "firefox",
            ["edge"] = "edge",
            ["microsoft edge"] = "edge",
            ["msedge"] = "edge",
            
            // Productivity
            ["word"] = "word",
            ["microsoft word"] = "word",
            ["winword"] = "word",
            ["excel"] = "excel",
            ["microsoft excel"] = "excel",
            ["powerpoint"] = "powerpoint",
            ["microsoft powerpoint"] = "powerpoint",
            ["outlook"] = "outlook",
            ["microsoft outlook"] = "outlook",
            ["teams"] = "teams",
            ["microsoft teams"] = "teams",
            ["to do"] = "microsoft to do",
            ["microsoft to do"] = "microsoft to do",
            
            // Development
            ["vscode"] = "vscode",
            ["visual studio code"] = "vscode",
            ["vs code"] = "vscode",
            ["code"] = "vscode",
            ["visual studio"] = "visual studio",
            ["vs"] = "visual studio",
            ["notepad"] = "notepad",
            ["notepad++"] = "notepad++",
            
            // Media & Communication
            ["spotify"] = "spotify",
            ["discord"] = "discord",
            ["slack"] = "slack",
            ["zoom"] = "zoom",
            ["vlc"] = "vlc",
            
            // System
            ["explorer"] = "explorer",
            ["file explorer"] = "explorer",
            ["windows explorer"] = "explorer",
            ["terminal"] = "terminal",
            ["windows terminal"] = "terminal",
            ["powershell"] = "powershell",
            ["windows powershell"] = "powershell",
            ["cmd"] = "cmd",
            ["command prompt"] = "cmd",
            
            // Special folders
            ["downloads"] = "downloads",
            ["documents"] = "documents",
            ["pictures"] = "pictures",
            ["music"] = "music",
            ["videos"] = "videos"
    };
}
