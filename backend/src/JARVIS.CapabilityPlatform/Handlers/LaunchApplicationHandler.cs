using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-PROC-001 — LaunchApplication
/// Launches an application by name, alias, or executable path.
///
/// Risk is decided per launch form, because the launch forms differ by orders of magnitude:
///   alias / PATH-resolved app, no arguments → Low  (no new capability: same as the user
///              double-clicking an installed app)
///   document / folder / URI → Medium  (shell association decides what runs)
///   shell executable given arguments       → High  (a shell is arbitrary command execution)
///   absolute path to an executable         → High  (runs arbitrary code that is not an installed app)
/// Execution never runs at Low: a caller that actually launches something through a shell
/// executable or an arbitrary binary is charged the tier of what it launches.
///
/// Idempotent: IdempotentWithKey (same idempotency key = same launch request, don't re-launch).
/// Compensation: CAP-PROC-002 TerminateProcess.
///
/// Argument contract:
///   { "appIdentifier": string }   — friendly name, alias, or executable path
///   { "arguments": string? }      — command-line args to pass to the process
/// </summary>
public sealed class LaunchApplicationHandler : CapabilityHandlerBase<LaunchApplicationArgs>
{
    /// <summary>The program a friendly app name stands for, or null when the name is not known.</summary>
    public static string? KnownProgram(string app) => _aliases.GetValueOrDefault(app.Trim());

    // Alias table — maps friendly names to process targets
    // Mirrors the Python code's app_indexer.py patterns
    private static readonly Dictionary<string, string> _aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        // System tools
        ["notepad"]              = "notepad.exe",
        ["calculator"]           = "calc.exe",
        ["calc"]                 = "calc.exe",
        ["paint"]                = "mspaint.exe",
        ["explorer"]             = "explorer.exe",
        ["file explorer"]        = "explorer.exe",
        ["files"]                = "explorer.exe",
        ["cmd"]                  = "cmd.exe",
        ["command prompt"]       = "cmd.exe",
        ["powershell"]           = "powershell.exe",
        ["terminal"]             = "wt.exe",
        ["windows terminal"]     = "wt.exe",
        ["task manager"]         = "taskmgr.exe",
        ["registry"]             = "regedit.exe",
        ["regedit"]              = "regedit.exe",
        ["device manager"]       = "devmgmt.msc",
        ["snipping tool"]        = "SnippingTool.exe",
        ["snip"]                 = "SnippingTool.exe",
        ["wordpad"]              = "wordpad.exe",
        ["notepad++"]            = "notepad++.exe",
        ["text editor"]          = "notepad.exe",
        ["editor"]               = "notepad.exe",
        // Browsers
        ["browser"]              = "msedge.exe",   // default browser fallback
        ["web browser"]          = "msedge.exe",
        ["internet"]             = "msedge.exe",
        ["edge"]                 = "msedge.exe",
        ["microsoft edge"]       = "msedge.exe",
        ["chrome"]               = "chrome.exe",
        ["google chrome"]        = "chrome.exe",
        ["firefox"]              = "firefox.exe",
        ["mozilla firefox"]      = "firefox.exe",
        ["brave"]                = "brave.exe",
        ["opera"]                = "opera.exe",
        // Settings
        ["settings"]             = "ms-settings:",
        ["windows settings"]     = "ms-settings:",
        // Settings pages (ms-settings: links, built into Windows)
        ["wifi settings"]        = "ms-settings:network-wifi",
        ["wi-fi settings"]       = "ms-settings:network-wifi",
        ["network settings"]     = "ms-settings:network-status",
        ["internet settings"]    = "ms-settings:network-status",
        ["vpn settings"]         = "ms-settings:network-vpn",
        ["airplane mode settings"] = "ms-settings:network-airplanemode",
        ["bluetooth settings"]   = "ms-settings:bluetooth",
        ["bluetooth"]            = "ms-settings:bluetooth",
        ["display settings"]     = "ms-settings:display",
        ["screen settings"]      = "ms-settings:display",
        ["night light settings"] = "ms-settings:nightlight",
        ["sound settings"]       = "ms-settings:sound",
        ["audio settings"]       = "ms-settings:sound",
        ["volume mixer"]         = "ms-settings:apps-volume",
        ["battery settings"]     = "ms-settings:batterysaver",
        ["power settings"]       = "ms-settings:powersleep",
        ["notification settings"] = "ms-settings:notifications",
        ["notifications settings"] = "ms-settings:notifications",
        ["windows update"]       = "ms-settings:windowsupdate",
        ["update settings"]      = "ms-settings:windowsupdate",
        ["apps settings"]        = "ms-settings:appsfeatures",
        ["installed apps"]       = "ms-settings:appsfeatures",
        ["default apps"]         = "ms-settings:defaultapps",
        ["storage settings"]     = "ms-settings:storagesense",
        ["mouse settings"]       = "ms-settings:mousetouchpad",
        ["touchpad settings"]    = "ms-settings:devices-touchpad",
        ["keyboard settings"]    = "ms-settings:typing",
        ["printer settings"]     = "ms-settings:printers",
        ["date and time settings"] = "ms-settings:dateandtime",
        ["language settings"]    = "ms-settings:regionlanguage",
        ["privacy settings"]     = "ms-settings:privacy",
        ["personalization settings"] = "ms-settings:personalization",
        ["wallpaper settings"]   = "ms-settings:personalization-background",
        ["background settings"]  = "ms-settings:personalization-background",
        ["theme settings"]       = "ms-settings:themes",
        ["color settings"]       = "ms-settings:colors",
        ["accounts settings"]    = "ms-settings:yourinfo",
        ["about this pc"]        = "ms-settings:about",
        ["system settings"]      = "ms-settings:system",
        ["control panel"]        = "control.exe",
        // Microsoft Office
        ["word"]                 = "WINWORD.EXE",
        ["microsoft word"]       = "WINWORD.EXE",
        ["excel"]                = "EXCEL.EXE",
        ["microsoft excel"]      = "EXCEL.EXE",
        ["spreadsheet"]          = "EXCEL.EXE",
        ["powerpoint"]           = "POWERPNT.EXE",
        ["microsoft powerpoint"] = "POWERPNT.EXE",
        ["presentation"]         = "POWERPNT.EXE",
        ["outlook"]              = "OUTLOOK.EXE",
        ["microsoft outlook"]    = "OUTLOOK.EXE",
        ["email"]                = "OUTLOOK.EXE",
        ["onenote"]              = "ONENOTE.EXE",
        ["access"]               = "MSACCESS.EXE",
        ["teams"]                = "Teams.exe",
        ["microsoft teams"]      = "Teams.exe",
        // Development
        ["vscode"]               = "Code.exe",
        ["vs code"]              = "Code.exe",
        ["visual studio code"]   = "Code.exe",
        ["code"]                 = "Code.exe",
        ["visual studio"]        = "devenv.exe",
        ["vs"]                   = "devenv.exe",
        ["intellij"]             = "idea64.exe",
        ["pycharm"]              = "pycharm64.exe",
        ["android studio"]       = "studio64.exe",
        ["git bash"]             = "git-bash.exe",
        // Media & communication
        ["spotify"]              = "Spotify.exe",
        ["music"]                = "Spotify.exe",
        ["discord"]              = "Discord.exe",
        ["slack"]                = "slack.exe",
        ["zoom"]                 = "Zoom.exe",
        ["skype"]                = "Skype.exe",
        ["telegram"]             = "Telegram.exe",
        ["whatsapp"]             = "WhatsApp.exe",
        // Media players
        ["vlc"]                  = "vlc.exe",
        ["media player"]         = "wmplayer.exe",
        ["windows media player"] = "wmplayer.exe",
        // Image tools
        ["photoshop"]            = "Photoshop.exe",
        ["lightroom"]            = "lightroom.exe",
        ["gimp"]                 = "gimp-2.10.exe",
        ["paint.net"]            = "PaintDotNet.exe",
        // Other common apps
        ["steam"]                = "steam.exe",
        ["epic games"]           = "EpicGamesLauncher.exe",
        ["epic"]                 = "EpicGamesLauncher.exe",
        ["obs"]                  = "obs64.exe",
        ["obs studio"]           = "obs64.exe",
        ["7zip"]                 = "7zFM.exe",
        ["winrar"]               = "WinRAR.exe",
        ["acrobat"]              = "Acrobat.exe",
        ["adobe reader"]         = "AcroRd32.exe",
        ["pdf reader"]           = "AcroRd32.exe",
        ["anydesk"]              = "AnyDesk.exe",
        ["teamviewer"]           = "TeamViewer.exe",
        ["office"]               = "WINWORD.EXE",  // generic "office" → Word
    };

    // Cached registry App Paths for fast lookup (lazy-initialized on first use)
    private static Dictionary<string, string>? _appPathsCache;
    private static readonly object _cacheLock = new();

    public LaunchApplicationHandler(ILogger<LaunchApplicationHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(LaunchApplicationArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(args.AppIdentifier))
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.InvalidValue,
                "LaunchApplication requires 'appIdentifier'.", sw.Elapsed));

        // Fast fail for obviously invalid identifiers (no alphanumeric chars, too long, etc.)
        var trimmed = args.AppIdentifier.Trim();
        if (trimmed.Length > 260 || !trimmed.Any(char.IsLetterOrDigit))
        {
            sw.Stop();
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.NotFound,
                $"Application '{args.AppIdentifier}' not found. Check that it is installed and in the system PATH.", sw.Elapsed));
        }

        ct.ThrowIfCancellationRequested();
        var target = ResolveTarget(trimmed);

        try
        {
            // Check if target is a file or folder path
            bool isPath = target.Contains('\\') || target.Contains('/') || 
                         target.Contains(':') || File.Exists(target) || Directory.Exists(target);
            
            if (isPath)
            {
                // Expand environment variables and resolve relative paths
                var expandedPath = Environment.ExpandEnvironmentVariables(target);
                
                if (Directory.Exists(expandedPath))
                {
                    // Open folder in Explorer
                    var psi = new ProcessStartInfo
                    {
                        FileName        = "explorer.exe",
                        Arguments       = $"\"{expandedPath}\"",
                        // explorer.exe is a shell: pass only the path, never further arguments.
                        UseShellExecute = true
                    };
                    var process = Process.Start(psi);
                    sw.Stop();
                    Logger.LogInformation("[CAP-PROC-001] Opened folder '{Path}'", expandedPath);
                    return Task.FromResult(CapabilityResult.Success(
                        new { appIdentifier = args.AppIdentifier, target = expandedPath, type = "folder" }, sw.Elapsed));
                }
                else if (File.Exists(expandedPath))
                {
                    // Open file with default application
                    var psi = new ProcessStartInfo
                    {
                        FileName        = expandedPath,
                        UseShellExecute = true
                    };
                    var process = Process.Start(psi);
                    sw.Stop();
                    Logger.LogInformation("[CAP-PROC-001] Opened file '{Path}'", expandedPath);
                    return Task.FromResult(CapabilityResult.Success(
                        new { appIdentifier = args.AppIdentifier, target = expandedPath, type = "file" }, sw.Elapsed));
                }
                else
                {
                    // Path doesn't exist - try as URL or use as-is
                    var psi = new ProcessStartInfo
                    {
                        FileName        = expandedPath,
                        UseShellExecute = true
                    };
                    var process = Process.Start(psi);
                    sw.Stop();
                    Logger.LogInformation("[CAP-PROC-001] Opened '{Target}'", expandedPath);
                    return Task.FromResult(CapabilityResult.Success(
                        new { appIdentifier = args.AppIdentifier, target = expandedPath }, sw.Elapsed));
                }
            }
            else
            {
                // Fast check: does the executable exist in PATH or common locations?
                var resolvedExe = ResolveExecutable(target);
                if (resolvedExe is null)
                {
                    sw.Stop();
                    Logger.LogWarning("[CAP-PROC-001] App not found: '{Target}'", target);
                    return Task.FromResult(CapabilityResult.Failure(
                        CapabilityFailureCause.NotFound,
                        $"Application '{args.AppIdentifier}' not found. Check that it is installed and in the system PATH.", sw.Elapsed));
                }

                ct.ThrowIfCancellationRequested();

                // A shell executable with caller-supplied arguments is arbitrary command execution.
                // Those launches are never permitted through this capability: the dedicated
                // cmd/powershell paths do not exist, and there is no user intent this serves that
                // launching the app itself does not.
                if (IsShellExecutable(resolvedExe) && !string.IsNullOrWhiteSpace(args.Arguments))
                {
                    sw.Stop();
                    Logger.LogWarning("[CAP-PROC-001] Refused arguments to shell executable '{Target}'", resolvedExe);
                    return Task.FromResult(CapabilityResult.Failure(
                        CapabilityFailureCause.Unauthorized,
                        $"Refusing to pass command-line arguments to a shell executable ('{Path.GetFileName(resolvedExe)}').",
                        sw.Elapsed));
                }

                // Launch application by name
                var psi = new ProcessStartInfo
                {
                    FileName        = resolvedExe,
                    // ms-settings: URIs and .lnk shortcuts need the shell; they never take arguments.
                    Arguments       = IsShellExecutable(resolvedExe) ? string.Empty : args.Arguments ?? string.Empty,
                    UseShellExecute = true   // Required for ms-settings: URIs and .lnk shortcuts
                };

                var process = Process.Start(psi);
                sw.Stop();

                var pid = process?.Id;
                Logger.LogInformation("[CAP-PROC-001] Launched '{Target}' PID={Pid}", target, pid);

                return Task.FromResult(CapabilityResult.Success(
                    new { appIdentifier = args.AppIdentifier, target, pid }, sw.Elapsed));
            }
        }
        catch (System.ComponentModel.Win32Exception w32) when (w32.NativeErrorCode == 2)
        {
            sw.Stop();
            Logger.LogWarning("[CAP-PROC-001] App not found: '{Target}'", target);
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.NotFound,
                $"Application '{args.AppIdentifier}' not found. Check that it is installed and in the system PATH.", sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-PROC-001] Failed to launch '{Target}'", target);
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed));
        }
    }

    internal static string ResolveTarget(string identifier)
    {
        var trimmed = identifier.Trim();

        // 1. Direct alias lookup
        if (_aliases.TryGetValue(trimmed, out var alias))
            return alias;

        // 2. Partial alias match on WHOLE WORDS (e.g. "google chrome browser" → "chrome").
        // Plain substring matching sent "date" to Windows Update and "pc" to About this PC.
        var partial = PartialAlias(trimmed);
        if (partial is not null) return partial;

        // 3. Registry App Paths lookup (cached, O(1) after first call)
        var fromRegistry = LookupInRegistryCached(trimmed);
        if (fromRegistry is not null) return fromRegistry;

        // 4. Use as-is (full path, URI, or raw exe name)
        return trimmed;
    }

    private static string? PartialAlias(string identifier)
    {
        static bool ContainsWords(string text, string words) =>
            System.Text.RegularExpressions.Regex.IsMatch(text,
                $@"(?<![\w.+]){System.Text.RegularExpressions.Regex.Escape(words)}(?![\w.+])",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // a) A known name inside what was said: "microsoft edge browser" → "microsoft edge" (longest wins).
        var inside = _aliases.Keys
            .Where(key => ContainsWords(identifier, key))
            .OrderByDescending(key => key.Length)
            .FirstOrDefault();
        if (inside is not null) return _aliases[inside];

        // b) What was said as whole words of a known name: "visual studio" ⊂ "visual studio code"
        // is exact already; "sound" → "sound settings". Too short to be specific (e.g. "pc") → none.
        if (identifier.Length < 3) return null;
        var around = _aliases.Keys
            .Where(key => ContainsWords(key, identifier))
            .OrderBy(key => key.Length)
            .FirstOrDefault();
        return around is null ? null : _aliases[around];
    }

    /// <summary>
    /// Queries HKLM/HKCU App Paths registry for any installed application.
    /// Caches results on first call for O(1) subsequent lookups.
    /// </summary>
    private static string? LookupInRegistryCached(string identifier)
    {
        // Fast path: cache hit
        if (_appPathsCache is not null)
        {
            // Try exact match first (exe name without extension)
            var exeBase = Path.GetFileNameWithoutExtension(identifier);
            if (_appPathsCache.TryGetValue(exeBase, out var cached))
                return cached;
            
            // Try case-insensitive contains match
            foreach (var kv in _appPathsCache)
            {
                if (kv.Key.Contains(identifier, StringComparison.OrdinalIgnoreCase)
                    || identifier.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
            return null;
        }

        // Build cache (thread-safe, single initialization)
        lock (_cacheLock)
        {
            if (_appPathsCache is not null)
            {
                // Another thread built it while we waited
                var exeBaseInner = Path.GetFileNameWithoutExtension(identifier);
                if (_appPathsCache.TryGetValue(exeBaseInner, out var cachedInner))
                    return cachedInner;
                foreach (var kv in _appPathsCache)
                {
                    if (kv.Key.Contains(identifier, StringComparison.OrdinalIgnoreCase)
                        || identifier.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
                        return kv.Value;
                }
        // Check registry App Paths (for apps like Brave, Chrome, etc. not in PATH)
        return null;
            }

            var cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var hives = new[]
                {
                    Registry.LocalMachine,
                    Registry.CurrentUser
                };
                const string appPathsKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";

                foreach (var hive in hives)
                {
                    using var key = hive.OpenSubKey(appPathsKey);
                    if (key is null) continue;

                    foreach (var subName in key.GetSubKeyNames())
                    {
                        // Store by exe base name for O(1) lookup
                        var exeBaseCache = Path.GetFileNameWithoutExtension(subName);
                        if (!cache.ContainsKey(exeBaseCache))
                        {
                            using var sub = key.OpenSubKey(subName);
                            var exePath = sub?.GetValue("")?.ToString();
                            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                                cache[exeBaseCache] = exePath;
                        }
                    }
                }
            }
            catch
            {
                // Registry access denied or unavailable — fall through to empty cache
            }

            _appPathsCache = cache;

            // Now check the cache we just built
            var exeBaseFinal = Path.GetFileNameWithoutExtension(identifier);
            if (_appPathsCache.TryGetValue(exeBaseFinal, out var cachedFinal))
                return cachedFinal;
            
            foreach (var kv in _appPathsCache)
            {
                if (kv.Key.Contains(identifier, StringComparison.OrdinalIgnoreCase)
                    || identifier.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
            return null;
        }
    }

    /// <summary>
    /// Fast executable resolution: checks PATH and common locations without blocking registry iteration.
    /// Returns the full path if found, null if not found.
    /// </summary>
    private static string? ResolveExecutable(string executableName)
    {
        // If it's already a full path, check directly
        if (executableName.Contains('\\') || executableName.Contains('/') || executableName.Contains(':'))
        {
            var expanded = Environment.ExpandEnvironmentVariables(executableName);
            if (File.Exists(expanded))
                return expanded;
            return null;
        }

        // Check if it's a URI scheme (ms-settings:, etc.)
        if (executableName.Contains(":", StringComparison.Ordinal) && !executableName.Contains(":\\"))
            return executableName; // Let shell handle URI schemes

        // Check PATH environment variable
        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathVar))
        {
            var pathDirs = pathVar.Split(Path.PathSeparator);
            foreach (var dir in pathDirs)
            {
                try
                {
                    var fullPath = Path.Combine(dir.Trim(), executableName);
                    if (File.Exists(fullPath))
                        return fullPath;
                    
                    // Also try with .exe extension if not present
                    if (!executableName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        var withExe = fullPath + ".exe";
                        if (File.Exists(withExe))
                            return withExe;
                    }
                }
                catch
                {
                    // Ignore inaccessible directories
                }
            }
        }

        // Check common Windows locations
        var windowsDir = Environment.GetEnvironmentVariable("WINDIR") ?? @"C:\Windows";
        var commonPaths = new[]
        {
            Path.Combine(windowsDir, "System32"),
            Path.Combine(windowsDir),
            Path.Combine(windowsDir, "SysWOW64"),
        };

        foreach (var dir in commonPaths)
        {
            try
            {
                var fullPath = Path.Combine(dir, executableName);
                if (File.Exists(fullPath))
                    return fullPath;
                
                if (!executableName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    var withExe = fullPath + ".exe";
                    if (File.Exists(withExe))
                        return withExe;
                }
            }
            catch
            {
                // Ignore inaccessible directories
            }
        }

        // Check registry App Paths (for apps like Brave, Chrome, etc. not in PATH)
        var fromRegistry = LookupInRegistryCached(executableName);
        if (fromRegistry is not null) return fromRegistry;

        return null;
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.LaunchApplication,
        Version          = SemanticVersion.V1,
        DisplayName      = "Launch Application",
        Description      = "Launches an application by friendly name, alias, or executable path.",
        CategoryCode     = "PROC",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.High,
        PermissionScope  = "PROC.Launch",
        IdempotencyClass = IdempotencyClass.IdempotentWithKey,
        DefaultTimeout   = TimeSpan.FromSeconds(5),
        MaxTimeout       = TimeSpan.FromSeconds(15),
        SupportsCancellation         = false,
        CancellationUnsupportedReason= "Process.Start is synchronous; cannot be cancelled mid-launch.",
        SupportsCompensation         = true,
        CompensationCapabilityId     = CapabilityId.TerminateProcess,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable,
        // Static metadata declares the worst launch form this capability can reach, so the
        // registry (and every consumer that reads it) never under-declares it. The per-call
        // assessment below lowers it only for benign, reversible launches.
        RiskAssessment               = AssessRisk
    };

    /// <summary>
    /// Classifies a concrete launch request. Called by the policy with the step's actual
    /// arguments, so the tier describes THIS launch rather than the most dangerous one possible.
    ///   shell executable + arguments → High (arbitrary command execution)
    ///   absolute executable path    → High (runs code that is not an installed app)
    ///   file/folder/URI             → Medium (shell association decides what runs)
    ///   alias / PATH-resolved app   → Low  (same capability the user already has)
    /// </summary>
    internal static RiskTier AssessRisk(object arguments)
    {
        if (arguments is not LaunchApplicationArgs args || string.IsNullOrWhiteSpace(args.AppIdentifier))
            return RiskTier.High; // Unparseable request never earns a reduced tier.

        var identifier = args.AppIdentifier.Trim();
        var hasArguments = !string.IsNullOrWhiteSpace(args.Arguments);
        var target = ResolveTarget(identifier);

        var isPath = target.Contains('\\') || target.Contains('/') ||
                     target.Contains(':') || File.Exists(target) || Directory.Exists(target);

        if (isPath)
        {
            var expanded = Environment.ExpandEnvironmentVariables(target);
            if (Directory.Exists(expanded))
                return RiskTier.Medium;

            if (File.Exists(expanded))
                return IsShellExecutable(expanded) && hasArguments ? RiskTier.High : RiskTier.Medium;

            // Not on disk: handed to the shell as a URI/scheme target.
            return RiskTier.Medium;
        }

        var resolved = ResolveExecutable(target);
        if (resolved is null)
            return RiskTier.Medium; // Unresolved name still reaches the shell; never Low.

        return IsShellExecutable(resolved) && hasArguments ? RiskTier.High : RiskTier.Low;
    }

    /// <summary>Interpreters whose arguments are commands, not options.</summary>
    private static bool IsShellExecutable(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("wscript.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("cscript.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("mshta.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("rundll32.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("regsvr32.exe", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record LaunchApplicationArgs
{
    public required string AppIdentifier { get; init; }
    public string? Arguments             { get; init; }
}
