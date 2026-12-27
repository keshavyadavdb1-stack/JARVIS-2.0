using System.Text.Json;
using System.Text.RegularExpressions;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.Understanding;

/// <summary>
/// AI-powered intent classifier for natural language understanding.
/// When deterministic matching fails, uses AI to understand user intent
/// and map to capabilities with confidence scoring.
/// 
/// UNIVERSAL NLU: Dynamically loads ALL capabilities from registry at construction time
/// and builds prompts that include every user-invocable capability automatically.
/// </summary>
public sealed class AIIntentClassifier
{
    private readonly IGenerate _aiGateway;
    private readonly ILogger<AIIntentClassifier> _logger;
    private readonly IReadOnlyList<CapabilityMetadata> _capabilityCache;
    private readonly IReadOnlyDictionary<string, CapabilityId> _intentNameToCapabilityId;

    private readonly ICapabilityArgumentSchemaProvider? _argumentSchemas;

    public AIIntentClassifier(
        IGenerate aiGateway, 
        ICapabilityRegistry registry,
        ILogger<AIIntentClassifier> logger,
        ICapabilityArgumentSchemaProvider? argumentSchemas = null,
        ICapabilityAvailability? availability = null)
    {
        _aiGateway = aiGateway;
        _logger = logger;
        _argumentSchemas = argumentSchemas;
        
        // Load all user/AI-invocable capabilities at construction time
        _capabilityCache = registry.Discover(
            categoryCode: null,
            visibility: null, // We'll filter both UserInvocable and AIInvocable
            includeDeprecated: false)
            .Where(m => m.Visibility == CapabilityVisibility.UserInvocable || 
                       m.Visibility == CapabilityVisibility.AIInvocable)
            .Where(m => availability?.IsAvailable(m.CapabilityId) ?? true)
            .ToList();
        
        // Build lookup dictionary for fast capability ID resolution.
        // AI returns PascalCase intent names without spaces (e.g. "CreateQuickNote"),
        // but DisplayName has spaces (e.g. "Create Quick Note"). Normalize keys by
        // removing spaces so both forms resolve correctly.
        _intentNameToCapabilityId = _capabilityCache
            .ToDictionary(
                m => m.DisplayName.Replace(" ", ""),
                m => m.CapabilityId,
                StringComparer.OrdinalIgnoreCase);
        
        _logger.LogInformation("[AIIntent] Initialized with {Count} capabilities from registry", 
            _capabilityCache.Count);
    }

    /// <summary>
    /// Filters capabilities by semantic relevance to user input to reduce prompt token usage.
    /// Returns top N most relevant capabilities (default 10) plus a few from each category for coverage.
    /// </summary>
    private IReadOnlyList<CapabilityMetadata> FilterCapabilitiesByRelevance(string userInput, int maxCapabilities = 10)
    {
        var lowerInput = userInput.ToLowerInvariant();
        var scoredCapabilities = new List<(CapabilityMetadata Capability, int Score)>();

        // Define keyword mappings for each capability category
        var categoryKeywords = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["SYS"] = ["volume", "brightness", "power", "lock", "shutdown", "restart", "sleep", "mute", "louder", "quieter", "brighter", "dimmer", "dark mode", "light mode", "battery", "time", "disk", "cpu", "memory", "health"],
            ["FILE"] = ["file", "folder", "create", "delete", "copy", "move", "rename", "search", "find", "desktop", "downloads", "documents", "pictures", "music"],
            ["WIN"] = ["window", "minimize", "maximize", "close", "restore", "arrange", "show desktop", "hide", "bring back", "active", "focus"],
            ["PROC"] = ["process", "kill", "terminate", "end", "task manager"],
            ["APP"] = ["launch", "open", "start", "run", "calculator", "notepad", "chrome", "word", "excel", "browser", "app", "application"],
            ["BROW"] = ["browser", "navigate", "go to", "open url", "google", "youtube", "github", "search web", "web search"],
            ["SRCH"] = ["search", "find", "locate", "query"],
            ["SCHED"] = ["remind", "schedule", "alarm", "timer", "calendar", "appointment"],
            ["MEM"] = ["remember", "note", "recall", "memory", "forget", "correct", "update", "export", "store", "preference"],
            ["AI"] = ["generate", "summarize", "translate", "analyze", "write", "compose", "draft"],
            ["DIAG"] = ["diagnostic", "system info", "specs", "benchmark"],
            ["NET"] = ["ping", "ip", "internet", "connection", "network", "dns"],
            ["UI"] = ["click", "type", "press", "keyboard", "mouse", "scroll", "element", "button", "textbox", "ui", "automation", "shortcut", "keystroke"],
            ["CFG"] = ["setting", "config", "toggle", "enable", "disable", "show hidden", "file extension"],
            ["PLUG"] = ["plugin", "extension", "addon"],
            ["EXT"] = ["weather", "email", "calendar", "external", "api"],
            ["COMM"] = ["send", "message", "notify", "email", "sms"],
            ["WFLW"] = ["workflow", "automation", "routine", "macro"],
            ["PROD"] = ["productivity", "focus", "pomodoro"],
            ["VOICE"] = ["voice", "speech", "tts", "stt", "wake word", "listen"]
        };

        foreach (var cap in _capabilityCache)
        {
            int score = 0;
            var capLower = cap.DisplayName.ToLowerInvariant();
            var descLower = cap.Description.ToLowerInvariant();
            var categoryCode = cap.CategoryCode;

            // Direct name/description matches (highest weight)
            foreach (var word in lowerInput.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (word.Length < 3) continue;
                if (capLower.Contains(word)) score += 10;
                if (descLower.Contains(word)) score += 5;
            }

            // Category keyword matches
            if (categoryKeywords.TryGetValue(categoryCode, out var keywords))
            {
                foreach (var keyword in keywords)
                {
                    if (lowerInput.Contains(keyword))
                    {
                        score += 8;
                    }
                }
            }

            // Common action verbs that map to categories
            var actionVerbBoost = categoryCode switch
            {
                "UI" when Regex.IsMatch(lowerInput, @"\b(type|press|click|key|mouse|scroll|shortcut)\b") => 15,
                "SYS" when Regex.IsMatch(lowerInput, @"\b(volume|brightness|power|lock|shutdown|mute)\b") => 15,
                "FILE" when Regex.IsMatch(lowerInput, @"\b(file|folder|create|delete|search|find)\b") => 15,
                "WIN" when Regex.IsMatch(lowerInput, @"\b(window|minimize|maximize|close|desktop)\b") => 15,
                "APP" when Regex.IsMatch(lowerInput, @"\b(launch|open|start|run)\b") => 15,
                "BROW" when Regex.IsMatch(lowerInput, @"\b(browser|navigate|go to|google|youtube)\b") => 15,
                "MEM" when Regex.IsMatch(lowerInput, @"\b(remember|note|recall|forget|memory)\b") => 15,
                "SCHED" when Regex.IsMatch(lowerInput, @"\b(remind|schedule|alarm|timer)\b") => 15,
                _ => 0
            };
            score += actionVerbBoost;

            // Always include a few from each category for coverage (small base score)
            score += 1;

            scoredCapabilities.Add((cap, score));
        }

        // Sort by score descending, take top N
        var topCapabilities = scoredCapabilities
            .OrderByDescending(x => x.Score)
            .Take(maxCapabilities)
            .Select(x => x.Capability)
            .ToList();

        // Personal facts have open-ended subjects that cannot be enumerated in the registry.
        var recall = _capabilityCache.FirstOrDefault(c => c.CapabilityId == CapabilityId.RecallMemory);
        if (recall != null && !topCapabilities.Contains(recall)) topCapabilities.Add(recall);

        _logger.LogDebug("[AIIntent] Candidate IDs: {Ids}", string.Join(", ", topCapabilities.Select(c => c.CapabilityId.Value)));
        _logger.LogDebug("[AIIntent] Filtered {Total} capabilities to {Filtered} for input: '{Input}'", 
            _capabilityCache.Count, topCapabilities.Count, Truncate(userInput, 50));

        return topCapabilities;
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";

    public async Task<AIIntentResult> ClassifyAsync(string userInput, CancellationToken ct = default,
        SessionContextReference? sessionContext = null)
    {
        try
        {
            
            var prompt = BuildPrompt(userInput);
            var corr = sessionContext?.ActiveTurnCorrelationId ?? JARVIS.Contracts.Common.CorrelationId.New();
            
            // Create a proper GenerationRequest
            var request = new GenerationRequest
            {
                PlanningBudget = sessionContext?.PlanningBudget,
                Context = new ContextPackage
                {
                    Items =
                    [
                        new ContextItem
                        {
                            Source = ContextItemSource.CurrentTurn,
                            Sensitivity = PrivacyTier.Internal,
                            Content = prompt,
                            AsOf = DateTimeOffset.UtcNow,
                            ProvenanceNote = "intent-classification-prompt"
                        }
                    ],
                    ExclusionSummary = "",
                    Degraded = false,
                    TotalTokensUsed = prompt.Length / 4,
                    CorrelationId = corr
                },
                Modality = GenerationModality.FreeText,
                CorrelationId = corr,
                PrivacyClassification = PrivacyTier.Internal,
                Deadline = TimeSpan.FromSeconds(10),
                MaxTokens = 400,
                Temperature = 0.3,
                StreamingEnabled = false,
                IsInternalTask = true
            };
            
            // Collect response
            var responseBuilder = new System.Text.StringBuilder();
            await foreach (var fragment in _aiGateway.GenerateStreamAsync(request, ct))
            {
                if (fragment.Kind == GenerationFragmentKind.TextChunk && fragment.TextChunk != null)
                {
                    responseBuilder.Append(fragment.TextChunk);
                }
                else if (fragment.Kind == GenerationFragmentKind.FinalResult && fragment.FinalResult?.Error is { } providerError)
                {
                    // F6: an outage arrives as a result with Error set, not an exception.
                    _logger.LogWarning("[AIIntent] No AI provider classified the request: {Error}", providerError);
                    return new AIIntentResult
                    {
                        CapabilityId = new CapabilityId(string.Empty),
                        Reasoning = $"AI provider error: {providerError}",
                        IsConversational = true,
                        ProviderUnavailable = true,
                        FailureMessage = fragment.FinalResult.FailureMessage,
                        BudgetExceeded = providerError == AIGatewayError.BudgetExceeded
                    };
                }
                else if (fragment.Kind == GenerationFragmentKind.FinalResult && fragment.FinalResult != null)
                {
                    // BUGFIX: Don't append FinalResult if we already have chunks - it duplicates the content
                    if (responseBuilder.Length == 0)
                    {
                        responseBuilder.Append(fragment.FinalResult.FullText);
                    }
                    break;
                }
            }
            
            var response = responseBuilder.ToString();
            
            var result = ParseResponse(response, userInput);
            
            var capIdValue = string.IsNullOrEmpty(result.CapabilityId.Value) ? "(none)" : result.CapabilityId.Value;
            _logger.LogInformation("[AIIntent] Intent: {Intent}, CapabilityId: {CapId}, Confidence: {Confidence:F2}", 
                result.IntentName ?? "Conversational", capIdValue, result.Confidence);
            
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "[AIIntent] Failed to classify intent");
            // Fallback: treat as conversational
            return new AIIntentResult
            {
                IntentName = null,
                CapabilityId = new CapabilityId(string.Empty),
                Confidence = 0.0,
                ExtractedArgs = new Dictionary<string, object>(),
                Reasoning = "AI classification failed, defaulting to conversational",
                IsConversational = true
            };
        }
    }

    private string BuildPrompt(string userInput)
    {
        // Filter capabilities by relevance to reduce token usage
        var relevantCapabilities = FilterCapabilitiesByRelevance(userInput, maxCapabilities: 10);
        
        // Group capabilities by category for organized prompt structure
        var categorizedCaps = relevantCapabilities
            .GroupBy(m => m.CategoryCode)
            .OrderBy(g => g.Key)
            .ToList();
        
        var capabilitiesSection = new System.Text.StringBuilder();
        capabilitiesSection.AppendLine("AVAILABLE CAPABILITIES:");
        capabilitiesSection.AppendLine();
        
        foreach (var group in categorizedCaps)
        {
            // Category header with full name
            var categoryName = GetCategoryDisplayName(group.Key);
            capabilitiesSection.AppendLine($"{categoryName} ({group.Key}):");
            
            foreach (var cap in group.OrderBy(c => c.DisplayName))
            {
                // Format: - DisplayName: Description args {name*: type} — names the handler accepts
                var schema = _argumentSchemas?.DescribeArguments(cap.CapabilityId);
                capabilitiesSection.AppendLine(schema is null
                    ? $"- {cap.DisplayName}: {cap.Description}"
                    : $"- {cap.DisplayName}: {cap.Description} args {schema}");
            }
            
            capabilitiesSection.AppendLine();
        }
        
        return $@"You are an intent classifier for JARVIS, a Windows PC personal assistant.

Choose the capability needed to answer or act. Questions requiring saved facts, live readings, or scheduled items are capability requests. General knowledge and social chat are conversational.

{capabilitiesSection}
RETURN FORMAT (JSON only, no markdown):
{{
    ""intent"": ""CapabilityDisplayName"" OR null if conversational,
    ""confidence"": 0.0 to 1.0,
    ""args"": {{...}} OR {{}}
}}

CRITICAL RULES:
0. **Arguments:** ""args"" must use exactly the argument names and types listed after ""args"" for the chosen capability (* = required). Never invent other names.
1. **Paths:** ""on desktop""/""to desktop""→Desktop, ""in downloads""→Downloads, ""in documents""→Documents, ""in pictures""→Pictures. Extract filenames: ""notes.txt on desktop""→filename=""notes.txt""
2. **Setting States:** ""enable""/""turn on""/""show""/""activate""→true; ""disable""/""turn off""/""hide""/""deactivate""→false; none→null (toggle)
3. **Volume & Brightness:** ""louder""/""turn it up""/""pump up""→delta +10; ""quieter""/""turn down""/""lower""→delta -10; ""mute""/""silence""→level 0; ""brighter""/""increase brightness""→delta +10; ""dimmer""/""darker screen""→delta -10; numbers: ""set volume to 50""→level 50
4. **Common Disambiguations:** ""show desktop""→ShowDesktop; ""hide everything""/""minimize all""/""clear screen""→ArrangeWindows layout=""minimizeall""; ""close all windows""/""close everything""→CloseAllWindows; ""dark mode""/""make it dark""→ToggleSystemSetting darkmode=true; ""light mode""/""make it light""→ToggleSystemSetting darkmode=false; ""file extensions""/""show extensions""→ToggleSystemSetting showfileextensions=true; ""hidden files""→ToggleSystemSetting showhiddenfiles=true; ""open [folder]""→IntelligentSystemControl; ""open [app]""→LaunchApplication; ""find my [item]""→SearchFiles or IntelligentSystemControl
5. Questions asking whether you remember something about the speaker require a lookup, even if phrased as a yes/no question. Use RecallMemory for their preferences and facts they told you. Supply query as the identifying subject nouns, retaining qualifiers that distinguish facts. For a remembered numerical value without a subject use number. Use the appropriate live capability for system readings or schedules. A read request never authorizes a setting change.
6. **Be Generous:** Accept variations (""make screen darker"", ""show me downloads"", ""find invoice""); ignore politeness (""can you"", ""please"", ""could you""); infer intent from minimal context; ""this""/""it""/""that""=active item
7. **Eye-Comfort vs Dark Mode:** Phrases with eyes/eye strain/glare/""too bright""/brightness/dim (""easier on my eyes"", ""dim the screen"", ""darker screen"")→ALWAYS brightness (SetDisplayBrightness), NEVER dark mode. Explicit ""dark mode"" phrases keep ToggleSystemSetting routing.

EXAMPLES:
Input: ""turn on dark mode"" → {{""intent"":""ToggleSystemSetting"",""confidence"":0.92,""args"":{{""setting"":""darkmode"",""enable"":true}}}}
Input: ""what is dark mode"" → {{""intent"":null,""confidence"":0.95,""args"":{{}}}}
Input: ""make it quieter"" → {{""intent"":""SetSystemVolume"",""confidence"":0.89,""args"":{{""delta"":-10}}}}
Input: ""create notes.txt on desktop"" → {{""intent"":""CreateFile"",""confidence"":0.93,""args"":{{""path"":""notes.txt on desktop""}}}}
Input: ""what is my test code"" → {{""intent"":""RecallMemory"",""confidence"":0.90,""args"":{{""query"":""test code""}}}}
Input: ""which colour do I like"" → {{""intent"":""RecallMemory"",""confidence"":0.88,""args"":{{""query"":""favourite colour""}}}}
Input: ""tell me my current volume"" → {{""intent"":null,""confidence"":0.95,""args"":{{}}}}

User said: ""{userInput}""";
    }
    
    private static string GetCategoryDisplayName(string categoryCode) =>
        categoryCode switch
        {
            "SYS" => "SYSTEM CONTROL",
            "FILE" => "FILE OPERATIONS",
            "WIN" => "WINDOW MANAGEMENT",
            "PROC" => "PROCESS CONTROL",
            "APP" => "APPLICATION INTEGRATION",
            "BROW" => "BROWSER AUTOMATION",
            "SRCH" => "SEARCH",
            "SCHED" => "SCHEDULING",
            "MEM" => "MEMORY OPERATIONS",
            "AI" => "AI GENERATION",
            "DIAG" => "DIAGNOSTICS",
            "NET" => "NETWORK",
            "UI"  => "UI AUTOMATION",
            "CFG" => "CONFIGURATION",
            "PLUG" => "PLUGIN MANAGEMENT",
            "EXT" => "EXTERNAL SERVICES",
            "COMM" => "COMMUNICATION",
            "WFLW" => "WORKFLOW EXECUTION",
            "PROD" => "PRODUCTIVITY",
            "VOICE" => "VOICE SETTINGS",
            _ => categoryCode
        };

    /// <summary>Closes an unterminated string and any open objects/arrays at the end of a JSON fragment.</summary>
    public static string CloseTruncatedJson(string fragment)
    {
        var closers = new Stack<char>();
        bool inString = false, escaped = false;
        foreach (var c in fragment)
        {
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }
            switch (c)
            {
                case '"': inString = true; break;
                case '{': closers.Push('}'); break;
                case '[': closers.Push(']'); break;
                case '}' or ']' when closers.Count > 0: closers.Pop(); break;
            }
        }

        var sb = new System.Text.StringBuilder(fragment.TrimEnd());
        if (escaped) sb.Length--;          // drop a dangling backslash
        if (inString) sb.Append('"');
        while (closers.Count > 0) sb.Append(closers.Pop());
        return sb.ToString();
    }

    private AIIntentResult ParseResponse(string aiResponse, string userInput = "")
    {
        try
        {
            // Clean response - remove markdown code blocks if present
            var cleaned = aiResponse.Trim();
            if (cleaned.StartsWith("```"))
            {
                cleaned = cleaned.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Where(line => !line.Trim().StartsWith("```"))
                    .Aggregate((a, b) => a + "\n" + b);
            }

            JsonDocument json;
            try { json = JsonDocument.Parse(cleaned); }
            catch (JsonException)
            {
                // A reply cut off at the end ("reasoning" is last) still carries a usable intent,
                // but only when intent, confidence and args all arrived whole. Closing a cut-off
                // value would run a different action: "Delete" + "File", half a path, level 5 of 50.
                if (!HasCompleteIntent(cleaned))
                {
                    _logger.LogWarning("[AIIntent] AI response was cut off before its arguments ended; not used");
                    return Unusable("AI response was incomplete");
                }
                json = JsonDocument.Parse(CloseTruncatedJson(cleaned));
                _logger.LogWarning("[AIIntent] AI response was truncated; parsed after closing it");
            }
            var root = json.RootElement;

            var intentName = root.GetProperty("intent").ValueKind == JsonValueKind.Null
                ? null
                : root.GetProperty("intent").GetString();

            var confidence = root.GetProperty("confidence").GetDouble();
            // "reasoning" is no longer requested (unused, and it cost output tokens); accept it if sent.
            var reasoning = root.TryGetProperty("reasoning", out var reasoningEl) && reasoningEl.ValueKind == JsonValueKind.String
                ? reasoningEl.GetString() ?? ""
                : "";

            var args = new Dictionary<string, object>();
            if (root.TryGetProperty("args", out var argsElement) && 
                argsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in argsElement.EnumerateObject())
                {
                    args[prop.Name] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => prop.Value.GetString() ?? "",
                        JsonValueKind.Number => prop.Value.GetDouble(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.Null => null!,
                        _ => prop.Value.Clone()
                    };
                }
            }

            // ──────────────────────────────────────────────────────────────────
            // PHASE 3: Intelligent Parameter Extraction
            // ──────────────────────────────────────────────────────────────────
            
            // 1. Path resolution
            args = ResolvePaths(args);
            
            // 2. Boolean inference for settings
            args = InferBooleanSettings(args);
            
            // 3. Intent-specific normalization
            if (intentName != null)
            {
                args = NormalizeArgumentsForIntent(intentName, args, userInput);
            }

            // Map intent name to CapabilityId AND normalize the intent name
            string normalizedIntentName = intentName ?? string.Empty;
            var capabilityId = intentName != null ? MapIntentToCapabilityId(intentName, out normalizedIntentName) 
                                                : new CapabilityId(string.Empty);
            
            if (capabilityId == CapabilityId.RecallMemory)
            {
                args.TryGetValue("query", out var topic);
                args["query"] = DeterministicCommandMatcher.RecallQuery(userInput, topic?.ToString());
            }

            // FIX: Use the normalized intent name (e.g., "SearchFiles" instead of "search_files")
            // This ensures ComposeCapabilityResponse receives the correct format
            var finalIntentName = intentName != null && !string.IsNullOrEmpty(normalizedIntentName) 
                                    ? normalizedIntentName 
                                    : intentName;

            return new AIIntentResult
            {
                IntentName = finalIntentName,
                CapabilityId = capabilityId,
                Confidence = confidence,
                ExtractedArgs = args,
                Reasoning = reasoning,
                IsConversational = intentName == null
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[AIIntent] Failed to parse AI response ({ErrorType})", ex.GetType().Name);
            return Unusable("Failed to parse AI response");
        }
    }

    private static AIIntentResult Unusable(string reason) => new()
    {
        IntentName = null,
        CapabilityId = new CapabilityId(string.Empty),
        Confidence = 0.0,
        ExtractedArgs = new Dictionary<string, object>(),
        Reasoning = reason,
        IsConversational = true
    };

    /// <summary>
    /// True when a cut-off reply contains the whole of "intent", "confidence" and "args". The reader is
    /// told more input may follow, so a value touching the end of the text does not count as whole.
    /// </summary>
    public static bool HasCompleteIntent(string fragment)
    {
        var whole = new HashSet<string>(StringComparer.Ordinal);
        var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(fragment), isFinalBlock: false, state: default);
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString()!;
                if (!reader.Read() || !reader.TrySkip()) break;
                if (!whole.Add(name)) return false; // the same key twice: which one was meant?
            }
        }
        catch (JsonException) { return false; }
        return whole.IsSupersetOf(["intent", "confidence", "args"]);
    }
    
    /// <summary>
    /// Resolves path keywords to absolute paths.
    /// "on desktop" → C:\Users\Username\Desktop
    /// "in downloads" → C:\Users\Username\Downloads
    /// </summary>
    private static Dictionary<string, object> ResolvePaths(Dictionary<string, object> args)
    {
        var pathArgNames = new[] { "path", "filePath", "folderPath", "location", "sourcePath", "destinationPath", "oldPath", "newPath" };
        
        foreach (var argName in pathArgNames)
        {
            if (args.TryGetValue(argName, out var value) && value is string pathStr)
            {
                var resolved = pathStr;
                var lowerPath = pathStr.ToLowerInvariant();
                
                // Extract filename if present (e.g., "notes.txt on desktop" → "notes.txt")
                string? filename = null;
                if (lowerPath.Contains(" on desktop"))
                {
                    filename = pathStr.Split(" on desktop", StringSplitOptions.RemoveEmptyEntries)[0].Trim();
                    resolved = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), filename);
                }
                else if (lowerPath.Contains(" to desktop"))
                {
                    filename = pathStr.Split(" to desktop", StringSplitOptions.RemoveEmptyEntries)[0].Trim();
                    resolved = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), filename);
                }
                else if (lowerPath.Contains(" in downloads"))
                {
                    filename = pathStr.Split(" in downloads", StringSplitOptions.RemoveEmptyEntries)[0].Trim();
                    resolved = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", filename);
                }
                else if (lowerPath.Contains(" in documents"))
                {
                    filename = pathStr.Split(" in documents", StringSplitOptions.RemoveEmptyEntries)[0].Trim();
                    resolved = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), filename);
                }
                else if (lowerPath.Contains(" in pictures"))
                {
                    filename = pathStr.Split(" in pictures", StringSplitOptions.RemoveEmptyEntries)[0].Trim();
                    resolved = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), filename);
                }
                else if (lowerPath.Contains(" in music"))
                {
                    filename = pathStr.Split(" in music", StringSplitOptions.RemoveEmptyEntries)[0].Trim();
                    resolved = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), filename);
                }
                else if (lowerPath == "desktop")
                {
                    resolved = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                }
                else if (lowerPath == "downloads")
                {
                    resolved = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                }
                else if (lowerPath == "documents")
                {
                    resolved = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                }
                else if (lowerPath == "pictures")
                {
                    resolved = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                }
                else if (lowerPath == "music")
                {
                    resolved = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
                }
                
                if (resolved != pathStr)
                {
                    args[argName] = resolved;
                }
            }
        }
        
        return args;
    }
    
    /// <summary>
    /// Infers boolean values for setting toggles based on natural language.
    /// "enable", "turn on", "show", "activate" → true
    /// "disable", "turn off", "hide", "deactivate" → false
    /// </summary>
    private static Dictionary<string, object> InferBooleanSettings(Dictionary<string, object> args)
    {
        if (args.TryGetValue("enable", out var enableValue) && enableValue is string enableStr)
        {
            var lower = enableStr.ToLowerInvariant();
            if (lower is "enable" or "turn on" or "show" or "activate" or "on" or "yes" or "true")
            {
                args["enable"] = true;
            }
            else if (lower is "disable" or "turn off" or "hide" or "deactivate" or "off" or "no" or "false")
            {
                args["enable"] = false;
            }
        }
        
        return args;
    }
    
    /// <summary>
    /// Normalizes arguments for specific intents.
    /// </summary>
    private static Dictionary<string, object> NormalizeArgumentsForIntent(string intentName, Dictionary<string, object> args, string userInput)
    {
        var lowerInput = userInput.ToLowerInvariant();
        
        // Volume normalization
        if (intentName is "SetSystemVolume" or "Set Volume")
        {
            if (!args.ContainsKey("level") && !args.ContainsKey("delta"))
            {
                // Check for emphatic "pump up" / "blast" / "max"
                if (Regex.IsMatch(lowerInput, @"\b(pump up|blast|max|maximum|full blast)\b"))
                {
                    args["level"] = 100;
                }
                else if (Regex.IsMatch(lowerInput, @"\b(up|higher|louder|increase)\b"))
                {
                    args["delta"] = lowerInput.Contains("pump") ? 15 : 10;
                }
                else if (Regex.IsMatch(lowerInput, @"\b(down|lower|quieter|decrease)\b"))
                {
                    args["delta"] = -10;
                }
                else if (Regex.IsMatch(lowerInput, @"\b(mute|silence)\b"))
                {
                    args["level"] = 0;
                }
            }
        }
        
        // Brightness normalization
        if (intentName is "SetDisplayBrightness" or "Set Brightness" or "Set Display Brightness")
        {
            if (!args.ContainsKey("level") && !args.ContainsKey("delta"))
            {
                if (Regex.IsMatch(lowerInput, @"\b(brighter|increase|up)\b"))
                {
                    args["delta"] = 10;
                }
                else if (Regex.IsMatch(lowerInput, @"\b(dimmer|darker|dim|decrease|down|easier on my eyes|too bright|eye strain|glare)\b"))
                {
                    args["delta"] = -10;
                }
            }
        }
        
        // Media playback normalization
        if (intentName is "ControlMediaPlayback" or "Control Media Playback")
        {
            if (!args.ContainsKey("command"))
            {
                if (Regex.IsMatch(lowerInput, @"\b(play|start|resume)\b"))
                {
                    args["command"] = "Play";
                }
                else if (Regex.IsMatch(lowerInput, @"\b(pause|stop)\b"))
                {
                    args["command"] = "Pause";
                }
                else if (Regex.IsMatch(lowerInput, @"\b(next|skip|forward)\b"))
                {
                    args["command"] = "Next";
                }
                else if (Regex.IsMatch(lowerInput, @"\b(previous|back|prev)\b"))
                {
                    args["command"] = "Previous";
                }
            }
        }
        
        // Window operations
        if (intentName is "MinimizeWindow" or "MaximizeWindow" or "CloseWindow" or "RestoreWindow")
        {
            // If no windowPattern specified, it implies active window
            if (!args.ContainsKey("windowPattern"))
            {
                args["windowPattern"] = "";
            }
        }
        
        // LaunchApplication normalization - map appName to appIdentifier
        if (intentName is "LaunchApplication")
        {
            if (args.TryGetValue("appName", out var appNameValue) && appNameValue is string appName)
            {
                args["appIdentifier"] = appName;
                args.Remove("appName");
            }
        }

        // Reminder normalization - extract time parameters using NaturalLanguageTimeParser
        if (intentName is "CreateReminder"
            && ReminderCommandParser.TryParse(userInput) is { IntentName: "CreateReminder" } local
            && !local.Entities.ContainsKey("clarify"))
        {
            // The local parser understood the time exactly ("every weekday at 9:30", "until friday"): use its
            // time instead of the AI's guess. The AI's message stays (one step of a plan may name only part).
            foreach (var k in new[] { "delay", "time", "delaySeconds", "delayMinutes", "fireAtUtc", "recurrence", "recurrenceType" })
                args.Remove(k);
            foreach (var (k, v) in local.Entities)
                if (k != "message" || !args.ContainsKey("message"))
                    args[k] = v;
        }
        else if (intentName is "CreateReminder")
        {
            // Handle AI's "delay" or "time" field (e.g., "1 minute", "in 1 minute", "30 minutes", "2 hours")
            string? delayStr = null;
            if (args.TryGetValue("delay", out var delayValue) && delayValue is string d)
            {
                delayStr = d;
                args.Remove("delay");
            }
            else if (args.TryGetValue("time", out var timeValue) && timeValue is string t)
            {
                delayStr = t;
                args.Remove("time");
            }

            // Handle AI's "delaySeconds" field (numeric, e.g., 60)
            if (args.TryGetValue("delaySeconds", out var delaySecondsValue) && delaySecondsValue is JsonElement delaySecondsElem)
            {
                if (delaySecondsElem.ValueKind == JsonValueKind.Number)
                {
                    var delaySeconds = delaySecondsElem.GetDouble();
                    args["delayMinutes"] = delaySeconds / 60.0;
                }
                args.Remove("delaySeconds");
            }
            else if (args.TryGetValue("delaySeconds", out var delaySecondsValue2) && delaySecondsValue2 is double delaySeconds)
            {
                args["delayMinutes"] = delaySeconds / 60.0;
                args.Remove("delaySeconds");
            }

            if (!string.IsNullOrWhiteSpace(delayStr))
            {
                // ExtractDelayMinutes expects "in X minutes" format, so prepend "in " if not present
                var normalizedDelay = delayStr.StartsWith("in ", StringComparison.OrdinalIgnoreCase) 
                    ? delayStr 
                    : "in " + delayStr;
                var delayMinutes = EntityExtractor.ExtractDelayMinutes(normalizedDelay);
                if (delayMinutes.HasValue)
                {
                    args["delayMinutes"] = delayMinutes.Value;
                }
            }

            // Extract message if not provided
            if (!args.ContainsKey("message"))
            {
                // Try to extract message from user input by removing time phrases
                var (_, cleanMessage, _, _) = NaturalLanguageTimeParser.ExtractReminderTime(userInput);
                if (!string.IsNullOrWhiteSpace(cleanMessage))
                {
                    args["message"] = cleanMessage;
                }
            }

            // Extract time parameters if not provided
            if (!args.ContainsKey("delayMinutes") && !args.ContainsKey("fireAtUtc") && !args.ContainsKey("recurrence") && !args.ContainsKey("recurrenceType"))
            {
                var fireAt = NaturalLanguageTimeParser.TryParse(userInput);
                if (fireAt.HasValue)
                {
                    var delay = fireAt.Value - DateTimeOffset.UtcNow;
                    if (delay.TotalMinutes > 0)
                    {
                        args["delayMinutes"] = delay.TotalMinutes;
                    }
                    else
                    {
                        args["fireAtUtc"] = fireAt.Value.ToString("O");
                    }
                }
                else
                {
                    // Fallback: try to extract delay directly from text
                    var delayMinutes = EntityExtractor.ExtractDelayMinutes(userInput);
                    if (delayMinutes.HasValue)
                    {
                        args["delayMinutes"] = delayMinutes.Value;
                    }
                }
            }
        }

        return args;
    }
    
    private CapabilityId MapIntentToCapabilityId(string intentName, out string normalizedIntentName)
    {
        // Try exact match first (PascalCase without spaces)
        var key = intentName.Replace(" ", "");
        if (_intentNameToCapabilityId.TryGetValue(key, out var capabilityId))
        {
            normalizedIntentName = intentName;
            return capabilityId;
        }
        
        // Try case-insensitive match
        foreach (var kvp in _intentNameToCapabilityId)
        {
            if (string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                normalizedIntentName = kvp.Key;
                return kvp.Value;
            }
        }
        
        // If not found, return empty CapabilityId
        normalizedIntentName = string.Empty;
        return new CapabilityId(string.Empty);
    }
    
    public sealed record AIIntentResult
    {
        public string? IntentName { get; init; }
        public CapabilityId CapabilityId { get; init; }
        public double Confidence { get; init; }
        public Dictionary<string, object> ExtractedArgs { get; init; } = new();
        public string Reasoning { get; init; } = string.Empty;
        public bool IsConversational { get; init; }

        /// <summary>F6: no AI provider answered; the turn should not try the providers again.</summary>
        public bool ProviderUnavailable { get; init; }
        public bool BudgetExceeded { get; init; }
        /// <summary>Why no provider answered, in words for the user.</summary>
        public string? FailureMessage { get; init; }
    }
}
