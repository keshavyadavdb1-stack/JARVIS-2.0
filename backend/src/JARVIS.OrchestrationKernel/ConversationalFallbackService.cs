using Microsoft.Extensions.Logging;

namespace JARVIS.OrchestrationKernel;

/// <summary>
/// Provides static fallback responses for common conversational inputs
/// when AI providers are unavailable (BUG-022 fix).
/// 
/// These responses ensure basic conversational capability without requiring
/// external AI services, improving first-time user experience.
/// </summary>
public sealed class ConversationalFallbackService
{
    private readonly ILogger<ConversationalFallbackService> _logger;
    
    // Static responses for common conversational patterns
    private static readonly Dictionary<string, string[]> _fallbackResponses = new(StringComparer.OrdinalIgnoreCase)
    {
        // Greetings
        ["hello"] = [
            "Hello! I'm JARVIS, your Windows assistant. I can help you control your system, manage windows, search files, and much more.",
            "Hi there! How can I assist you today?",
            "Hello! Ready to help. Try asking me to 'list my capabilities' or just tell me what you need."
        ],
        ["hi"] = [
            "Hi! What can I do for you?",
            "Hello! How can I help?",
            "Hi there! I'm ready to assist."
        ],
        ["hey"] = [
            "Hey! What do you need?",
            "Hi! How can I help you today?",
            "Hello! Ready when you are."
        ],
        ["good morning"] = [
            "Good morning! Hope you have a productive day ahead.",
            "Morning! Ready to help you get started.",
            "Good morning! What can I help you with today?"
        ],
        ["good afternoon"] = [
            "Good afternoon! How can I assist you?",
            "Afternoon! What do you need help with?",
            "Good afternoon! Ready to help."
        ],
        ["good evening"] = [
            "Good evening! How may I assist you?",
            "Evening! What can I do for you?",
            "Good evening! Ready to help."
        ],
        
        // Capabilities inquiry
        ["what can you do"] = [
            "I can help you with:\n• System control (volume, brightness, power)\n• Window management (minimize, maximize, close)\n• File operations (search, open, move, delete)\n• Application control (launch, terminate)\n• Web browsing and searches\n• Reminders and schedules\n• Memory and context tracking\n• Weather information\n• Media playback control\n\nTry saying things like 'set volume to 50', 'open calculator', 'search for documents', or 'remind me in 10 minutes'."
        ],
        ["what are your capabilities"] = [
            "I have 68 capabilities across these categories:\n\n• System Control (volume, brightness, power state)\n• File Management (search, create, move, delete)\n• Window Management (focus, arrange, minimize, maximize)\n• Process Control (launch apps, manage processes)\n• Browser Automation (navigate, extract content)\n• Scheduling (reminders, timers)\n• Memory & Knowledge (remember facts, recall information)\n• External Services (weather, web search)\n• Media Control (play, pause, next)\n• Configuration Management\n\nJust ask me to do something and I'll help!"
        ],
        ["help"] = [
            "Here are some example commands:\n\n**System:**\n• 'set volume to 50' or 'make it louder'\n• 'set brightness to 70'\n• 'lock screen' or 'sleep'\n\n**Windows:**\n• 'minimize all windows'\n• 'show desktop'\n• 'close calculator'\n\n**Files:**\n• 'search for documents'\n• 'open my downloads folder'\n\n**Apps:**\n• 'open calculator'\n• 'launch chrome'\n\n**Other:**\n• 'weather in London'\n• 'remind me in 5 minutes'\n• 'what time is it'\n\nWhat would you like to do?"
        ],
        ["list capabilities"] = [
            "I have capabilities in these areas:\n\n1. System Control - volume, brightness, power\n2. File Operations - search, create, move, delete\n3. Window Management - minimize, maximize, arrange\n4. Process Control - launch, terminate processes\n5. Browser Automation - navigate, search\n6. Scheduling - reminders, timers\n7. Memory Operations - remember, recall facts\n8. External Services - weather, web search\n9. Media Control - play, pause, skip\n10. Analytics & Monitoring\n\nTry asking me to perform any of these tasks!"
        ],
        
        // Acknowledgements
        ["thanks"] = [
            "You're welcome!",
            "Happy to help!",
            "Anytime!",
            "My pleasure!"
        ],
        ["thank you"] = [
            "You're very welcome!",
            "Glad I could help!",
            "Anytime!",
            "Happy to assist!"
        ],
        
        // Identity/About
        ["who are you"] = [
            "I'm JARVIS - a local-first Windows AI assistant. I help you control your system with voice commands and natural language. I run entirely on your machine, keeping your data private and secure."
        ],
        ["what are you"] = [
            "I'm JARVIS, your Windows desktop assistant. I'm designed to help you control your computer using natural language - whether that's managing windows, searching files, launching apps, or getting information."
        ],
        ["what is your name"] = [
            "I'm JARVIS - Just A Rather Very Intelligent System. Your personal Windows assistant."
        ],
        
        // Status
        ["how are you"] = [
            "I'm operating normally and ready to help!",
            "All systems operational! What can I do for you?",
            "Functioning well, thank you! How can I assist?"
        ],
        ["are you working"] = [
            "Yes, I'm online and ready to assist!",
            "All systems operational! What do you need?",
            "Working perfectly! How can I help?"
        ],
        
        // Farewells
        ["goodbye"] = [
            "Goodbye! Call me anytime you need help.",
            "See you later!",
            "Goodbye! Have a great day!"
        ],
        ["bye"] = [
            "Bye!",
            "See you!",
            "Take care!"
        ],
        ["see you later"] = [
            "See you later!",
            "Until next time!",
            "Catch you later!"
        ],
        
        // Generic conversational
        ["ok"] = [
            "Understood. Let me know if you need anything else.",
            "Alright. What else can I help with?",
            "Got it."
        ],
        ["okay"] = [
            "Great! Anything else?",
            "Alright! What else can I do for you?",
            "Understood."
        ]
    };
    
    public ConversationalFallbackService(ILogger<ConversationalFallbackService> logger)
    {
        _logger = logger;
    }
    
    /// <summary>
    /// Attempts to find a static fallback response for the given input.
    /// Returns null if no fallback is available (should proceed with AI).
    /// </summary>
    public string? TryGetFallback(string input) => TryGetFallback(input, exactOnly: false);

    /// <param name="exactOnly">Only whole-phrase matches; no substring or capability-question matching.</param>
    public string? TryGetFallback(string input, bool exactOnly)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;
            
        var normalized = input.Trim().ToLowerInvariant();
        
        // Remove common prefixes
        normalized = StripPrefixes(normalized);
        
        // Exact match
        if (_fallbackResponses.TryGetValue(normalized, out var responses))
        {
            _logger.LogInformation("[ConversationalFallback] Found exact match for '{Input}'", input);
            return SelectResponse(responses);
        }

        if (exactOnly)
            return null;

        // Fuzzy match - check if input contains any key
        foreach (var (pattern, responseSet) in _fallbackResponses)
        {
            if (normalized.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("[ConversationalFallback] Found fuzzy match '{Pattern}' for '{Input}'", pattern, input);
                return SelectResponse(responseSet);
            }
        }
        
        // Check for capability-related questions
        if (IsCapabilityQuestion(normalized))
        {
            _logger.LogInformation("[ConversationalFallback] Detected capability question: '{Input}'", input);
            return _fallbackResponses["what can you do"][0];
        }
        
        _logger.LogDebug("[ConversationalFallback] No fallback found for '{Input}'", input);
        return null;
    }
    
    private static string StripPrefixes(string input)
    {
        var prefixes = new[] { "jarvis", "hey jarvis", "hey", "please", "can you", "could you", "would you" };
        
        foreach (var prefix in prefixes)
        {
            if (input.StartsWith(prefix + " ", StringComparison.OrdinalIgnoreCase))
            {
                input = input.Substring(prefix.Length).TrimStart();
            }
        }
        
        return input;
    }
    
    private static bool IsCapabilityQuestion(string input)
    {
        var indicators = new[]
        {
            "what can",
            "what do",
            "what are",
            "list",
            "show me",
            "tell me what",
            "capabilities",
            "functions",
            "features",
            "able to do",
            "help me with"
        };
        
        return indicators.Any(indicator => input.Contains(indicator, StringComparison.OrdinalIgnoreCase));
    }
    
    private string SelectResponse(string[] responses)
    {
        // If multiple responses available, rotate through them for variety
        // For now, just return first one (can add random selection later)
        return responses[0];
    }
}
