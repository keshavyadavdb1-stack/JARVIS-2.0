using System.Text.RegularExpressions;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.Understanding;

/// <summary>
/// Matches normalized input text against known deterministic command patterns.
/// Patterns are checked IN ORDER � first match wins.
/// Order is critical: more specific patterns must come before generic ones.
/// Budget: &lt;=10ms (Interface Spec �2.4).
/// </summary>
public static class DeterministicCommandMatcher
{
    /// <summary>
    /// F14: matcher diagnostics ran on every classification (several per pattern comparison),
    /// writing to the console on the request path. Compiled out unless JARVIS_DCM_TRACE is
    /// defined; the interpolated message is not even built then.
    /// </summary>
    [System.Diagnostics.Conditional("JARVIS_DCM_TRACE")]
    private static void Trace(string message) => Console.WriteLine(message);

    private static readonly string[] ReminderKeywords =
        ["remind", "reminder", "reminders", "alarm", "alarms", "wake me", "forget", "snooze", "reminding",
         "done", "did it", "dismiss", "mark it", "nagging", "bugging", "pestering", "nag me", "pester me", "keep",
         "timer", "timers", "yaad", "याद", "move", "change", "reschedule", "postpone", "push", "delay", "shift", "pause", "resume", "rename"];

    private static readonly List<CommandPattern> _patterns =
    [
        // -- Reminders and alarms, whole sentence (ReminderCommandParser). First: "remind me at 5 pm to go
        // to the gym" opened gym.com and "pause my water reminder" paused the music.
        new(ReminderKeywords, "CreateReminder", CapabilityId.CreateReminder,
            t => ReminderCommandParser.EntitiesFor(t, "CreateReminder")),
        new(ReminderKeywords, "SnoozeReminder", CapabilityId.SnoozeReminder,
            t => ReminderCommandParser.EntitiesFor(t, "SnoozeReminder")),
        new(ReminderKeywords, "ListReminders", CapabilityId.ListReminders,
            t => ReminderCommandParser.EntitiesFor(t, "ListReminders")),
        new(ReminderKeywords, "GetReminder", CapabilityId.GetReminder,
            t => ReminderCommandParser.EntitiesFor(t, "GetReminder")),
        new(ReminderKeywords, "CancelSchedule", CapabilityId.CancelSchedule,
            t => ReminderCommandParser.EntitiesFor(t, "CancelSchedule")),
        new(ReminderKeywords, "ModifyReminder", CapabilityId.ModifyReminder,
            t => ReminderCommandParser.EntitiesFor(t, "ModifyReminder")),

        new(["set wake word sensitivity", "set wake-word sensitivity"],
            "SetWakeWordSensitivity", CapabilityId.SetWakeWordSensitivity,
            text =>
            {
                var match = Regex.Match(text, @"^set wake[- ]word sensitivity to (?<level>\d+(?:\.\d+)?)(?<percent>%?)\.?$", RegexOptions.IgnoreCase);
                if (!match.Success || !double.TryParse(match.Groups["level"].Value,
                        System.Globalization.NumberStyles.AllowDecimalPoint,
                        System.Globalization.CultureInfo.InvariantCulture, out var level)) return null;
                return new Dictionary<string, object>
                {
                    ["sensitivity"] = match.Groups["percent"].Length == 0 ? level : level / 100
                };
            }),
        new(["set voice persona"], "SetVoicePersona", CapabilityId.SetVoicePersona,
            text =>
            {
                var match = Regex.Match(text, @"^set voice persona to (?<name>.+?)\s*[.!?]?$", RegexOptions.IgnoreCase);
                return match.Success
                    ? new Dictionary<string, object> { ["personaId"] = match.Groups["name"].Value.Trim().Trim('"') }
                    : null;
            }),

        // -- YouTube search / play, also in one breath with opening a browser (whole sentence only):
        // "open brave and then search for youtube and play latest bollywood music".
        new(["youtube", "you tube", "youtube,", "youtube.com", "chrome", "crome", "brave", "firefox", "edge", "opera"],
            "SearchYouTube", CapabilityId.SearchYouTube,
            YouTubeCommandParser.TryParse),

        // -- Search / open a site in a named browser (whole sentence only):
        // "open brave and search for best laptops", "open chrome and go to github.com".
        new(["brave", "chrome", "firefox", "edge", "opera", "brave,", "chrome,", "firefox,", "edge,", "opera,"],
            "OpenUrl", CapabilityId.OpenUrl,
            BrowserCommandParser.TryParse),

        // -- Wi-Fi / Bluetooth and other Windows settings (whole commands only) --
        // Before Volume: "mute the microphone" muted the speakers.
        new(["wifi", "wi-fi", "wi fi", "wireless", "bluetooth"],
            "SetRadioState", CapabilityId.SetRadioState,
            SettingsCommandParser.Radio),

        new(["the mic", "my mic", "mute mic", "unmute mic", "mic on", "mic off", "enable mic", "disable mic",
             "toggle mic", "the microphone", "my microphone", "mute microphone", "unmute microphone",
             "microphone on", "microphone off", "enable microphone", "disable microphone", "toggle microphone"],
            "ToggleSystemSetting", CapabilityId.ToggleSystemSetting,
            SettingsCommandParser.Microphone),

        new(["on transparency", "off transparency", "transparency on", "transparency off",
             "enable transparency", "disable transparency", "toggle transparency", "the transparency"],
            "ToggleSystemSetting", CapabilityId.ToggleSystemSetting,
            SettingsCommandParser.Transparency),

        new(["screen timeout", "screen time out", "display timeout", "monitor timeout", "sleep timeout",
             "sleep time out", "turn off the screen after", "turn off screen after", "turn off the display after",
             "sleep after", "to sleep after", "never turn off", "never let"],
            "ToggleSystemSetting", CapabilityId.ToggleSystemSetting,
            SettingsCommandParser.Timeout),

        new(["power mode", "power plan", "performance mode", "best performance", "high performance",
             "balanced mode", "power efficiency", "efficiency mode", "power saving", "power saver",
             "battery saver", "eco mode", "set power"],
            "ToggleSystemSetting", CapabilityId.ToggleSystemSetting,
            SettingsCommandParser.PowerMode),

        // -- Volume -----------------------------------------------------------
        new(["set volume", "volume to", "volume at", "turn volume", "make it louder",
             "make it quieter", "volume up", "volume down",
             "increase volume", "decrease volume", "raise volume", "reduce volume", "lower volume",
             "increase the volume", "decrease the volume", "raise the volume", "reduce the volume", "lower the volume",
             "turn it up", "turn it down", "turn up", "turn down",
             "louder", "quieter", "higher", "lower",
             "pump up", "pump it up", "crank it up", "crank up",  // BUG-018 FIX: slang variants
             "volume "], // "volume 50" (space important to avoid false matches)
            "SetSystemVolume", CapabilityId.SetSystemVolume,
            text =>
            {
                var level = EntityExtractor.ExtractLevel(text);
                var delta = EntityExtractor.ExtractDelta(text);
                var lower = text.ToLowerInvariant();
                
                // "lower the brightness", "turn down the screen": a display command, not volume
                if (Regex.IsMatch(lower, @"\b(brightness|screen|display)\b") &&
                    !Regex.IsMatch(lower, @"\b(volume|sound|audio|louder|quieter)\b"))
                    return null;

                if (lower.Contains("unmute"))
                    return new Dictionary<string, object> { ["mute"] = false };
                if (lower.Contains("mute") || lower.Contains("silent"))
                    return new Dictionary<string, object> { ["mute"] = true };

                // "increase volume by 10" is a change of 10, not "set to 10"
                if (EntityExtractor.ExtractExplicitDelta(text) is double volumeDelta)
                    return new Dictionary<string, object> { ["delta"] = volumeDelta };
                
                // NEW: Infer delta from keywords
                if (lower.Contains("up") || lower.Contains("increase") || lower.Contains("raise") ||
                    lower.Contains("louder") || lower.Contains("higher") || lower.Contains("turn it up") ||
                    lower.Contains("turn up") || lower.Contains("pump") || lower.Contains("crank"))  // BUG-018: add slang
                {
                    if (!level.HasValue) // Only apply default delta if no explicit level
                        return new Dictionary<string, object> { ["delta"] = 10.0 };
                }
                
                if (lower.Contains("down") || lower.Contains("decrease") || lower.Contains("reduce") ||
                    lower.Contains("quieter") || lower.Contains("lower") || lower.Contains("turn it down") ||
                    lower.Contains("turn down"))
                {
                    if (!level.HasValue) // Only apply default delta if no explicit level
                        return new Dictionary<string, object> { ["delta"] = -10.0 };
                }
                
                if (level.HasValue && !lower.Contains("up") && !lower.Contains("down"))
                    return new Dictionary<string, object> { ["level"] = level.Value };
                if (delta.HasValue)
                    return new Dictionary<string, object> { ["delta"] = delta.Value };
                    
                return new Dictionary<string, object> { ["level"] = 50.0 };
            }),

        new(["mute"], "SetSystemVolume", CapabilityId.SetSystemVolume,
            _ => new Dictionary<string, object> { ["mute"] = true }),

        new(["unmute"], "SetSystemVolume", CapabilityId.SetSystemVolume,
            _ => new Dictionary<string, object> { ["mute"] = false }),

        // -- Brightness -------------------------------------------------------
        new(["set brightness", "brightness to", "brightness at", "screen brightness",
             "make it brighter", "make it dimmer", "brightness up", "brightness down",
             "increase brightness", "decrease brightness", "raise brightness", "lower brightness",
             "increase the brightness", "decrease the brightness", "raise the brightness", "lower the brightness", "reduce the brightness",
             "dim", "brighten", "darker", "brighter",
             "screen brighter", "screen darker", "screen dimmer", "display brighter", "display darker",
             "brightness "], // "brightness 70" (space important)
            "SetDisplayBrightness", CapabilityId.SetDisplayBrightness,
            text =>
            {
                var level = EntityExtractor.ExtractLevel(text);
                var delta = EntityExtractor.ExtractDelta(text);
                var lower = text.ToLowerInvariant();

                // "lower the brightness by 20" is a change of 20, not "set to 20"
                if (EntityExtractor.ExtractExplicitDelta(text) is double brightnessDelta)
                    return new Dictionary<string, object> { ["delta"] = (int)brightnessDelta };
                
                // NEW: Infer delta from keywords
                if (lower.Contains("up") || lower.Contains("increase") || lower.Contains("raise") ||
                    lower.Contains("brighter") || lower.Contains("brighten"))
                {
                    if (!level.HasValue)
                        return new Dictionary<string, object> { ["delta"] = 10 };
                }
                
                if (lower.Contains("down") || lower.Contains("decrease") || lower.Contains("lower") ||
                    lower.Contains("dimmer") || lower.Contains("dim") || lower.Contains("darker"))
                {
                    if (!level.HasValue)
                        return new Dictionary<string, object> { ["delta"] = -10 };
                }
                
                if (level.HasValue) return new Dictionary<string, object> { ["level"] = (int)level.Value };
                if (delta.HasValue) return new Dictionary<string, object> { ["delta"] = (int)delta.Value };
                return new Dictionary<string, object> { ["level"] = 70 };
            }),

        // -- Keyboard & mouse input (whole-command shapes only) ----------------
        new(["copy", "paste", "cut", "undo", "redo", "select all", "select everything",
             "new tab", "close tab", "close this tab", "close the tab", "reopen tab",
             "reopen closed tab", "reopen the closed tab", "refresh", "reload", "refresh the page",
             "reload the page", "task view", "show task view",
             "snap window", "snap this window", "next tab", "previous tab", "save"],
            "SendKeyboardShortcut", CapabilityId.SendKeyboardShortcut,
            InputCommandParser.NamedShortcut),

        new(["next window", "switch windows", "switch window", "switch apps", "next app", "previous window",
             "last window", "other window", "previous app", "last app", "switch back", "go back to the"],
            "FocusWindow", CapabilityId.FocusWindow,
            InputCommandParser.WindowCycle),

        new(["press", "hit"],
            "SendKeyboardShortcut", CapabilityId.SendKeyboardShortcut,
            InputCommandParser.PressedKeys),

        new(["type"],
            "TypeText", CapabilityId.TypeText,
            InputCommandParser.TypedText),

        new(["scroll"],
            "ScrollMouse", CapabilityId.ScrollMouse,
            InputCommandParser.Scroll),

        new(["click", "left click", "right click", "middle click", "double click", "double-click"],
            "ClickMouse", CapabilityId.ClickMouse,
            InputCommandParser.Click),

        new(["move the mouse", "move mouse", "move the cursor", "move cursor", "move the pointer"],
            "MoveMouse", CapabilityId.MoveMouse,
            InputCommandParser.MoveMouse),

        // -- Power ------------------------------------------------------------
        new(["shut down", "shutdown", "turn off the computer", "turn off my computer", "power off"],
            "SetPowerState", CapabilityId.SetPowerState,
            text => PowerCommandParser.Match(text, "Shutdown")),

        new(["restart", "reboot", "restart the computer", "reboot the computer"],
            "SetPowerState", CapabilityId.SetPowerState,
            text => PowerCommandParser.Match(text, "Restart")),

        new(["sleep", "go to sleep", "put computer to sleep", "put the computer to sleep",
             "put my computer to sleep", "put my pc to sleep", "put my laptop to sleep", "suspend"],
            "SetPowerState", CapabilityId.SetPowerState,
            text => PowerCommandParser.Match(text, "Sleep")),

        // "restart spotify": classified here so the turn takes the deterministic path, where
        // CompoundCommandParser expands it into "close spotify" then "open spotify". If it were
        // ever run as one step it only opens the app (never a close without the reopen).
        new(["restart", "relaunch"],
            "LaunchApplication", CapabilityId.LaunchApplication,
            text => RestartAppParser.TryGetApp(text) is { } app
                ? new Dictionary<string, object> { ["appIdentifier"] = app }
                : null),

        new(["hibernate"],
            "SetPowerState", CapabilityId.SetPowerState,
            text => PowerCommandParser.Match(text, "Hibernate")),

        new(["lock", "lock screen", "lock the screen", "lock pc", "lock computer", "lock my pc",
             "lock my computer", "lock the computer", "lock my laptop"],
            "SetPowerState", CapabilityId.SetPowerState,
            text => PowerCommandParser.Match(text, "Lock")),


        // -- Web Search -- (before Weather to avoid weather keyword false matches)
        new(["search web", "search online", "search the web", "search the internet",
             "google", "search google", "look up online", "web search", "internet search",
             "find online"],
            "WebSearch", CapabilityId.WebSearch,
            text => new Dictionary<string, object>
            {
                ["Query"] = EntityExtractor.ExtractSearchQuery(text)
            }),

        // -- Weather ----------------------------------------------------------
        new(["weather", "what's the weather", "what is the weather", "weather today",
             "how's the weather", "how is the weather", "weather forecast", "temperature",
             "is it raining", "will it rain", "will it snow", "barish", "baarish", "mausam", "garmi", "मौसम", "बारिश"],
            "GetWeather", CapabilityId.GetWeather,
            WeatherArguments),

        // -- NET capabilities (CAP-NET-xxx) � MUST be before NavigateBrowser ----
        new(["ping "],
            "PingHost", CapabilityId.PingHost,
            text =>
            {
                var parts = text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var host  = parts.Length > 1 ? parts[1] : "google.com";
                var args  = new Dictionary<string, object> { ["host"] = host };
                for (int i = 2; i < parts.Length; i++)
                {
                    if (int.TryParse(parts[i], out var n)) { args["count"] = (double)n; break; }
                }
                return args;
            }),

        new(["what is my public ip", "what's my public ip", "my public ip",
             "show my public ip", "get public ip", "what is my ip",
             "what's my ip", "show my ip", "public ip address", "external ip",
             "my external ip", "wan ip"],
            "GetPublicIp", CapabilityId.GetPublicIp,
            _ => new Dictionary<string, object>()),

        new(["am i connected", "check internet", "do i have internet",
             "is internet working", "internet connection", "check connection",
             "am i online", "is wifi working", "test internet", "internet status"],
            "CheckInternetConnection", CapabilityId.CheckInternetConnection,
            _ => new Dictionary<string, object>()),

        // -- UI Automation (CAP-UI-xxx) ----------------------------------------
        new(["what window is open", "what's in focus", "active window", "what window is active",
             "which window is active", "what app am i using", "what am i looking at",
             "current window", "what app is open", "what application is open",
             "focused window", "foreground window", "which window"],
            "GetActiveWindowInfo", CapabilityId.GetActiveWindowInfo,
            _ => new Dictionary<string, object>()),

        new(["find button", "find element", "find ui element", "find control",
             "find the button", "locate button", "locate element", "look for button"],
            "FindUiElement", CapabilityId.FindUiElement,
            text =>
            {
                // Extract name: everything after "find button|element|control|the|ui element"
                var lower = text.ToLowerInvariant();
                foreach (var trigger in new[] { "find the button", "find ui element", "find button",
                    "find element", "find control", "locate button", "locate element", "look for button" })
                {
                    if (lower.StartsWith(trigger))
                    {
                        var name = text.Substring(trigger.Length).Trim();
                        if (!string.IsNullOrWhiteSpace(name))
                            {
                                var arguments = new Dictionary<string, object> { ["name"] = name };
                                if (trigger.Contains("button", StringComparison.Ordinal))
                                    arguments["controlType"] = "button";
                                return arguments;
                            }
                    }
                }
                return new Dictionary<string, object>();
            }),

        new(["click button", "click the button", "click link", "click element",
             "click ui", "click on", "press button"],
            "ClickUiElement", CapabilityId.ClickUiElement,
            text =>
            {
                var lower = text.ToLowerInvariant();
                foreach (var trigger in new[] { "click the button", "click button", "click link",
                    "click element", "click ui", "click on", "press button" })
                {
                    if (lower.StartsWith(trigger))
                    {
                        var name = text.Substring(trigger.Length).Trim();
                        if (!string.IsNullOrWhiteSpace(name))
                            return new Dictionary<string, object> { ["name"] = name };
                    }
                }
                return new Dictionary<string, object>();
            }),

        new(["read element", "get element text", "read the textbox", "what does the button say",
             "read field", "get field value", "read label", "what is in the textbox",
             "get text from", "read text from"],
            "GetUiElementText", CapabilityId.GetUiElementText,
            text =>
            {
                var lower = text.ToLowerInvariant();
                foreach (var trigger in new[] { "get element text", "get text from", "read text from",
                    "read element", "read the textbox", "read field", "get field value", "read label" })
                {
                    if (lower.StartsWith(trigger))
                    {
                        var name = text.Substring(trigger.Length).Trim();
                        if (!string.IsNullOrWhiteSpace(name))
                            return new Dictionary<string, object> { ["name"] = name };
                    }
                }
                return new Dictionary<string, object>();
            }),

        // -- "go to downloads" / "navigate to my documents folder": the folder, not a website.
        new(["go to ", "navigate to ", "browse to "],
            "IntelligentSystemControl", CapabilityId.IntelligentSystemControl,
            text => FolderTarget(text) is { } folder
                ? new Dictionary<string, object> { ["Query"] = $"open {folder} folder" }
                : null),

        // -- Navigate Browser -- BUG-017 FIX: MUST be before WebSearch to catch "go to google.com" etc.
        // "open website X" must route here, NOT to LaunchApplication or WebSearch
        // NOTE: Removed bare TLD patterns (.com, .org) to prevent false intercepts of "that", "about", etc.
        // EntityExtractor.ExtractUrl handles domain completion intelligently.
        new(["go to ", "navigate to ", "browse to ", "visit ",           // Standalone patterns with trailing space
             "open website", "go to website", "browse to website", "visit website",
             "open url", "go to url", "navigate to url",
             "load website", "load page", "open page",
             "open http", "open https"],
            "NavigateBrowser", CapabilityId.NavigateBrowser,
            // "go to downloads" is the folder (it opened https://downloads.com): see the rule above.
            text => FolderTarget(text) is not null
                ? null
                : new Dictionary<string, object> { ["Url"] = EntityExtractor.ExtractUrl(text) }),
        // -- Extract Page Content ---------------------------------------------
        new(["read this page", "read the page", "what's on this page", "page content",
             "extract page", "show page content", "get page content"],
            "ExtractPageContent", CapabilityId.ExtractPageContent,
            _ => new Dictionary<string, object>()),

        // -- File Operations --------------------------------------------------
        // MUST be BEFORE IntelligentSystemControl to avoid "on desktop" triggering folder open
        new(["create file", "make file", "make a file", "new file"],
            "CreateFile", CapabilityId.CreateFile,
            text =>
            {
                var path = EntityExtractor.ExtractStringArg(
                    text, "create file", "make file", "make a file", "new file");
                return new Dictionary<string, object> { ["path"] = path };
            }),

        // BUG-009 FIX: Move CreateFolder before IntelligentSystemControl to prevent "desktop" from matching folder-open
        new(["create folder", "make folder", "make a folder", "new folder", 
             "create directory", "make directory"],
            "CreateFolder", CapabilityId.CreateFolder,
            text => new Dictionary<string, object>
            {
                ["path"] = EntityExtractor.ExtractFolderPath(
                    text, "create folder", "make folder", "make a folder", "new folder",
                    "create directory", "make directory")
            }),

        // BUG-010 FIX: Add DeleteFolder capability
        new(["delete folder", "remove folder", "delete directory", "remove directory",
             "delete the folder", "remove the folder"],
            "DeleteFolder", CapabilityId.DeleteFolder,
            text => new Dictionary<string, object>
            {
                ["path"] = EntityExtractor.ExtractFolderPath(
                    text, "delete folder", "remove folder", "delete directory", "remove directory",
                    "delete the folder", "remove the folder"),
                ["recursive"] = true  // Default to recursive for user commands
            }),

        // "open file:///C:/x": a file URI is not a path; say so instead of mangling it into one.
        new(["open ", "launch "],
            "UnsupportedResourceOperation", default(CapabilityId),
            text =>
            {
                var target = EntityExtractor.ExtractStringArg(text, "open", "launch").Trim().Trim('"', '\'');
                return target.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                    ? new Dictionary<string, object>
                    {
                        ["message"] = "Opening a file:// address isn't supported. Give me the file's path instead, like \"open C:\\folder\\notes.txt\"."
                    }
                    : null;
            }),

        new(["open file", "open the file"],
            "OpenFile", CapabilityId.OpenFile,
            text =>
            {
                var path = EntityExtractor.ExtractStringArg(text, "open file", "open the file");
                // "open file explorer" / "open file manager" launch the app (falls through)
                return Regex.IsMatch(path.Trim(), @"^(explorer|manager)$", RegexOptions.IgnoreCase)
                    ? null
                    : new Dictionary<string, object> { ["path"] = path };
            }),

        new(["file info", "get file info", "file information", "show file info", "file details"],
            "GetFileInfo", CapabilityId.GetFileInfo,
            text => new Dictionary<string, object>
            {
                ["path"] = EntityExtractor.ExtractStringArg(
                    text, "file info", "get file info", "file information", "show file info", "file details")
            }),

        new(["rename file", "rename the file", "move file to"],
            "RenameFile", CapabilityId.RenameFile,
            text =>
            {
                // Extract "rename X to Y" pattern
                var parts = Regex.Split(text, " to ", RegexOptions.IgnoreCase);
                if (parts.Length >= 2)
                {
                    var oldPath = EntityExtractor.ExtractStringArg(parts[0], "rename file", "rename", "rename the file");
                    var newPath = parts[1].Trim();
                    return new Dictionary<string, object>
                    {
                        ["oldPath"] = oldPath,
                        ["newPath"] = newPath
                    };
                }
                // Fallback: extract single path
                // No new name: leave it out, so argument validation asks for it.
                return new Dictionary<string, object>
                {
                    ["oldPath"] = EntityExtractor.ExtractStringArg(text, "rename file", "rename", "rename the file")
                };
            }),

        // "move C:\a.txt to C:\b.txt", "move notes.txt to Documents". Both ends must be given, and the
        // source must look like a file: "move my meeting to 5 pm" and "move the window to the left" are not.
        new(["move"],
            "MoveFile", CapabilityId.MoveFile,
            text =>
            {
                var move = MoveFileRequest!.Match(text);
                if (!move.Success) return null;
                return new Dictionary<string, object>
                {
                    ["source"] = move.Groups["from"].Value.Trim(),
                    ["destination"] = move.Groups["to"].Value.Trim()
                };
            }),

        new(["copy file", "copy", "copy the file", "duplicate file"],
            "CopyFile", CapabilityId.CopyFile,
            text =>
            {
                // "copy X to Y", "copy X into Y"; a quoted path may itself contain " to ".
                var copy = Regex.Match(text,
                    @"\b(?:copy|duplicate)\s+(?:(?:the\s+)?file\s+)?(?:""(?<from>[^""]+)""|(?<from>.+?))\s+(?:in)?to\s+(?:""(?<to>[^""]+)""|(?<to>.+?))[.!?]?$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (copy.Success)
                    return new Dictionary<string, object>
                    {
                        ["sourcePath"] = copy.Groups["from"].Value.Trim(),
                        ["destinationPath"] = copy.Groups["to"].Value.Trim()
                    };
                // Fallback: extract single path
                var path = EntityExtractor.ExtractStringArg(
                    text, "copy file", "copy", "copy the file", "duplicate file");
                if (Regex.IsMatch(path.Trim(), @"^(copy|that|this|it|)$", RegexOptions.IgnoreCase))
                    return null; // no file named: not a file copy
                // No destination: leave it out, so argument validation asks for it.
                return new Dictionary<string, object> { ["sourcePath"] = path };
            }),

        // -- System settings --------------------------------------------------
        // MUST be BEFORE IntelligentSystemControl to avoid conflicts
        // Enhanced to extract enable/disable state in addition to setting name
        // Expanded with natural language variations
        // BUG-012, BUG-013 FIX: Remove bare "dark mode" patterns to prevent conflict with questions/notes
        // Only keep explicit action patterns
        new(["enable dark mode", "disable dark mode", "turn on dark mode", "turn off dark mode",
             "toggle dark mode", "dark mode on", "dark mode off",
             "make it dark", "make screen dark", "make it light",
             "dark theme", "light theme",
             "enable file extensions", "disable file extensions", "hide file extensions",
             "show file extensions", "hide hidden files", "show hidden files",
             "toggle file extensions", "toggle hidden files",
             "file extensions on", "file extensions off", "extensions",
             "hidden files on", "hidden files off"],
            "ToggleSystemSetting", CapabilityId.ToggleSystemSetting,
            text =>
            {
                var lower   = text.ToLowerInvariant();
                
                // Determine setting
                var setting = lower.Contains("hidden")    ? "showhiddenfiles"
                            : lower.Contains("extension") ? "showfileextensions"
                            : "darkmode";
                
                // Determine enable/disable state
                bool? enable = null;
                if (lower.Contains("enable") || lower.Contains("turn on") || Regex.IsMatch(lower, @"\bon\b") ||
                    (lower.Contains("show") && !lower.Contains("toggle")) ||
                    lower.Contains("make") && (lower.Contains("dark") || lower.Contains("light")))
                {
                    enable = lower.Contains("light") ? false : true;
                }
                else if (lower.Contains("disable") || lower.Contains("turn off") || Regex.IsMatch(lower, @"\boff\b") || 
                         lower.Contains("hide"))
                {
                    enable = false;
                }
                // else: enable remains null (toggle behavior)
                
                var result = new Dictionary<string, object> { ["setting"] = setting };
                if (enable.HasValue)
                {
                    result["enable"] = enable.Value;
                }
                return result;
            }),

        // -- Media control ----------------------------------------------------
        // MUST be BEFORE IntelligentSystemControl to avoid conflicts
        // Expanded with natural language variations
        new(["play music", "play", "start playing", "play something", "start music",
             "pause music", "pause", "pause playback", "pause it",
             "stop music", "stop playback", "stop", "stop it", "stop playing",
             "next song", "skip song", "next", "skip", "skip this", "next track",
             "previous song", "last song", "previous", "go back", "previous track",
             "play pause", "toggle playback",
             "resume", "resume music", "resume playback", "resume the music", "unpause",
             "continue playing", "continue the music"],
            "ControlMediaPlayback", CapabilityId.ControlMediaPlayback,
            text =>
            {
                var lower = text.ToLowerInvariant();
                // Track navigation first: "play next track" is Next, not Play.
                var command = lower.Contains("play pause") || lower.Contains("toggle")           ? "TogglePlayPause"
                            : (lower.Contains("next") || lower.Contains("skip"))                 ? "Next"
                            : (lower.Contains("previous") || lower.Contains("last song") ||
                               lower.Contains("last track") || lower.Contains("go back"))         ? "Previous"
                            : (lower.Contains("resume") || lower.Contains("unpause") ||
                               lower.Contains("continue"))                                        ? "Play"
                            : lower.Contains("pause")                                            ? "Pause"
                            : lower.Contains("stop")                                             ? "Stop"
                            : (lower.Contains("play") || lower.Contains("start"))                 ? "Play"
                            : "TogglePlayPause"; // default
                return new Dictionary<string, object> { ["command"] = command };
            }),

        // -- Window management (ArrangeWindows) --------------------------------
        // MUST be BEFORE IntelligentSystemControl; the ShowDesktop pattern above already
        // claims "show desktop", keeping it away from the desktop-folder branch
        // Expanded with natural language variations
        // -- Close every window ("close all windows" used to only minimize them). Whole command only.
        new(["close all", "close every", "close everything", "quit all", "exit all"],
            "CloseAllWindows", CapabilityId.CloseAllWindows,
            text => Regex.IsMatch(text.Trim().TrimEnd('.', '!'),
                    @"^(?:please\s+)?(?:close|quit|exit)\s+(?:all(?:\s+(?:of\s+)?(?:the|my))?(?:\s+open)?\s+(?:windows|apps|applications|programs)|every\s+(?:open\s+)?(?:window|app|application|program)|everything(?:\s+open)?)(?:\s+(?:now|please))?$",
                    RegexOptions.IgnoreCase)
                ? new Dictionary<string, object>()
                : null),

        // -- Show Desktop (CAP-WIN-008) -- BEFORE ArrangeWindows so the ordinary show-desktop
        // phrase reaches its registered capability instead of a minimize-all layout (A19).
        new(["show desktop", "show my desktop", "show the desktop", "show me the desktop"],
            "ShowDesktop", CapabilityId.ShowDesktop,
            text => new Dictionary<string, object>()),

        new(["tile windows", "arrange windows", "cascade windows", "side by side", 
             "minimize all", "minimize windows", "minimize everything", "minimize all windows",
             "hide all", "hide everything", "hide all windows", "hide windows",
             "clear screen", "clear my screen", "clear the screen",
             "get rid of windows",
             "tile my windows", "tile all windows", "tile the windows", "arrange my windows",
             "arrange the windows", "arrange all windows",
             "restore all windows", "restore my windows", "restore the windows",
             "restore windows", "unminimize all", "undo minimize all", "bring back all windows",
             "bring back my windows", "bring my windows back", "show all windows", "show my windows"],
            "ArrangeWindows", CapabilityId.ArrangeWindows,
            text =>
            {
                var lower = text.ToLowerInvariant();
                // Restore-all first: "restore"/"bring back"/"show ... windows" must not fall into
                // the minimize default below.
                var layout = Regex.IsMatch(lower, @"\b(?:restore|unminimize|undo minimize|bring (?:back|my windows back)|show (?:all|my) windows)\b")
                                                                                                  ? "restoreall"
                           : lower.Contains("cascade")                                           ? "cascade"
                           : lower.Contains("side by side") || lower.Contains("vertical")         ? "vertical"
                           : lower.Contains("tile")                                               ? "tile"
                           : "minimizeall"; // default for minimize/hide/clear
                return new Dictionary<string, object> { ["layout"] = layout };
            }),

        // -- Clipboard productivity -------------------------------------------
        // MUST be BEFORE IntelligentSystemControl to avoid conflicts
        new(["save clipboard note", "capture clipboard", "note this", "save this note"],
            "CaptureClipboardNote", CapabilityId.CaptureClipboardNote,
            text => new Dictionary<string, object>()),  // No args - reads from clipboard

        // -- Memory search -- before IntelligentSystemControl, whose "search my" would
        //    otherwise turn it into a file search.
        new(["search my memory", "search your memory", "search memory", "search memories"],
            "RecallMemory", CapabilityId.RecallMemory,
            text => new Dictionary<string, object>
            {
                ["query"] = Regex.Replace(EntityExtractor.ExtractStringArg(
                    text, "search my memory", "search your memory", "search memories", "search memory"),
                    @"^\s*(?:for|about)\s+", "", RegexOptions.IgnoreCase).Trim()
            }),

        // -- Search by file name -- before IntelligentSystemControl's "find files".
        new(["find files named", "find file named", "find a file named", "find files called",
             "find file called", "find a file called", "search for a file named", "search for a file called"],
            "SearchFiles", CapabilityId.SearchFiles,
            text =>
            {
                // A named folder limits the search. One that can't be found is reported by the
                // handler, never silently widened to the whole profile.
                var m = Regex.Match(text,
                    @"\b(?:named|called)\s+(?:""(?<name>[^""]+)""|[""']?(?<name>[^""'\s]+))" +
                    @"(?:.*?\s(?:in|inside|under|within)\s+(?:(?:my|the)\s+)?(?:folder\s+)?(?<folder>""[^""]+""|.+?)(?:\s+folder)?)?[\s.!?]*$",
                    RegexOptions.IgnoreCase);
                if (!m.Success) return null;
                var found = new Dictionary<string, object> { ["query"] = $"*{m.Groups["name"].Value}*" };
                var folder = m.Groups["folder"].Value.Trim().Trim('"', '\'');
                if (folder.Length > 0 && !Regex.IsMatch(folder, @"^(?:(?:this|my|the)\s+)?(?:computer|laptop|pc|system)$", RegexOptions.IgnoreCase))
                    found["searchPath"] = folder;
                return found;
            }),

        // -- Intelligent System Control -- (folders, files, local search) -----
        // AFTER specific commands (settings, media, window management, clipboard)
        // "show desktop" is claimed by the ShowDesktop pattern above (A19), never by this pattern.
        // REMOVED "show file extensions", "show hidden files" - conflicts with ToggleSystemSetting
        new(["find my", "search my", "where is my", "where are my", "locate my",
             "go to my", "take me to", "access my", "open my",
             "open downloads", "open documents", "open pictures", "open desktop",
             "open music", "open videos", "open folder", "open temp",
             "show downloads", "show pictures", "show documents", "show music",
             "downloads folder", "documents folder", "pictures folder", "desktop folder",
             "music folder", "videos folder", "temp folder",
             "find file", "find files", "search file", "search files", "find invoice",
             "find document", "find photo", "find image", "find video", "find music",
             "look for", "locate",
             " downloads", " documents", " pictures", " desktop", " music", " videos",
             " temp", " appdata", " program files"],
            "IntelligentSystemControl", CapabilityId.IntelligentSystemControl,
            text => new Dictionary<string, object>
            {
                ["Query"] = text
            }),

        // -- Files (legacy) ---------------------------------------------------
        new(["search for files", "look for files"],
            "SearchFiles", CapabilityId.SearchFiles,
            text => new Dictionary<string, object>
            {
                ["query"] = EntityExtractor.ExtractFilePattern(text)
            }),

        // -- Screenshot --------------------------------------------------------
        new(["take screenshot", "take a screenshot", "screenshot", "capture screen",
             "capture the screen", "capture my screen", "screen capture", "print screen", "snap screen",  // BUG-019 FIX
             "take a picture of my screen", "capture window"],
            "TakeScreenshot", CapabilityId.TakeScreenshot,
            text =>
            {
                var lower = text.ToLowerInvariant();
                var mode = lower.Contains("window") ? "window" : "full";
                return new Dictionary<string, object> { ["mode"] = mode };
            }),

        new(["export diagnostic logs"], "ExportDiagnosticLogs", CapabilityId.ExportDiagnosticLogs,
            text =>
            {
                var match = Regex.Match(text, @"^export diagnostic logs(?:\s+to\s+(?<path>.+))?[?!]?$", RegexOptions.IgnoreCase);
                if (!match.Success) return null;
                var path = match.Groups["path"].Value.Trim().Trim('"', '\'');
                return path.Length == 0 ? new Dictionary<string, object>()
                    : new Dictionary<string, object> { ["outputPath"] = path };
            }),

        // -- Vision Analysis ---------------------------------------------------
        new(["what's on my screen", "what is on my screen", "describe my screen", "analyze screenshot",
             "what do you see", "what do you see on my screen", "screen analysis", "analyze this screen",
             "tell me what's on screen", "describe what you see", "what am i looking at"],
            "AnalyzeScreenshot", CapabilityId.AnalyzeScreenshot,
            text => new Dictionary<string, object>()),

        new(["find images like", "find similar images", "search for similar images", "find similar photos",
             "search for images like", "find photos like", "search similar photos", "image search",
             "find images similar to"],
            "FindSimilarImages", CapabilityId.FindSimilarImages,
            text =>
            {
                // Try to extract a file path from the command
                var pathMatch = System.Text.RegularExpressions.Regex.Match(text,
                    @"(?:like|to)\s+([a-z]:\\[\w\\.-]+|""[^""]+"")",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                
                var referencePath = pathMatch.Success
                    ? pathMatch.Groups[1].Value.Trim('"')
                    : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                
                return new Dictionary<string, object>
                {
                    ["referenceImagePath"] = referencePath,
                    ["searchDirectory"] = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
                };
            }),

        // -- "force close X" -- the user asked to end X forcibly. It must precede the graceful
        // "close X" rules below, which would otherwise close only its window.
        new(["force close", "force quit", "force kill", "force stop", "forcefully close", "forcefully quit"],
            "TerminateProcess", CapabilityId.TerminateProcess,
            text =>
            {
                var name = EntityExtractor.ExtractProcessName(text);
                return name.Length == 0 || name.Contains(' ') && Regex.IsMatch(name, @"\b(?:and|then)\b", RegexOptions.IgnoreCase)
                    ? null
                    : new Dictionary<string, object> { ["processName"] = name, ["force"] = true };
            }),

        // -- Window management ------------------------------------------------
        // IMPORTANT: "close window" patterns must come BEFORE "terminate" to prefer graceful close
        new(["close window", "close the window", "close this window",
             "close app", "close the app", "close application",
             "close notepad", "close chrome", "close brave", "close firefox", "close edge",
             "close explorer", "close word", "close excel", "close outlook",
             "close teams", "close spotify", "close discord", "close slack", "close zoom",
             "close vscode", "close visual studio", "close terminal", "close powershell",
             "close downloads", "close documents", "close pictures",
             "exit app", "exit application", "quit app", "quit application"],
            "CloseWindow", CapabilityId.CloseWindow,
            text => new Dictionary<string, object>
            {
                ["windowPattern"] = EntityExtractor.ExtractWindowTarget(text)
            }),

        new(["close", "quit", "exit", "shut down", "shutdown"],
            "CloseWindow", CapabilityId.CloseWindow,
            text =>
            {
                var m = Regex.Match(text.Trim().TrimEnd('.', '!'), @"^(?:close|quit|exit|shut\s*down)\s+(?<t>[\w .'-]{2,40})$", RegexOptions.IgnoreCase);
                if (!m.Success) return null;
                var target = m.Groups["t"].Value;
                if (Regex.IsMatch(target,
                        @"\b(?:and|then|tab|tabs|all|everything|it|that|reminders?|notes?|timers?|alarms?|workflows?|plans?|jarvis|yourself|full\s*screen|computer|pc|laptop|system|windows)\b",
                        RegexOptions.IgnoreCase))
                    return null;
                return new Dictionary<string, object>
                {
                    ["windowPattern"] = EntityExtractor.ExtractWindowTarget(Regex.Replace(text.Trim(), @"^(?:quit|exit|shut\s*down)\b", "close", RegexOptions.IgnoreCase))
                };
            }),

        new(["minimize window", "minimize the window", "minimize this window", 
             "minimize", "hide window", "hide",
             "minimize chrome", "minimize brave", "minimize firefox", "minimize edge",
             "minimize notepad", "minimize word", "minimize excel", "minimize outlook",
             "minimize teams", "minimize spotify", "minimize discord", "minimize vscode",
             "minimize visual studio", "minimize explorer", "minimize terminal", "minimize powershell",
             "minimize downloads", "minimize documents", "minimize pictures",
             "hide chrome", "hide brave", "hide firefox", "hide edge"],
            "MinimizeWindow", CapabilityId.MinimizeWindow,
            text => new Dictionary<string, object>
            {
                ["windowPattern"] = EntityExtractor.ExtractWindowTarget(text)
            }),

        new(["maximize window", "maximize the window", "maximize this window",
             "maximize", "fullscreen",
             "maximize chrome", "maximize brave", "maximize firefox", "maximize edge",
             "maximize notepad", "maximize word", "maximize excel", "maximize outlook",
             "maximize teams", "maximize spotify", "maximize discord", "maximize vscode",
             "maximize visual studio", "maximize explorer", "maximize terminal", "maximize powershell",
             "maximize downloads", "maximize documents", "maximize pictures"],
            "MaximizeWindow", CapabilityId.MaximizeWindow,
            text => new Dictionary<string, object>
            {
                ["windowPattern"] = EntityExtractor.ExtractWindowTarget(text)
            }),

        new(["restore", "restore window", "restore the window", "unmaximize", "unminimize"],
            "RestoreWindow", CapabilityId.RestoreWindow,
            text => new Dictionary<string, object>
            {
                ["windowPattern"] = EntityExtractor.ExtractStringArg(
                    text, "restore", "restore window", "restore the window", "unmaximize", "unminimize")
            }),

        // NOTE: "show desktop" phrases route to ShowDesktop (CAP-WIN-008) through their own
        // pattern near the ArrangeWindows entry (A19) — no ArrangeWindows fallback here.

        new(["focus", "switch to", "switch back to ", "bring up", "show window"],
            "FocusWindow", CapabilityId.FocusWindow,
            text => new Dictionary<string, object>
            {
                ["windowPattern"] = EntityExtractor.ExtractStringArg(
                    text, "switch back to", "focus", "switch to", "bring up", "show window")
            }),

        // BUG-005, BUG-006 FIX: Add more comprehensive window/process list patterns
        // MUST come BEFORE generic "open"/"launch" to prevent false LaunchApplication matches
        new(["list windows", "show windows", "what's open", "what is open",
             "what windows are open", "list open windows", "show open windows",
             "show open apps", "what apps are open", "list open",
             "list running apps", "list running applications", "list running programs",
             "what apps are running", "which apps are running", "what programs are running",
             "which programs are running", "what applications are running", "which applications are running",
             "what application is running", "which application is running",
             "what applications are open", "which applications are open",
             "show running apps", "running apps",
             "which windows are open", "which windows do i have open", "what windows do i have open",
             "खुले हुए विंडो दिखाओ", "खुली हुई विंडो दिखाओ", "खुले विंडो दिखाओ", "खुली विंडो दिखाओ",
             "kaun si windows khuli hain", "kaunsi windows khuli hain", "khuli windows dikhao"],
            "ListOpenWindows", CapabilityId.ListOpenWindows,
            _ => new Dictionary<string, object> { ["includeMinimized"] = true }),

        // -- Negation handling -- MUST come BEFORE "open"/"launch" patterns --
        // Matches "don't open X", "do not open X", "never open X", etc.
        // Returns a special "NegatedCommand" intent so orchestrator can respond appropriately
        new(["don't open", "do not open", "never open",
             "don't launch", "do not launch", "never launch",
             "don't start", "do not start", "never start",
             "don't run", "do not run", "never run",
             "don't close", "do not close", "never close",
             "don't quit", "do not quit", "never quit",
             "don't terminate", "do not terminate", "never terminate",
             "don't kill", "do not kill", "never kill",
             "don't delete", "do not delete", "never delete",
             "don't remove", "do not remove", "never remove",
             "don't create", "do not create", "never create",
             "don't make", "do not make", "never make",
             "don't set", "do not set", "never set",
             "don't change", "do not change", "never change",
             "don't turn on", "do not turn on", "never turn on",
             "don't turn off", "do not turn off", "never turn off",
             "don't enable", "do not enable", "never enable",
             "don't disable", "do not disable", "never disable"],
            "NegatedCommand", default(CapabilityId),
            text =>
            {
                var lower = text.ToLowerInvariant();
                var originalIntent = "Unknown";
                
                // Extract the action that was negated
                if (lower.Contains("open")) originalIntent = "LaunchApplication";
                else if (lower.Contains("launch")) originalIntent = "LaunchApplication";
                else if (lower.Contains("start")) originalIntent = "LaunchApplication";
                else if (lower.Contains("run")) originalIntent = "LaunchApplication";
                else if (lower.Contains("close")) originalIntent = "CloseWindow";
                else if (lower.Contains("quit")) originalIntent = "CloseWindow";
                else if (lower.Contains("terminate")) originalIntent = "TerminateProcess";
                else if (lower.Contains("kill")) originalIntent = "TerminateProcess";
                else if (lower.Contains("delete")) originalIntent = "DeleteFile";
                else if (lower.Contains("remove")) originalIntent = "DeleteFile";
                else if (lower.Contains("create")) originalIntent = "CreateFile";
                else if (lower.Contains("make")) originalIntent = "CreateFile";
                else if (lower.Contains("set")) originalIntent = "SetSystemVolume";
                else if (lower.Contains("change")) originalIntent = "SetSystemVolume";
                else if (lower.Contains("turn on")) originalIntent = "SetPowerState";
                else if (lower.Contains("turn off")) originalIntent = "SetPowerState";
                else if (lower.Contains("enable")) originalIntent = "ToggleSystemSetting";
                else if (lower.Contains("disable")) originalIntent = "ToggleSystemSetting";
                
                return new Dictionary<string, object>
                {
                    ["originalIntent"] = originalIntent,
                    ["negated"] = true
                };
            }),

        // -- "run a health check" -- diagnostics, not an application called "a health check".
        new(["run a health check", "run health check", "run a system check", "run system check",
             "run diagnostics", "run a diagnostic", "start a health check", "do a health check"],
            "GetSystemHealthReport", CapabilityId.GetSystemHealthReport,
            _ => new Dictionary<string, object>()),

        // -- "run workflow X" -- a named workflow, not an application called "workflow X".
        new(["run workflow", "run the workflow", "start workflow", "start the workflow",
             "execute workflow", "execute the workflow"],
            "RunWorkflow", CapabilityId.RunWorkflow,
            text =>
            {
                var name = EntityExtractor.ExtractStringArg(text, "run the workflow", "run workflow",
                    "start the workflow", "start workflow", "execute the workflow", "execute workflow")
                    .Trim().TrimEnd('.', '!', '?').Trim('"', '\'');
                return name.Length == 0 ? null : new Dictionary<string, object> { ["DefinitionId"] = name };
            }),

        // An explicit HTTP(S) IP URL can include ports, query strings and file-like paths.
        new(["open", "launch"],
            "NavigateBrowser", CapabilityId.NavigateBrowser,
            text =>
            {
                var target = EntityExtractor.ExtractStringArg(text, "open", "launch").Trim().Trim('"', '\'');
                if (target.Any(char.IsWhiteSpace) || !Uri.TryCreate(target, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                    uri.HostNameType is not (UriHostNameType.IPv4 or UriHostNameType.IPv6))
                    return null;

                return new Dictionary<string, object> { ["Url"] = target };
            }),

        // -- "open notes.txt" -- a document name with an extension is a file, not an application.
        new(["open", "launch"],
            "OpenFile", CapabilityId.OpenFile,
            text =>
            {
                var target = EntityExtractor.ExtractStringArg(text, "open", "launch").Trim().TrimEnd('.', '!', '?').Trim('"', '\'');
                return Regex.IsMatch(target, @"\.(txt|docx?|xlsx?|pptx?|pdf|png|jpe?g|gif|bmp|csv|md|json|log|rtf|odt|mp3|mp4|wav|zip)$", RegexOptions.IgnoreCase)
                    ? new Dictionary<string, object> { ["path"] = target }
                    : null;
            }),

        // -- "open <domain>" -- a bare domain is a website, not an application.
        //    Returns null (falls through to LaunchApplication) for anything else.
        new(["open", "launch"],
            "NavigateBrowser", CapabilityId.NavigateBrowser,
            text =>
            {
                var target = EntityExtractor.ExtractStringArg(text, "open", "launch").Trim().TrimEnd('.', '!', '?');
                return Regex.IsMatch(target, @"^(https?://)?(www\.)?[a-z0-9-]+(\.[a-z0-9-]+)*\.[a-z]{2,24}(/\S*)?$", RegexOptions.IgnoreCase)
                       && !Regex.IsMatch(target, @"\.(exe|txt|docx?|xlsx?|pptx?|pdf|png|jpe?g|lnk|bat|ps1|msc|cpl|json|log|csv|md|zip)$", RegexOptions.IgnoreCase)
                    ? new Dictionary<string, object> { ["Url"] = EntityExtractor.ExtractUrl(target) }
                    : null;
            }),

        // -- App launch -- LAST of the "open" group � only reaches here when
        //    no more-specific pattern (folder, browser, file) matched above --
        new(["open", "launch", "start", "run"],
            "LaunchApplication", CapabilityId.LaunchApplication,
            text =>
            {
                var appId = EntityExtractor.ExtractStringArg(
                    text, "open", "launch", "start", "run");
                if (!text.Contains('"'))
                {
                    appId = Regex.Replace(appId.TrimEnd('.', '!', '?'),
                        @"\s+for me\s*$", "", RegexOptions.IgnoreCase);
                    appId = Regex.Replace(appId,
                        @"^(?:the\s+)?(?:app|application|program)\s+(?:called|named)\s+",
                        "", RegexOptions.IgnoreCase);
                }
                // "open the first result", "open the next video" point at something on screen, not an app.
                if (Regex.IsMatch(appId.Trim(), @"^(?:the\s+)?(?:first|second|third|top|next|last|previous)\s+(?:result|link|video|song|one|item|search\s+result)s?$",
                        RegexOptions.IgnoreCase))
                    return null;
                // "start a 30 second timer" is a timer (matched further down), not an app.
                if (Regex.IsMatch(appId, @"\btimer$", RegexOptions.IgnoreCase))
                    return null;
                // The generic open/launch pattern runs after every specific parser, so a sentence
                // they declined ("open YouTube in my browser", "open that folder", "open C:\x")
                // reaches here as a target string. Launch only plausible application names: paths,
                // relational phrases and demonstratives are not applications.
                appId = appId.Trim();
                // An explicitly identified executable path is a supported launch form; policy judges its risk.
                if (Regex.IsMatch(appId, @"^(?:[a-zA-Z]:[\\/]|\\\\)[^""<>|?*\r\n]+\.exe$", RegexOptions.IgnoreCase))
                    return new Dictionary<string, object> { ["appIdentifier"] = appId };
                var knownApp = EntityExtractor.IsKnownApplicationName(appId);
                if (appId.Length == 0 ||
                    appId.IndexOfAny(['/', '\\', ':', '?', '*', '<', '>', '|']) >= 0 ||
                    Regex.IsMatch(appId, @"^(?:that|this|it|those|these|them)(?:\s+|$)", RegexOptions.IgnoreCase) ||
                    !knownApp && Regex.IsMatch(appId, @"\b(?:in|on|at|from|to|with|into|inside|using)\b", RegexOptions.IgnoreCase) ||
                    Regex.IsMatch(appId, @"^(?:folder|file|browser|window|tab|website|webpage|url|document)s?$|\s+(?:folder|file|browser|window|tab|website|webpage|url|document)s?$", RegexOptions.IgnoreCase) ||
                    Regex.IsMatch(appId, @"\b(?:folder|file|browser|window|tab|website|webpage|url|document)s?\s+(?:in|on|at|from|to|with|into|inside|using)\b", RegexOptions.IgnoreCase))
                    return null;
                var normalized = EntityExtractor.NormalizeApplicationName(appId);
                return new Dictionary<string, object>
                {
                    ["appIdentifier"] = normalized
                };
            }),

        // -- Process termination ----------------------------------------------
        new(["end task", "end the task"],
            "TerminateProcess", CapabilityId.TerminateProcess,
            text =>
            {
                var m = Regex.Match(text.Trim(), @"^end\s+(?:the\s+)?task\s+(?:for\s+|of\s+)?(?<p>.+?)[.!]?$", RegexOptions.IgnoreCase);
                if (!m.Success) return null;
                var name = EntityExtractor.ExtractProcessName(m.Groups["p"].Value);
                return name.Length == 0 ? null
                    : new Dictionary<string, object> { ["processName"] = name, ["force"] = false };
            }),

        new(["kill", "terminate", "end process", "force close", "force quit"],
            "TerminateProcess", CapabilityId.TerminateProcess,
            text => new Dictionary<string, object>
            {
                ["processName"] = EntityExtractor.ExtractProcessName(text),
                ["force"]       = text.ToLowerInvariant().Contains("force")
            }),

        // -- Timer: "set a timer for 5 minutes" is a reminder that says the time is up --
        new(["timer"],
            "CreateReminder", CapabilityId.CreateReminder,
            text =>
            {
                var clean = text.Trim().TrimEnd('.', '!');
                var m = Regex.Match(clean,
                    @"^(?:please\s+)?(?:set|start|create|put)\s+(?:(?:a|an|the)\s+)?timer\s+(?:for|of)\s+(?<n>\d+(?:\.\d+)?)\s*(?<u>seconds?|secs?|minutes?|mins?|hours?|hrs?)$",
                    RegexOptions.IgnoreCase);
                if (!m.Success)
                    m = Regex.Match(clean,
                        @"^(?:please\s+)?(?:set|start|create|put)\s+(?:a|an)\s+(?<n>\d+(?:\.\d+)?)[\s-]*(?<u>seconds?|secs?|minutes?|mins?|hours?|hrs?)\s+timer$",
                        RegexOptions.IgnoreCase);
                if (!m.Success) return null;
                var n = double.Parse(m.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture);
                var unit = m.Groups["u"].Value.ToLowerInvariant();
                var duration = unit.StartsWith('s') ? TimeSpan.FromSeconds(n)
                             : unit.StartsWith('h') ? TimeSpan.FromHours(n) : TimeSpan.FromMinutes(n);
                if (duration < TimeSpan.FromSeconds(5) || duration > TimeSpan.FromHours(24)) return null;
                var label = unit.StartsWith('s') ? "second" : unit.StartsWith('h') ? "hour" : "minute";
                return new Dictionary<string, object>
                {
                    ["message"]   = $"Your {n:0.#}-{label} timer is up",
                    ["fireAtUtc"] = DateTimeOffset.Now.Add(duration).ToString("O"),
                };
            }),

        // -- Reminders --------------------------------------------------------
        new(["remind me", "set reminder", "set a reminder", "create reminder",
             "remind me to", "add a reminder"],
            "CreateReminder", CapabilityId.CreateReminder,
            text =>
            {
                var (message, fireAtUtc, delayMinutes, recurrenceType, recurrenceCron) =
                    EntityExtractor.ExtractReminderComponents(text);
                var dict = new Dictionary<string, object> { ["message"] = message };
                if (fireAtUtc is not null)    dict["fireAtUtc"]    = fireAtUtc;
                if (delayMinutes.HasValue)    dict["delayMinutes"] = delayMinutes.Value;
                if (recurrenceType is not null)  dict["recurrenceType"] = recurrenceType;
                if (recurrenceCron is not null)  dict["recurrence"] = recurrenceCron;

                // No time found: not a reminder JARVIS can set without guessing ("what did you remind me about").
                // Never invent a time; the AI path (or the parser's question) handles it.
                if (fireAtUtc is null && !delayMinutes.HasValue && recurrenceType is null)
                    return null;

                return dict;
            }),

        new(["cancel reminder", "cancel the reminder", "delete reminder", "cancel schedule"],
            "CancelSchedule", CapabilityId.CancelSchedule,
            text => new Dictionary<string, object>
            {
                ["scheduleId"] = EntityExtractor.ExtractStringArg(
                    text, "cancel reminder", "cancel the reminder", "delete reminder", "cancel schedule")
            }),

        new(["cancel workflow run", "cancel the workflow run"],
            "CancelWorkflowRun", CapabilityId.CancelWorkflowRun,
            text => Guid.TryParse(EntityExtractor.ExtractStringArg(text,
                    "cancel the workflow run", "cancel workflow run").Trim().TrimEnd('.', '!', '?'), out var id)
                ? new Dictionary<string, object> { ["runId"] = id.ToString() }
                : null),

        // Bare verb + GUID patterns (for pronoun resolution follow-ups)
        new(["cancel ", "delete ", "remove "],
            "CancelSchedule", CapabilityId.CancelSchedule,
            text =>
            {
                // "delete memory <id>" / "delete note <id>" are not reminders.
                if (Regex.IsMatch(text, @"\b(memor(y|ies)|notes?|files?|folders?)\b", RegexOptions.IgnoreCase))
                    return null;
                var guid = EntityExtractor.ExtractGuid(text);
                if (guid.HasValue)
                    return new Dictionary<string, object> { ["scheduleId"] = guid.Value.ToString() };
                return null; // No GUID found - don't match this pattern
            }),

        // -- Reminders: List & Get --------------------------------------------
        new(["list reminders", "show reminders", "show my reminders", "what reminders",
             "list my reminders", "list pending reminders", "show pending reminders",
             "list active reminders", "show active reminders", "list upcoming reminders",
             "show upcoming reminders", "what are my reminders", "remind me what i have"],
            "ListReminders", CapabilityId.ListReminders,
            _ => new Dictionary<string, object> { ["includeDisabled"] = false }),

        new(["list all reminders", "show all reminders", "list cancelled reminders",
             "show cancelled reminders", "list disabled reminders", "show disabled reminders",
             "list deleted reminders", "include cancelled reminders"],
            "ListReminders", CapabilityId.ListReminders,
            _ => new Dictionary<string, object> { ["includeDisabled"] = true }),

        new(["get reminder", "show reminder", "reminder details"],
            "GetReminder", CapabilityId.GetReminder,
            text => new Dictionary<string, object>
            {
                ["scheduleId"] = EntityExtractor.ExtractStringArg(
                    text, "get reminder", "show reminder", "reminder details")
            }),

        // -- Reminders: Modify ------------------------------------------------------
        new(["modify reminder", "change reminder", "update reminder", "reschedule reminder",
             "postpone reminder", "move reminder"],
            "ModifyReminder", CapabilityId.ModifyReminder,
            text =>
            {
                var guid = EntityExtractor.ExtractGuid(text);
                var dict = new Dictionary<string, object>();
                if (guid.HasValue)
                    dict["scheduleId"] = guid.Value.ToString();
                return dict;
            }),

        // Bare verb + GUID patterns (for pronoun resolution follow-ups)
        new(["modify ", "change ", "update ", "reschedule ", "postpone ", "move "],
            "ModifyReminder", CapabilityId.ModifyReminder,
            text =>
            {
                // Pronoun resolution places the schedule ID immediately after the verb.
                // A GUID elsewhere may belong to an explicit target of another capability.
                var target = Regex.Match(text, @"^(?:modify|change|update|reschedule|postpone|move)\s+(?:the\s+)?(?<id>\S+)",
                    RegexOptions.IgnoreCase);
                return target.Success && Guid.TryParse(target.Groups["id"].Value, out var id)
                    ? new Dictionary<string, object> { ["scheduleId"] = id.ToString() }
                    : null;
            }),

        // -- Reminders: Snooze ----------------------------------------------------
        new(["snooze reminder", "snooze the reminder", "remind me later"],
            "SnoozeReminder", CapabilityId.SnoozeReminder,
            text =>
            {
                var guid = EntityExtractor.ExtractGuid(text);
                var snoozeMinutes = EntityExtractor.ExtractSnoozeMinutes(text) ?? 10.0;
                var dict = new Dictionary<string, object> { ["snoozeMinutes"] = snoozeMinutes };
                if (guid.HasValue)
                    dict["scheduleId"] = guid.Value.ToString();
                return dict;
            }),

        // Bare verb + GUID patterns (for pronoun resolution follow-ups)
        new(["snooze "],
            "SnoozeReminder", CapabilityId.SnoozeReminder,
            text =>
            {
                var guid = EntityExtractor.ExtractGuid(text);
                if (!guid.HasValue)
                    return null; // No GUID found - don't match this pattern
                var snoozeMinutes = EntityExtractor.ExtractSnoozeMinutes(text) ?? 10.0;
                var dict = new Dictionary<string, object> { ["snoozeMinutes"] = snoozeMinutes };
                dict["scheduleId"] = guid.Value.ToString();
                return dict;
            }),

        new(["list running processes", "show running processes", "what's running"],
            "ListRunningProcesses", CapabilityId.ListRunningProcesses,
            _ => new Dictionary<string, object>()),

        // -- Quick Notes ------------------------------------------------------
        // Must be BEFORE generic "search for" / "look up" catch-alls.
        // ADR-021: deterministic � never routes to AI for simple note storage.
        new(["save a note", "save note", "make a note", "take a note", "keep a note",
             "store a note", "add a note", "create a note", "note this down",
             "jot down", "jot this down", "jot this", "write this down",
             "remember this:", "remember that", "note:", "note that"],
            "CreateQuickNote", CapabilityId.CreateQuickNote,
            text =>
            {
                // Strip the command trigger to isolate the note body
                var noteText = EntityExtractor.ExtractStringArg(text,
                    "save a note", "save note", "make a note", "take a note", "keep a note",
                    "store a note", "add a note", "create a note", "note this down",
                    "jot down", "jot this down", "jot this", "write this down",
                    "remember this:", "remember that", "note:", "note that");
                // Strip leading colon that users naturally type (e.g. "note: buy milk")
                noteText = noteText.TrimStart(':', ' ');
                return new Dictionary<string, object> { ["text"] = noteText.Trim() };
            }),

        new(["what do you remember", "what do you know about", "what have you stored about",
             "tell me about", "tell me what you know about", "recall", "remember when", 
             "search memory", "what did I tell you about", "do you remember my"],
            "RecallMemory", CapabilityId.RecallMemory,
            text => new Dictionary<string, object>
            {
                ["query"] = RecallQuery(text, EntityExtractor.ExtractStringArg(
                    text, "what do you remember", "what do you know about", "what have you stored about",
                    "tell me about", "tell me what you know about", "recall", "remember when", 
                    "search memory", "what did I tell you about", "do you remember my"))
            }),

        // BUG-003 FIX: Improve DeleteMemory to handle natural language queries
        new(["forget that", "forget about", "delete memory", "delete that memory", "remove memory"],
            "DeleteMemory", CapabilityId.DeleteMemory,
            text =>
            {
                var guid = EntityExtractor.ExtractGuid(text);
                // Extract the memory content after "forget that" / "forget about"
                var query = EntityExtractor.ExtractStringArg(
                    text, "forget that", "forget about", "delete memory", "delete that memory", "remove memory",
                    "I said ", "I told you ");
                
                var dict = new Dictionary<string, object>();
                if (guid.HasValue)
                    dict["recordId"] = guid.Value.ToString();
                else if (!string.IsNullOrWhiteSpace(query) && query.Length > 3)
                    dict["query"] = query;
                
                return dict;
            }),

        // CorrectMemory - deterministic patterns for common corrections
        new(["correct that", "correct this", "update that memory", "fix that memory", "change that memory"],
            "CorrectMemory", CapabilityId.CorrectMemory,
            text =>
            {
                var guid = EntityExtractor.ExtractGuid(text);
                var body = Regex.Replace(text, @"^.*?\b(?:correct (?:that|this)|(?:update|fix|change) that memory)\s*",
                    "", RegexOptions.IgnoreCase);
                var parts = new Regex(@"\s+(?:to|with)\s+", RegexOptions.IgnoreCase).Split(body, 2);
                var dict = new Dictionary<string, object>();
                if (guid.HasValue)
                    dict["recordId"] = guid.Value.ToString();
                else if (parts.Length == 2)
                    dict["query"] = parts[0].Trim();
                if (parts.Length == 2)
                    dict["correctedContent"] = parts[1].Trim();

                return dict;
            }),

        // -- System health ----------------------------------------------------
        new(["system health", "system status", "how is my pc", "how is my computer",
             "computer performance", "pc stats", "system info",
             "how is my laptop", "laptop health", "computer health", "pc health", "health check",
             "laptop performance", "check my laptop", "check my computer", "check my pc",
             "laptop is in good shape", "computer is in good shape", "pc is in good shape",
             "laptop in good shape", "computer in good shape", "pc in good shape",
             "मेरे कंप्यूटर की जानकारी बताओ", "कंप्यूटर की जानकारी बताओ", "मेरे लैपटॉप की जानकारी बताओ",
             "mere computer ki jankari batao", "mere laptop ki jankari batao"],
            "GetSystemHealthReport", CapabilityId.GetSystemHealthReport,
            _ => new Dictionary<string, object>()),

        // -- System information (individual capabilities) ---------------------
        new(["cpu usage", "cpu info", "processor usage", "how much cpu"],
            "GetCpuInfo", CapabilityId.GetCpuInfo,
            _ => new Dictionary<string, object>()),

        new(["memory usage", "ram usage", "memory info", "ram info", "how much ram", "how much memory"],
            "GetMemoryInfo", CapabilityId.GetMemoryInfo,
            _ => new Dictionary<string, object>()),

        new(["disk space", "storage space", "disk usage", "drive space", "how much disk space", "storage info"],
            "GetDiskInfo", CapabilityId.GetDiskInfo,
            text => DriveRequestParser.TryParse(text) is { IsAmbiguous: false } request
                ? request.ToArguments()
                : new Dictionary<string, object>()),

        new(["battery", "battery status", "battery level", "battery info", "how much battery", "battery percentage",
             "बैटरी कितनी है", "बैटरी कितनी बची है"],
            "GetBatteryInfo", CapabilityId.GetBatteryInfo,
            _ => new Dictionary<string, object>()),

        // BUG-006 FIX: Add comprehensive process list patterns including "what processes are running"
        new(["list processes", "running processes", "show processes", "process list", 
             "what processes are running", "what processes", "show running processes",
             "list running processes", "what's running"],
            "ListProcesses", CapabilityId.ListProcesses,
            _ => new Dictionary<string, object>()),

        new(["network status", "network info", "ip address", "my ip", "network adapters", "show network", "connection status"],
            "GetNetworkInfo", CapabilityId.GetNetworkInfo,
            _ => new Dictionary<string, object>()),

        // -- NET capabilities (CAP-NET-xxx) � OpenUrl -------------------------
        new(["open url", "go to", "browse to", "navigate to", "open website",
             "open http", "open https", "open www"],
            "OpenUrl", CapabilityId.OpenUrl,
            text =>
            {
                var lower = text.ToLowerInvariant();
                var triggers = new[] { "open url", "go to", "browse to", "navigate to",
                                       "open website", "open http", "open https", "open www" };
                var url = text.Trim();
                foreach (var t in triggers)
                {
                    if (lower.StartsWith(t))
                    {
                        url = text.Substring(t.Length).Trim();
                        break;
                    }
                }
                if (string.IsNullOrWhiteSpace(url)) url = "https://google.com";
                if (!url.Contains("://")) url = "https://" + url;
                return new Dictionary<string, object> { ["url"] = url };
            }),

        // -- Time and date ----------------------------------------------------
        new(["what time is it", "current time", "what's the time", "tell me the time",
             "what time", "time now", "what is the time"],
            "GetCurrentTime", CapabilityId.GetCurrentTime,
            _ => new Dictionary<string, object>()),

        new(["what's the date", "what is the date", "current date", "today's date",
             "what day is it", "what's today", "what is today"],
            "GetCurrentTime", CapabilityId.GetCurrentTime,
            _ => new Dictionary<string, object>()),

        new(["set config", "change setting"],
            "SetConfigValue", CapabilityId.SetConfigValue,
            text => new Dictionary<string, object>
            {
                ["key"]   = "Shell:AlwaysOnTop",
                ["value"] = text.ToLowerInvariant().Contains("off") ? "false" : "true"
            }),

        // BUG-002 FIX: Add deterministic config query pattern
        new(["get config", "read config", "show config", "config value", "get setting"],
            "GetConfigValue", CapabilityId.GetConfigValue,
            text =>
            {
                // Extract config key from patterns like "get config value for X" or "show config X"
                var keyPart = EntityExtractor.ExtractStringArg(
                    text, "get config", "read config", "show config", "config value", "get setting",
                    "for ", "of ", "value for ");
                if (keyPart.StartsWith("for ", StringComparison.OrdinalIgnoreCase))
                    keyPart = keyPart[4..].Trim();
                else if (keyPart.StartsWith("of ", StringComparison.OrdinalIgnoreCase))
                    keyPart = keyPart[3..].Trim();
                return new Dictionary<string, object> { ["key"] = keyPart };
            }),

        // BUG-004 FIX: Add "summarize" deterministic routing to AI summarization
        // REFINED: Only match text summarization, not external data queries
        new(["summarize this", "summarize the above", "summarize the text", 
             "summary of this", "give me a summary of this", "condense this"],
            "SummarizeText", CapabilityId.SummarizeText,
            text =>
            {
                var content = EntityExtractor.ExtractStringArg(
                    text, "summarize this", "summarize the above", "summarize the text",
                    "summary of this", "give me a summary of this", "condense this",
                    "text:", ":", "this text:", "the text:");
                return new Dictionary<string, object>
                {
                    ["text"] = content
                };
            }),

        new(["search for", "look up", "find information"],
            "LocalSearch", CapabilityId.LocalSearch,
            text => new Dictionary<string, object>
            {
                ["query"] = EntityExtractor.ExtractStringArg(
                    text, "search for", "look up", "find information")
            }),
    ];

    /// <summary>"go to (my) downloads (folder)" -> "downloads"; null when the target is not a known folder.</summary>
    private static string? FolderTarget(string text)
    {
        var m = Regex.Match(text.Trim(),
            @"^(?:go|navigate|browse)\s+to\s+(?:the\s+|my\s+)?(?<f>downloads|documents|desktop|pictures|photos|music|videos|temp|appdata|program\s+files)(?:\s+folder)?[.!]?$",
            RegexOptions.IgnoreCase);
        return m.Success ? m.Groups["f"].Value.ToLowerInvariant() : null;
    }

    private static Dictionary<string, object>? WeatherArguments(string text)
    {
        if (!Regex.IsMatch(text, @"\b(?:weather|forecast|rain(?:ing)?|snow(?:ing)?|temperature|mausam|baa?rish|garmi|thand)\b|मौसम|बारिश|तापमान", SentenceOptions) ||
            Regex.IsMatch(text, @"^(?:open|search|find|read|play|write|remember|recall|set|change|increase|decrease|delete|what time|what do you remember)\b", SentenceOptions))
            return null;

        const string when = @"(?:the day after tomorrow|tomorrow|today|tonight|right now|now|this (?:morning|afternoon|evening)|this weekend|next (?:week|weekend)|in \d+ days?|for the next \d+ days?)";
        var clean = text.Trim().TrimEnd('?', '.', '!');
        var withoutTime = Regex.Replace(clean, $@"\b{when}\b", "", SentenceOptions);
        var place = Regex.Match(withoutTime, @"\b(?:in|at|for)\s+(?<place>[\p{L}][\p{L}\p{M}\s,.'-]*?)\s*$|^(?!(?:tell|show|give|let|remind|get|send|call|read)\b)(?<place>[\p{L}][\p{L}\p{M}\s,.'-]*?)\s+(?:mein|me|में)(?=\s)", SentenceOptions);
        var hindiFuture = Regex.IsMatch(clean, @"(?:\bkal\b|कल).*(?:hogi|hoga|rahega|होगी|होगा)|(?:hogi|hoga|rahega|होगी|होगा).*(?:\bkal\b|कल)", SentenceOptions);
        var dayOffset = Regex.IsMatch(clean, @"\bthe day after tomorrow\b", SentenceOptions) ? 2
            : Regex.IsMatch(clean, @"\btomorrow\b", SentenceOptions) || hindiFuture ? 1 : 0;
        var later = Regex.Match(clean, @"\bin (?<days>\d+) days?\b", SentenceOptions);
        if (later.Success) dayOffset = int.TryParse(later.Groups["days"].Value, out var days) ? days : int.MaxValue;
        var metric = Regex.IsMatch(clean, @"\b(?:snow|snowing)\b", SentenceOptions) ? "snow"
            : Regex.IsMatch(clean, @"\b(?:rain|raining|baa?rish)\b|बारिश", SentenceOptions) ? "rain"
            : Regex.IsMatch(clean, @"\b(?:temperature|garmi|thand)\b|तापमान", SentenceOptions) ? "temperature" : "weather";
        return new()
        {
            ["Location"] = place.Success ? place.Groups["place"].Value.Trim() : "",
            ["Query"] = text,
            ["dayOffset"] = dayOffset,
            ["forecast"] = dayOffset > 0 || Regex.IsMatch(clean, @"\b(?:forecast|tonight|will it|(?:would|could|might) it|hogi|hoga|rahega)\b|होगी|होगा", SentenceOptions),
            ["metric"] = metric,
            ["unsupportedHorizon"] = Regex.IsMatch(clean, @"\b(?:(?:next|this) (?:week|weekend)|next \d+ days?|tonight|this (?:morning|afternoon|evening)|yesterday|last week|(?:monday|tuesday|wednesday|thursday|friday|saturday|sunday))\b", SentenceOptions)
        };
    }

    private static readonly Regex ClockQuestion = new( @"^(?:(?:what(?:'s| is)?(?: the)?|tell me(?: the)?|current|show(?: me)?(?: the)?)\s+time|time now)\b|^(?:[\p{L}\p{M} .-]+\s+)?(?:kitne baje|kya time hai|कितने बजे|क्या समय है)", SentenceOptions);

    private static readonly Regex CalendarQuestion = new( @"^(?:what(?:'s| is)?\s+(?:the\s+)?(?:date|day|today|tomorrow|yesterday)|(?:current|today's|tomorrow's|yesterday's) date|tell me (?:the )?(?:date|day)|(?:aaj|kal|आज|कल)\s+(?:(?:ki|ka|kaunsa|kaun sa|की|का|कौन सा|कौन-सा)\s+)?(?:date|din|तारीख|दिन))\b", SentenceOptions);

    private static readonly Regex FurtherItem = new(
        @"^(?:(?!\b(?:in|at)\b)[^,])*,\s*(?!(?:please|jarvis|sir|thanks?|thank\s+you|now|right\s+now|if\s+you)\b)\S", SentenceOptions);

    private static Dictionary<string, object>? TimeArguments(string text)
    {
        var clean = text.Trim().TrimEnd('?', '.', '!').Replace('\u2019', '\'');
        var isTime = ClockQuestion.IsMatch(clean);
        var isDate = CalendarQuestion.IsMatch(clean);
        if (!isTime && !isDate) return null;
        // "what's the time, the tide and ...": a further item is not answered by the clock.
        if (FurtherItem.IsMatch(clean)) return null;
        if (Regex.IsMatch(clean, @"\b(?:alarm|reminder|timer|meeting|flight|train|movie|sunset|sunrise|store|start|close|opens?|showtime|ago)\b", SentenceOptions))
            return null;
        // Prefer an explicit destination. "Tell me" has no postposed location.
        var zone = Regex.Match(clean, @"\b(?:in|at)\s+(?<zone>.+?)$", SentenceOptions);
        if (!zone.Success)
            zone = Regex.Match(clean,
                @"^(?<zone>[\p{L}\p{M} .'-]+?)\s+(?:mein|me|में)\s+(?=(?:(?:abhi|aaj|kal|अभी|आज|कल)\s+)?(?:kitne baje|kya time|कितने बजे|क्या समय))",
                SentenceOptions);
        var value = zone.Groups["zone"].Value.Trim();
        if (isDate)
            value = Regex.Replace(value, @"\s+(?:the day after tomorrow|the day before yesterday|today|tomorrow|yesterday)$", "", SentenceOptions);
        if (value.Equals("my timezone", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("my time zone", StringComparison.OrdinalIgnoreCase))
            value = "";
        if (Regex.IsMatch(value, @"^(?:the (?:morning|afternoon|evening)|24-hour format)$", SentenceOptions))
            return null;
        var offset = Regex.IsMatch(clean, @"\bthe day after tomorrow\b", SentenceOptions) ? 2
            : Regex.IsMatch(clean, @"\bthe day before yesterday\b", SentenceOptions) ? -2
            : Regex.IsMatch(clean, @"\b(?:tomorrow|kal)\b|कल", SentenceOptions) ? 1
            : Regex.IsMatch(clean, @"\byesterday\b", SentenceOptions) ? -1 : 0;
        return new()
        {
            ["component"] = isTime ? "time" : Regex.IsMatch(clean, @"\b(?:day|din)\b|दिन", SentenceOptions) ? "day" : "date",
            ["dayOffset"] = offset,
            ["timeZone"] = value,
            ["ambiguousDay"] = Regex.IsMatch(clean, @"\bkal\b|कल", SentenceOptions) &&
                !Regex.IsMatch(clean, @"\b(?:hoga|hogi)\b|होगा|होगी", SentenceOptions)
        };
    }

    private const string TemporaryMemory = @"(?:temporarily|for now|for (?:the rest of )?(?:this|the|current) (?:session|chat|conversation)(?: only)?|only for (?:this|the|current) (?:session|chat|conversation)|is session ke liye(?: hi)?|sirf is session ke liye|(?:सिर्फ|केवल) इस सेशन के लिए)";
    private const string NoteCommand = @"(?:(?:save|make|take|keep|store|add|create)\s+(?:a\s+)?note|note this down|jot(?: this)? down|jot this|write this down)";
    private static readonly Regex ScopedNote = new(
            $@"^(?:(?:(?<session>{TemporaryMemory}),?\s+(?:remember|yaad rakh(?:o|na)|याद रखो)|remember\s+(?:(?<session>{TemporaryMemory}),?|permanently))\s+(?:(?:that|कि)\s+|this:\s*)?(?<note>(?!to\b).+)|(?:yaad rakho|याद रखो)\s+(?:ki\s+|कि\s+)?(?<note>.+?)\s+(?<session>{TemporaryMemory})[.!।]?|(?:remember|{NoteCommand})\s+(?:that\s+|this:\s*)?(?<note>(?!to\b).+?)\s+(?<session>{TemporaryMemory})[.!]?|(?<note>.+?)\s+(?<session>{TemporaryMemory})\s+(?:yaad rakh(?:o|na)|याद रखो))$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex TrailingTemporaryMemory = new(
        $@"\s+{TemporaryMemory}[.!]?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static readonly Regex LeadingTemporaryMemory = new(
        $@"^\s*{TemporaryMemory},\s*(?=(?:remember|yaad rakh|याद रखो))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // "Remember, for this session, that ..." = "remember for this session that ...".
    private static readonly Regex SeparatedRememberScope = new(
        $@"^(?<lead>\s*(?:please\s+)?remember)\s*,\s*(?<scope>{TemporaryMemory}|permanently)\s*,?\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string PlainRememberScope(string text) =>
        SeparatedRememberScope.Replace(text, "${lead} ${scope} ");

    private static readonly Regex LocalLanguageRecall = new(
        @"^(?<query>.+?)\s+(?:yaad karo|याद करो)[?.!।]?$", SentenceOptions);

    private static readonly Regex MemorySaveLanguage = new(
        $@"\b(?:remember(?!\s+(?:to|when)\b)|{NoteCommand}|(?:save|store|keep)\s+(?:that|this|(?:it\s+)?in\s+memory)|yaad rakh(?:o|na))\b|याद\s+रख(?:ो|ना)", SentenceOptions);
    private static readonly Regex ProhibitedMemorySave = new(
        $@"\b(?:don['’]t|do not|never)\s+(?:remember|{NoteCommand}|(?:save|store|keep)\s+[^.!?]+?\s+in\s+memory)\b", SentenceOptions);
    private static readonly Regex RestrictedLifetime = new(
        $@"(?<![\p{{L}}\p{{M}}])(?:{TemporaryMemory}|(?:this|current) (?:session|chat|conversation) only|until (?:i (?:close|exit|restart|say otherwise)|tomorrow|the end of (?:this|the) session)|for (?:a while|(?:the next )?(?:(?:a|an|a few|one|two|three|four|five|\d+)\s+)?(?:seconds?|minutes?|hours?|days?))|only today)(?![\p{{L}}\p{{M}}])",
        SentenceOptions);

    /// <summary>A temporary or unresolved storage restriction must survive routing and persistence.</summary>
    public static bool HasRestrictedMemoryLifetime(string text)
    {
        if (!ProhibitedMemorySave.IsMatch(text) && (!RestrictedLifetime.IsMatch(text) || !MemorySaveLanguage.IsMatch(text)))
            return false;
        var masked = CompoundCommandParser.MaskQuotedArguments(text);
        return ProhibitedMemorySave.IsMatch(masked) ||
               RestrictedLifetime.IsMatch(masked) && MemorySaveLanguage.IsMatch(masked);
    }

    internal static DeterministicMatch? Match(string normalizedText, bool skipNegationPatterns = false)
    {
        // Keep original for patterns that must match at start of original input
        var originalLower = normalizedText.ToLowerInvariant().Trim();
        
        // Discourse markers ("Actually, … instead") are not actions or target words.
        var withoutDiscourse = CompoundCommandParser.StripDiscourseMarkers(normalizedText, out _);
        // NEW: Strip conversational prefixes (Priority 2.1)
        var normalized = PlainRememberScope(StripConversationalPrefixes(withoutDiscourse));
        // "if it is raining, open the calculator": the part after the condition is not a request of its own.
        if (ConditionalCommand.TryParse(normalizedText) is not null)
            return null;
        var scopedNote = ScopedNote.Match(normalized);
        if (scopedNote.Success)
            return new DeterministicMatch("CreateQuickNote", CapabilityId.CreateQuickNote,
                new Dictionary<string, object>
                {
                    ["text"] = TrailingTemporaryMemory.Replace(scopedNote.Groups["note"].Value, ""),
                    ["sessionOnly"] = scopedNote.Groups["session"].Success ||
                        TrailingTemporaryMemory.IsMatch(scopedNote.Groups["note"].Value)
                });
        var lower = normalized.ToLowerInvariant().Trim();

        if ((HindiProhibition.IsMatch(normalized) || WithoutProhibition.IsMatch(normalized) ||
             !skipNegationPatterns && StartsWithNegation(lower)) &&
            TryMatchForNegation(normalized) is { } negation)
            return negation;

        if (HasRestrictedMemoryLifetime(normalized) && !lower.StartsWith("type ", StringComparison.Ordinal))
            return new DeterministicMatch("MemoryScopeNeeded", default, new());

        var localRecall = LocalLanguageRecall.Match(normalized);
        if (localRecall.Success)
            return new DeterministicMatch("RecallMemory", CapabilityId.RecallMemory,
                new() { ["query"] = localRecall.Groups["query"].Value });

        if (TryMatchWholeSentence(normalized) is { } sentence)
            return sentence;

        if (Regex.IsMatch(lower, @"^start\s+(?:the|this|that)\s+(?:[\p{L}\p{N}'-]+\s+)*video[.!?]?$"))
            return new DeterministicMatch("VideoSourceNeeded", default, new Dictionary<string, object>());

        var folderTarget = Regex.Match(normalized,
            @"^(?:open|show)\s+(?:(?:the|my)\s+)?(?<folder>dowanloads|downloads|documents|pictures|music|videos)(?:\s+folder)?[.!]?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (folderTarget.Success)
        {
            var folder = folderTarget.Groups["folder"].Value;
            if (folder.Equals("dowanloads", StringComparison.OrdinalIgnoreCase)) folder = "downloads";
            return new DeterministicMatch("IntelligentSystemControl", CapabilityId.IntelligentSystemControl,
                new() { ["Query"] = $"open {folder} folder" });
        }

        var scopedOpen = Regex.Match(normalized,
            @"^open\s+(?:(?:the|my)\s+)?(?<prefix>file\s+(?:named|called)\s+)?(?<name>""[^""]+""|[^""\r\n]+?)(?<suffix>\s+(?:name\s+)?file)?\s+(?:from|in)\s+(?:(?:the|my)\s+)?(?<folder>downloads?|dowanloads?|documents|desktop|pictures|music|videos)(?:\s+folder)?[.!?]?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // Require an explicit file cue so app commands keep their existing route.
        if (scopedOpen.Success && (scopedOpen.Groups["prefix"].Success || scopedOpen.Groups["suffix"].Success))
        {
            var folder = scopedOpen.Groups["folder"].Value.ToLowerInvariant();
            if (folder is "download" or "dowanload" or "dowanloads") folder = "downloads";
            return new DeterministicMatch("OpenFile", CapabilityId.OpenFile,
                new() { ["path"] = scopedOpen.Groups["name"].Value.Trim('"'), ["searchPath"] = folder });
        }

        var fileSearch = Regex.Match(normalized,
            @"^search for\s+(?:""(?<name>[^""]+)""|(?<name>[\w.-]+))\s+file(?:\s+in\s+(?:(?:my|the)\s+)?(?<folder>downloads|documents|desktop|pictures|music|videos|""[^""]+""))?[.!?]?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (fileSearch.Success)
        {
            var args = new Dictionary<string, object> { ["query"] = fileSearch.Groups["name"].Value };
            if (fileSearch.Groups["folder"].Success)
                args["searchPath"] = fileSearch.Groups["folder"].Value.Trim('"');
            return new DeterministicMatch("SearchFiles", CapabilityId.SearchFiles, args);
        }

        Trace($"[DCM] TryMatch: '{lower}' (original: '{originalLower}')");

        foreach (var pattern in _patterns)
        {
            // Skip negation patterns if requested
            if (skipNegationPatterns && pattern.IntentName == "NegatedCommand")
                continue;

            foreach (var keyword in pattern.Keywords)
            {
                // Use semantic phrase matching instead of simple Contains()
                // This prevents false matches like "create a note" matching "create a shopping list"
                if (IsSemanticMatch(lower, keyword.ToLowerInvariant(), originalLower, pattern.IntentName))
                {
                    if (lower.Length < 3) continue;
                    var entities = pattern.ExtractEntities(normalized);
                    if (entities == null)
                        continue; // Pattern matched but required entities not found - try next pattern
                    Trace($"[DCM] Matched '{keyword}' -> {pattern.IntentName}");
                    return new DeterministicMatch(pattern.IntentName, pattern.CapabilityId, entities);
                }
            }
        }

        // "time", "the date please", "battery bhi check karo": one reading asked for by its name.
        if (InformationTopics.Single(normalized) is { } reading &&
            !reading.Equals(lower.TrimEnd('.', '!', '?'), StringComparison.Ordinal))
            return Match(reading, skipNegationPatterns);

        Trace($"[DCM] No match for: '{lower}'");
        return null;
    }

    /// <summary>
    /// Semantic phrase matching that respects word boundaries and context.
    /// Prevents false positives from substring matching.
    /// Examples:
    /// - "create a note" matches "create a note about meeting" ?
    /// - "create a note" does NOT match "create a shopping list" ?
    /// - "summarize" matches "summarize this text" ?
    /// - "summarize" does NOT match "summarize my emails from today" (has continuation) ?
    /// </summary>
private static bool IsSemanticMatch(string input, string pattern, string originalInput, string intentName)
    {
        // DEBUG
        if (pattern.Contains("remind") || intentName.Contains("Reminder"))
        {
            Trace($"[DCM-DEBUG] IsSemanticMatch: input='{input}', pattern='{pattern}', intentName='{intentName}'");
        }
        
        // Exact match
        if (input == pattern || input.TrimEnd('?', '!', '.', '।') == pattern) return true;

        // Pattern must be present
        int index = input.IndexOf(pattern, StringComparison.Ordinal);
        if (index < 0) 
        {
            if (pattern.Contains("remind") || intentName.Contains("Reminder"))
            {
                Trace($"[DCM-DEBUG] Pattern not found in input");
            }
            return false;
        }

        // Check left boundary: must be start of string or preceded by whitespace
        bool leftBoundary = index == 0 || char.IsWhiteSpace(input[index - 1]);
        if (!leftBoundary) 
        {
            if (pattern.Contains("remind") || intentName.Contains("Reminder"))
            {
                Trace($"[DCM-DEBUG] Left boundary failed: index={index}, charBefore='{input[index - 1]}'");
            }
            return false;
        }

        // Check right boundary
        int endIndex = index + pattern.Length;
        
        // Special case: if pattern ends with whitespace, it's already boundary-aware
        // Examples: "go to " matches "go to example.com", "open " matches "open chrome"
        if (pattern.Length > 0 && char.IsWhiteSpace(pattern[pattern.Length - 1]))
        {
            // Pattern designed with trailing space - accept any continuation
            if (pattern.Contains("remind") || intentName.Contains("Reminder"))
            {
                Trace($"[DCM-DEBUG] Pattern ends with whitespace, returning true");
            }
            return true;
        }
        
        bool rightBoundary = endIndex >= input.Length || char.IsWhiteSpace(input[endIndex]);
        
        // If pattern ends with a critical object noun, require strict right boundary
        // Critical nouns: note, file, folder, window, app, browser, email, message, list
        var criticalNouns = new[] { " note", " file", " folder", " window", " app", 
                                    " browser", " email", " message", " list", " document" };
        bool hasCriticalNoun = criticalNouns.Any(n => pattern.EndsWith(n));
        
        if (hasCriticalNoun)
        {
            // Must be end of string OR followed by preposition/punctuation (not another noun)
            if (endIndex >= input.Length) return true;
            
            char nextChar = input[endIndex];
            // Allow: whitespace, punctuation, or common prepositions
            if (char.IsWhiteSpace(nextChar) || char.IsPunctuation(nextChar)) 
            {
                // Check if followed by a preposition (about, for, with, from, to, in, on)
                var remainder = input.Substring(endIndex).TrimStart();
                var prepositions = new[] { "about ", "for ", "with ", "from ", "to ", 
                                           "in ", "on ", "at ", "by ", "of " };
                bool hasPreposition = prepositions.Any(p => remainder.StartsWith(p));
                
                // If followed by preposition, it's a continuation ? accept
                // If followed by another noun phrase, reject
                // Heuristic: if next word is NOT a preposition, likely a different object
                if (hasPreposition || char.IsPunctuation(nextChar)) return true;
                
                // Check if next token looks like a noun modifier (not a preposition)
                // "create a note manager" ? reject
                // "create a note about X" ? accept
                var nextToken = remainder.Split(' ').FirstOrDefault() ?? "";
                var nounModifiers = new[] { "manager", "system", "service", "handler", 
                                            "processor", "builder", "creator" };
                if (nounModifiers.Contains(nextToken)) return false;
                
                // Default: allow if followed by whitespace
                return true;
            }
            
            return false;
        }

        // FIX: For simple verb-only patterns (LaunchApplication, TerminateProcess, etc.),
        // require the match to be at the START of the STRIPPED input (after removing conversational prefixes).
        // This allows "Can you open Brave?" ? stripped to "open Brave" ? match at start ? deterministic.
        // But "I want you to open Brave" ? stripped to "I want you to open Brave" ? no match ? AI.
        var simpleVerbIntents = new[] { "LaunchApplication", "TerminateProcess", "MinimizeWindow", 
                                        "MaximizeWindow", "CloseWindow", "RestoreWindow", "ArrangeWindows",
                                        "SetSystemVolume", "SetDisplayBrightness", "ControlMediaPlayback",
                                        "ToggleSystemSetting" };
        if (simpleVerbIntents.Contains(intentName))
        {
            // Check if pattern is a simple verb (single word, no object)
            var patternWords = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (patternWords.Length == 1 && !pattern.EndsWith(" "))
            {
                // Must match at start of STRIPPED input (the 'input' parameter)
                if (input.IndexOf(pattern, StringComparison.Ordinal) != 0)
                {
                    return false; // Not at start of stripped input
                }
            }
        }

        // For non-critical patterns, simple boundary check is enough
        if (pattern.Contains("remind") || intentName.Contains("Reminder"))
        {
            var charAtEnd = endIndex < input.Length ? input[endIndex].ToString() : "N/A";
            Trace($"[DCM-DEBUG] Returning rightBoundary={rightBoundary}, endIndex={endIndex}, inputLen={input.Length}, charAtEndIndex='{charAtEnd}'");
        }
        return rightBoundary;
    }

    /// <summary>
    /// Strip conversational prefixes like "could you", "can you", "please", etc.
    /// Priority 2.1: Improves recognition of polite/conversational commands.
    /// </summary>
    private static string StripConversationalPrefixes(string input)
    {
        // BUG-014 FIX: Added more conversational preambles including "hey can you tell me"
        var prefixes = new[]
        {
            "hey can you please tell me ",
            "hey can you tell me ",
            "hey could you tell me ",
            "could you please tell me ",
            "can you please tell me ",
            "could you tell me ",
            "can you tell me ",
            "could you please ",
            "could you ",
            "can you please ",
            "can you ",
            "would you please ",
            "would you ",
            "please tell me ",
            "please ",
            "i want to ",
            "i need to ",
            "i would like to ",
            "i'd like to ",
            "hey jarvis ",
            "ok jarvis ",
            "okay jarvis ",
            "jarvis ",
            "hey "
        };

        var lower = input.ToLowerInvariant();
        foreach (var prefix in prefixes)
        {
            if (lower.StartsWith(prefix))
            {
                return input.Substring(prefix.Length).TrimStart();
            }
        }

        return input;
    }

    /// <summary>
    /// Public API for matching commands. Returns null if no pattern matches.
    /// </summary>
    public static DeterministicMatch? TryMatch(string text)
    {
        return Match(text, skipNegationPatterns: false);
    }

    /// <summary>
    /// Public API for matching commands with option to skip negation patterns.
    /// Used when processing compound commands where negation is handled per-segment.
    /// </summary>
    public static DeterministicMatch? TryMatch(string text, bool skipNegationPatterns)
    {
        return Match(text, skipNegationPatterns);
    }

    /// <summary>
    /// A bare action keyword ("close") names a known capability whose target is still
    /// missing. It carries no arguments and no execution authority; planners may resolve
    /// the target under review while truly unknown clauses stay unresolved.
    /// </summary>
    internal static DeterministicMatch? TryMatchBareAction(string text)
    {
        var normalized = PlainRememberScope(StripConversationalPrefixes(
            CompoundCommandParser.StripDiscourseMarkers(text, out _)));
        var lower = normalized.ToLowerInvariant().Trim().TrimEnd('.', '!', '?');
        if (lower.Length < 3) return null;
        var originalLower = text.ToLowerInvariant().Trim();
        foreach (var pattern in _patterns)
        {
            if (pattern.IntentName == "NegatedCommand" || pattern.CapabilityId.IsEmpty) continue;
            foreach (var keyword in pattern.Keywords)
                if (string.Equals(lower, keyword.Trim(), StringComparison.OrdinalIgnoreCase) &&
                    IsSemanticMatch(lower, keyword.ToLowerInvariant(), originalLower, pattern.IntentName))
                    return new DeterministicMatch(pattern.IntentName, pattern.CapabilityId, new());
        }
        return null;
    }

    private const RegexOptions SentenceOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // "run workflow focus mode", "run the focus mode workflow".
    private static readonly Regex RunNamedWorkflow = new(
        @"^(?:run|start|execute|launch)\s+(?:(?:the|my)\s+)?(?:workflow\s+(?:(?:called|named)\s+)?(?<name>.+?)|(?<name>.+?)\s+workflow)\s*[.!?]*$",
        SentenceOptions);

    private static readonly Regex MoveFileRequest = new(
        @"^move\s+(?:(?:the\s+)?file\s+)?(?:""(?<from>[^""]+)""|(?<from>[^""]*?(?:\.\w{1,8}|[\\/][^\\/""]+)))\s+(?:in)?to\s+(?:(?:the\s+)?folder\s+)?(?:""(?<to>[^""]+)""|(?<to>[^""]+?))[.!?]?$",
        SentenceOptions);

    // "remind me to call mum if it is raining", "what should I do if it rains": the weather is a
    // condition of something else, and a report of it alone would not answer the request.
    private static bool WeatherIsACondition(string text) =>
        Regex.IsMatch(text, @"\b(?:if|unless|agar)\b|अगर|यदि", SentenceOptions) &&
        !Regex.IsMatch(text, @"^(?:please\s+)?(?:tell\s+me|check|see|find\s+out|let\s+me\s+know|show\s+me|(?:do\s+you|i\s+want\s+to|i(?:'d|\s+would)\s+like\s+to)\s+know|know)\s+if\b", SentenceOptions);

    // "which processes are using the most memory". CPU is not here: the list has total CPU time, not current use.
    private static readonly Regex TopMemoryRequest = new(
        @"^(?:(?:which|what|show(?:\s+me)?|list|tell\s+me)\s+(?:(?:which|what|the|top)\s+)*(?:processes|process|apps?|applications?|programs?)\s+(?:that\s+)?(?:(?:are|is)\s+)?(?:using|use|uses|consuming|consume|consumes|taking(?:\s+up)?|eating(?:\s+up)?|hogging)\s+(?:up\s+)?(?:(?:the\s+)?most|(?:the\s+)?highest|all)\s+(?:(?:of\s+)?(?:the|my)\s+)?(?:memory|ram)|" +
        @"(?:kaun\s*(?:sa|si|se)|kon\s*(?:sa|si|se))\s+(?:process|processes|app|apps|program)\s+sabse\s+(?:zyada|jyada)\s+(?:memory|ram)\s+(?:use\s+kar\s+rah[aei]|le\s+rah[aei])(?:\s+hain?)?|" +
        @"कौन\s*(?:सा|सी|से)\s+(?:प्रोसेस|ऐप|प्रोग्राम)\s+सबसे\s+(?:ज़्यादा|ज्यादा)\s+(?:मेमोरी|रैम)\s+(?:इस्तेमाल|यूज़|यूज)\s+कर\s+रह[ाीे](?:\s+हैं?)?)\s*[.!?।]*$",
        SentenceOptions);

    private static readonly Regex ListWorkflowsRequest = new(
        @"^(?:(?:list|show)(?:\s+me)?\s+(?:(?:all|the|my|available)\s+)*workflows|(?:what|which)\s+workflows\s+(?:do\s+(?:i|you|we)\s+have|are\s+(?:there|available)|can\s+(?:i|you)\s+run))\s*[.!?]*$",
        SentenceOptions);

    // "create a folder called Reports (on the desktop)".
    private static readonly Regex CreateNamedFolder = new(
        @"^(?:create|make)\s+(?:(?:a|the)\s+)?(?:new\s+)?(?:folder|directory)\s+(?:called|named)\s+(?:""(?<name>[^""]+)""|'(?<name>[^']+)'|(?<name>[^""']+?))(?:\s+(?:on|in)\s+(?:(?:the|my)\s+)?(?<place>desktop|documents|downloads|pictures|music|videos)(?:\s+folder)?)?(?:\s+(?:please|for me))?[.!?]?$",
        SentenceOptions);

    // "create a folder C:\Work\Out", "create a new file "C:\Work\n.txt" with text hello": the place is a
    // full path or is quoted, so no other wording is needed to tell it from a description.
    private static readonly Regex CreateAtPath = new(
        @"^(?:create|make)\s+(?:(?:an?|the)\s+)?(?:(?:new|empty|text)\s+)*(?:(?<file>file)|folder|directory)\s+(?:(?:called|named|at)\s+)?" +
        @"(?:""(?<quoted>[a-z]:[\\/][^""]*)""|(?<path>[a-z]:[\\/][^""]*?))(?:\s+(?:with|containing)\s+(?:the\s+)?(?:text|contents?)\s+(?:""(?<content>[^""]*)""|(?<content>.+?)))?[.!?]?$",
        SentenceOptions);

    // "read C:\Work\n.txt", "show the contents of notes.md", "read <the file of an earlier step>".
    private static readonly Regex ReadFileRequest = new(
        @"^(?:(?:read|show(?:\s+me)?|display)\s+(?:the\s+)?(?:contents?|text)\s+(?:of|from|in)|read(?:\s+out)?)\s+(?:the\s+)?(?:file\s+)?" +
        @"(?:""(?<path>[^""]+\.\w{1,8})""|(?<path>(?:[a-z]:[\\/])?[\w\p{M} .()\\/-]+\.(?:txt|md|csv|json|log|xml|ya?ml|ini|cs|py|js|ts|html?|css|ps1|sql))|(?<path>" + SegmentReference.Placeholder + @"))[.!?]?$" +
        @"|^(?<path>" + SegmentReference.Placeholder + @")\s+(?:padho|पढ़ो)$",
        SentenceOptions);

    // An unquoted name holding one of these is a location or a second request, not just a name.
    private static readonly Regex MoreThanAName = new(
        @"\b(?:and|then|in|on|at|inside|under|within|from|with)\b", SentenceOptions);

    // "remember my parking spot is level 3" states a fact. "remember when ..." and
    // "remember my birthday?" ask for one, and "remember to ..." is a task.
    private static readonly Regex RememberFact = new(
        @"^remember\s+(?<note>(?:my|our|the)\s+.+?\s+(?:is|are|was|were)\s+[^?]+|(?:i|we)\s+(?!said\b|told\b|asked\b|mentioned\b)[^?]+|i['\u2019]m\s+[^?]+)$",
        SentenceOptions);

    private static readonly Regex ForgetNamedFact = new(@"^forget\s+(?<topic>my\s+[^?]+?)[.!]?$", SentenceOptions);

    private static readonly Regex OpenYouTubeHome = new(
        @"^(?:(?:open|go to|launch|visit)\s+(?:you\s*tube(?:\.com)?)(?:\s+(?:in|on|using|with)\s+(?:my\s+|the\s+)?(?:web\s+)?browser)?|you\s*tube\s+kholo)[.!]?$", SentenceOptions);

    private static readonly Regex OpenDriveRoot = new(@"^(?:(?:open|go to|show)\s+(?:the\s+)?(?<drive>[a-z])(?::\\?|(?:\s+drive))|(?<drive>[a-z])\s+drive\s+kholo)[.!]?$", SentenceOptions);

    private static readonly Regex CloseActiveWindow = new(@"^close\s+(?:(?:the\s+)?(?:active|current|foreground)|this)\s+window[.!]?$|^(?:current|active|yeh?)\s+window\s+band\s+karo[.!]?$", SentenceOptions);

    private static readonly Regex FileSizeRequest = new(@"^(?:show(?: me)?|get|tell me|what(?:'s| is))\s+(?:the\s+)?(?:file\s+)?size\s+of\s+(?:the\s+|my\s+)?(?<path>.+?)[?.!]?$", SentenceOptions);

    private static readonly Regex UnsupportedResourceRequest = new(@"^(?:what(?:'s| is)|show(?: me)?|find)\s+(?:the\s+|my\s+)?(?:latest|most recent|newest)\s+download(?:ed file)?[?.!]*$|^(?:how many|count(?: my| the)?|number of)\s+(?:(?:open|browser)\s+)*tabs(?:\s+(?:are\s+)?open)?[?.!]*$", SentenceOptions);

    private static readonly Regex IsDownloadRequest = new(@"\bdownload(?:ed)?\b", SentenceOptions);

    // Resolve a complete system query before the generic "show my" resource matcher.
    private const string ReadingInfo = @"(?:(?:ka|ki|का|की) )?(?:info(?:rmation)?|status|details|जानकारी)";
    private static readonly Regex SystemReading = new(
        @"^(?:please )?(?:(?:show(?: me)?|tell me|get|check|what(?:'s| is))\s+(?:about\s+)?)?(?:(?:my|the|current|meri|mera|मेरी|मेरा) )*" +
        @"(?:(?<cpu>cpu|processor|सीपीयू|प्रोसेसर) (?:usage|utili[sz]ation|percentage|उपयोग|यूसेज|" + ReadingInfo + @")|" +
        @"(?<ram>ram|memory|रैम) (?:usage|utili[sz]ation|उपयोग|यूसेज|" + ReadingInfo + @")|" +
        @"(?<disk>disk|storage) (?:space|usage|" + ReadingInfo + @")|" +
        @"(?<battery>battery|बैटरी) (?:level|percentage|" + ReadingInfo + @")|" +
        @"(?<health>(?:system|pc|computer|laptop|सिस्टम|लैपटॉप)(?:'s|’s)?\s+(?:(?:current|present)\s+)?(?:health|condition|" + ReadingInfo + @")))" +
        @"(?: (?:batao|dikhao|बताओ|दिखाओ|kitna hai|कितना है))?[?.!।]*$", SentenceOptions);

    private static readonly Regex RamUsageRequest = new(@"^(?:(?:kitni|kitna|how much|कितनी|कितना)\s+(?:ram\b|रैम(?=\s|$))|(?:ram|रैम)\s+(?:kitni|kitna|कितनी|कितना)\b)", SentenceOptions);

    private static readonly Regex NamedFactCorrection = new(
            @"^(?:change|update)\s+(?<topic>(?:my\s+)?(?:project name|[a-z]+(?:\s+[a-z]+){0,3}\s+(?:name|color|colour|preference|nickname)))\s+to\s+(?<value>[^?]+?)[.!]?$",
            SentenceOptions);

    private static DeterministicMatch? TryMatchWholeSentence(string input)
    {
        var text = input.Trim();

        if (MemoryListRequest.IsMatch(text))
            return new DeterministicMatch("RecallMemory", CapabilityId.RecallMemory, new() { ["query"] = "" });

        var forget = ForgetNamedFact.Match(text);
        if (forget.Success && ReminderCommandParser.TryParse(text) is null)
            return new DeterministicMatch("DeleteMemory", CapabilityId.DeleteMemory,
                new() { ["query"] = forget.Groups["topic"].Value });

        var correction = NamedFactCorrection.Match(text);
        if (correction.Success &&
            !Regex.IsMatch(correction.Groups["topic"].Value, @"\b(?:file|folder|window|app|alarm|timer|reminder)\b", SentenceOptions))
            return new DeterministicMatch("CorrectMemory", CapabilityId.CorrectMemory, new()
            {
                ["query"] = correction.Groups["topic"].Value,
                ["correctedContent"] = correction.Groups["value"].Value,
                ["replaceFactValue"] = true
            });

        if (InputCommandParser.NamedShortcut(text) is { } shortcut)
            return new DeterministicMatch("SendKeyboardShortcut", CapabilityId.SendKeyboardShortcut, shortcut);

        if (OpenYouTubeHome.IsMatch(text))
            return new DeterministicMatch("OpenUrl", CapabilityId.OpenUrl, new() { ["url"] = "https://www.youtube.com/" });

        var driveRoot = OpenDriveRoot.Match(text);
        if (driveRoot.Success)
            return new DeterministicMatch("IntelligentSystemControl", CapabilityId.IntelligentSystemControl,
                new() { ["query"] = $@"open {driveRoot.Groups["drive"].Value}:\ folder" });

        if (DriveRequestParser.TryParse(text) is { } diskRequest)
            return diskRequest.IsAmbiguous
                ? new DeterministicMatch("DriveReferenceAmbiguous", default, new()
                {
                    ["message"] = diskRequest.AmbiguityReason ?? DriveRequest.AmbiguousMessage
                })
                : new DeterministicMatch("GetDiskInfo", CapabilityId.GetDiskInfo, diskRequest.ToArguments());

        if (CloseActiveWindow.IsMatch(text))
            return new DeterministicMatch("CloseWindow", CapabilityId.CloseWindow, new() { ["foreground"] = true });

        if (WindowCommandParser.TryMatch(text) is { } windowCommand)
            return windowCommand;

        var fileSize = FileSizeRequest.Match(text);
        if (fileSize.Success)
        {
            var path = fileSize.Groups["path"].Value.Trim('"');
            return new DeterministicMatch("GetFileInfo", CapabilityId.GetFileInfo,
                new() { ["path"] = path, ["sizeRequested"] = true });
        }

        var readFile = ReadFileRequest.Match(text);
        if (readFile.Success)
            return new DeterministicMatch("ReadFileContent", CapabilityId.ReadFileContent,
                new() { ["path"] = readFile.Groups["path"].Value });

        var created = CreateAtPath.Match(text);
        if (created.Success && (created.Groups["quoted"].Success ||
            !Regex.IsMatch(created.Groups["path"].Value, @"\s(?:and|then|with|containing)\s", SentenceOptions)))
        {
            var isFile = created.Groups["file"].Success;
            var arguments = new Dictionary<string, object>
            {
                ["path"] = (created.Groups["quoted"].Success ? created.Groups["quoted"] : created.Groups["path"]).Value.Trim()
            };
            if (isFile && created.Groups["content"].Success)
                arguments["content"] = created.Groups["content"].Value;
            return isFile
                ? new DeterministicMatch("CreateFile", CapabilityId.CreateFile, arguments)
                : new DeterministicMatch("CreateFolder", CapabilityId.CreateFolder, arguments);
        }

        if (UnsupportedResourceRequest.IsMatch(text))
            return new DeterministicMatch("UnsupportedResourceOperation", default, new()
            {
                ["message"] = IsDownloadRequest.IsMatch(text)
                    ? "I can search Downloads by file name. Identifying the most recent download isn't supported."
                    : "Counting open browser tabs isn't supported."
            });

        if (TimeArguments(text) is { } time)
            return new DeterministicMatch("GetCurrentTime", CapabilityId.GetCurrentTime, time);

        var reading = SystemReading.Match(text);
        if (reading.Success)
        {
            if (reading.Groups["cpu"].Success) return new("GetCpuInfo", CapabilityId.GetCpuInfo, new());
            if (reading.Groups["ram"].Success) return new("GetMemoryInfo", CapabilityId.GetMemoryInfo, new());
            if (reading.Groups["disk"].Success) return new("GetDiskInfo", CapabilityId.GetDiskInfo, new());
            if (reading.Groups["battery"].Success) return new("GetBatteryInfo", CapabilityId.GetBatteryInfo, new());
            return new("GetSystemHealthReport", CapabilityId.GetSystemHealthReport, new());
        }

        if (TopMemoryRequest.IsMatch(text))
            return new DeterministicMatch("ListProcesses", CapabilityId.ListProcesses, new() { ["limit"] = 5 });

        if (RamUsageRequest.IsMatch(text))
            return new DeterministicMatch("GetMemoryInfo", CapabilityId.GetMemoryInfo, new());

        if (InformationTopics.IsPhysicalMemoryRequest(text))
            return new DeterministicMatch("GetMemoryInfo", CapabilityId.GetMemoryInfo, new());

        if (!WeatherIsACondition(text) && WeatherArguments(text) is { } weather)
            return new DeterministicMatch("GetWeather", CapabilityId.GetWeather, weather);

        if (ListWorkflowsRequest.IsMatch(text))
            return new DeterministicMatch("ListWorkflows", CapabilityId.ListWorkflows, new Dictionary<string, object>());

        var workflow = RunNamedWorkflow.Match(text);
        if (workflow.Success)
        {
            var name = workflow.Groups["name"].Value.Trim().Trim('"', '\'');
            if (name.Length > 0 && !Regex.IsMatch(name, @"^(?:a|an|the|my|this|that|new|a new|another)$", SentenceOptions))
                return new DeterministicMatch("RunWorkflow", CapabilityId.RunWorkflow,
                    new Dictionary<string, object> { ["DefinitionId"] = name });
        }

        var folder = CreateNamedFolder.Match(text);
        if (folder.Success)
        {
            var name = folder.Groups["name"];
            var quoted = name.Index > 0 && text[name.Index - 1] is '"' or '\'';
            if (quoted || !MoreThanAName.IsMatch(name.Value))
            {
                var path = name.Value.Trim();
                if (folder.Groups["place"].Success)
                    path = Path.Combine(EntityExtractor.KnownFolder(folder.Groups["place"].Value), path);
                return new DeterministicMatch("CreateFolder", CapabilityId.CreateFolder,
                    new Dictionary<string, object> { ["path"] = path });
            }
        }

        var fact = RememberFact.Match(text);
        return fact.Success
            ? new DeterministicMatch("CreateQuickNote", CapabilityId.CreateQuickNote,
                new Dictionary<string, object> { ["text"] = fact.Groups["note"].Value.Trim() })
            : null;
    }

    private static readonly Regex MemoryListRequest = new(
            @"^(?:what do you remember(?: about me)?|recall|(?:recall|list|show)(?: me)? (?:everything|(?:(?:all|my|saved|stored) )*(?:memories|notes)(?: you (?:have|saved|stored))?(?: about me)?))[?.!]*$",
            SentenceOptions);

    internal static string RecallQuery(string input, string? topic)
    {
        // Listing is a decision about the original request. A missing or overly broad
        // model argument must never turn a specific question into a list of saved facts.
        if (MemoryListRequest.IsMatch(input.Trim()))
            return string.Empty;
        return string.IsNullOrWhiteSpace(topic) ? input : topic.Trim();
    }

    private static bool StartsWithNegation(string text) =>
        text.StartsWith("don't ", StringComparison.Ordinal) ||
        text.StartsWith("don\u2019t ", StringComparison.Ordinal) ||
        text.StartsWith("do not ", StringComparison.Ordinal) ||
        text.StartsWith("never ", StringComparison.Ordinal);

    // "calculator mat kholo", "notepad band mat karo", "कैलकुलेटर मत खोलो": the verb comes last and
    // is forbidden by the word before it.
    private static readonly Regex HindiProhibition = new(
        @"^(?:please\s+|abhi\s+)?(?<object>[^""',]+?)\s+(?:mat|मत)\s+(?:kholo|kholna|kholiye|chalao|chalana|band\s+karo|band\s+karna|karo|karna|kariye|hatao|hatana|bhejo|bhejna|bajao|bajana|likho|likhna|chhedo|badlo|badalna|delete\s+karo|start\s+karo|" +
        @"खोलो|खोलना|चलाओ|चलाना|बंद\s+करो|बंद\s+करना|करो|करना|हटाओ|हटाना|भेजो|भेजना|बजाओ|बजाना|लिखो|लिखना|बदलो)\s*[.!।]*$",
        SentenceOptions);

    // "without opening it" / "without launching any application": a scoped prohibition, not a condition.
    private static readonly Regex WithoutProhibition = new(
        @"^without\s+(?:opening|launching|starting|running|closing|quitting|exiting|deleting|removing|creating|writing|moving|copying|renaming|minimizing|maximizing|restoring|focusing|switching|using|changing|installing|uninstalling|typing)\b.*$",
        SentenceOptions);

    /// <summary>
    /// Checks only for negation patterns (don't, do not, never + action verb).
    /// Used as a pre-filter before AI classification to prevent misinterpretation.
    /// </summary>
    public static DeterministicMatch? TryMatchForNegation(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var normalized = StripConversationalPrefixes(CompoundCommandParser.StripDiscourseMarkers(text, out _));
        var lower = normalized.ToLowerInvariant().Trim().Replace('\u2019', '\'');
        if (HindiProhibition.IsMatch(normalized) || WithoutProhibition.IsMatch(normalized))
            return new DeterministicMatch("NegatedCommand", default, new() { ["originalIntent"] = normalized });
        if (!StartsWithNegation(lower))
            return null;

        // "never turn off the screen" / "never let the pc sleep" set a timeout to "never";
        // they are commands, not negated ones.
        if (SettingsCommandParser.Timeout(normalized) is not null)
            return null;

        // Check only negation patterns (they're at a specific position in _patterns)
        // Find the negation pattern index
        var negationPattern = _patterns.FirstOrDefault(p => p.IntentName == "NegatedCommand");
        if (negationPattern == null)
            return null;

        foreach (var keyword in negationPattern.Keywords)
        {
            if (IsSemanticMatch(lower, keyword.ToLowerInvariant(), lower, negationPattern.IntentName))
            {
                if (lower.Length < 3) continue;
                if (negationPattern.ExtractEntities(normalized) is not { } entities) continue;
                return new DeterministicMatch(negationPattern.IntentName, negationPattern.CapabilityId, entities);
            }
        }

        return null;
    }
}

internal sealed record CommandPattern(
    IReadOnlyList<string>                       Keywords,
    string                                      IntentName,
    CapabilityId                                CapabilityId,
    Func<string, Dictionary<string, object>?>   ExtractEntities);

public sealed record DeterministicMatch(
    string                     IntentName,
    CapabilityId               CapabilityId,
    Dictionary<string, object> Entities);
