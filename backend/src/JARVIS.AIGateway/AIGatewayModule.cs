using JARVIS.AIGateway.Providers;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JARVIS.AIGateway;

/// <summary>
/// DI registration for the AI Gateway.
/// ADR-012: composition root calls this; no other module instantiates the gateway directly.
///
/// Provider order: Preferred → Fallbacks (from appsettings AI:PreferredProvider / AI:FallbackProviders)
/// Each provider gets its own named HttpClient with a 30s timeout.
/// Circuit breakers are singletons — state persists for the lifetime of the process.
/// </summary>
public static class AIGatewayModule
{
    private static IProviderAdapter? CreateAdapter(string id, HttpClient http) => id switch
    {
        "groq"       => new GroqAdapter(http),
        "openrouter" => new OpenRouterAdapter(http),
        "gemini"     => new GeminiAdapter(http),
        _ => null
    };

    public static IServiceCollection AddAIGateway(this IServiceCollection services)
    {
        // Named HttpClients — one per provider, independent timeouts
        services.AddHttpClient("groq",       c => c.Timeout = TimeSpan.FromSeconds(45));
        services.AddHttpClient("gemini",     c => c.Timeout = TimeSpan.FromSeconds(45));
        services.AddHttpClient("openrouter", c => c.Timeout = TimeSpan.FromSeconds(45));

        services.AddSingleton<AIGatewayConfig>(sp =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var defaults = new AIGatewayConfig();
            return new AIGatewayConfig
            {
                PreferredProvider  = cfg["AI:PreferredProvider"]  ?? defaults.PreferredProvider,
                FallbackProviders  = cfg.GetSection("AI:FallbackProviders")
                                        .Get<string[]>() ?? defaults.FallbackProviders,
                DefaultMaxTokens   = int.TryParse(cfg["AI:MaxTokensPerTurn"], out var mt) ? mt : defaults.DefaultMaxTokens,
                MaxInputTokens     = int.TryParse(cfg["AI:MaxInputTokens"], out var mit) ? mit : defaults.MaxInputTokens,
                Temperature        = double.TryParse(cfg["AI:Temperature"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var temp) ? temp : defaults.Temperature,
                MaxCostPerTurnUsd  = decimal.TryParse(cfg["AI:MaxCostPerTurnUsd"], System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var cost) ? cost : defaults.MaxCostPerTurnUsd,
                EnableTokenLogging = bool.TryParse(cfg["AI:EnableTokenLogging"], out var log) ? log : defaults.EnableTokenLogging,
                
                // Permanent fix: Allow model override from appsettings.json
                GroqModel          = cfg["AI:GroqModel"] ?? defaults.GroqModel,
                GeminiModel        = cfg["AI:GeminiModel"] ?? defaults.GeminiModel,
                OpenRouterModel    = cfg["AI:OpenRouterModel"] ?? defaults.OpenRouterModel
            };
        });

        services.AddSingleton<ICheckApiKey>(sp => new ApiKeyChecker(id =>
            CreateAdapter(id, sp.GetRequiredService<IHttpClientFactory>().CreateClient(id))));

        services.AddSingleton<CloudAIGateway>(sp =>
        {
            var config     = sp.GetRequiredService<AIGatewayConfig>();
            var secrets    = sp.GetRequiredService<ISecretsAdapter>();
            var eventBus   = sp.GetRequiredService<IEventBus>();
            var logger     = sp.GetRequiredService<ILogger<CloudAIGateway>>();
            var httpFactory= sp.GetRequiredService<IHttpClientFactory>();

            // Build ordered provider list: preferred first, then fallbacks
            var allProviderIds = new[] { config.PreferredProvider }
                .Concat(config.FallbackProviders)
                .Distinct()
                .ToList();

            var circuitDirectory = sp.GetRequiredService<IConfiguration>()["JARVIS:CircuitBreakerDirectory"]
                ?? Path.Combine(AppContext.BaseDirectory, "data", "circuit_breakers");
            var providers = allProviderIds
                .Select<string, (IProviderAdapter, CircuitBreaker)?>(id =>
                {
                    var http    = httpFactory.CreateClient(id);
                    
                    // MED-6: Circuit breaker with persistence path (ADR-021)
                    var persistencePath = Path.Combine(circuitDirectory, $"{id}.json");
                    var breaker = new CircuitBreaker(id, eventBus, persistencePath: persistencePath);

                    var adapter = CreateAdapter(id, http);

                    return adapter is null ? null : ((IProviderAdapter, CircuitBreaker)?)(adapter, breaker);
                })
                .Where(p => p.HasValue)
                .Select(p => p!.Value)
                .ToList();

            // Startup API key validation (synchronous for DI factory)
            var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
            var startupLogger = loggerFactory.CreateLogger("JARVIS.AIGateway.StartupValidation");
            
            if (!providers.Any(p => p.Item1.GetType().Name.Contains("Groq", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    var groqKey = secrets.GetSecretAsync("AI:GroqApiKey", 
                        JARVIS.Contracts.Common.ModuleIdentity.AIGateway).GetAwaiter().GetResult();
                    if (string.IsNullOrWhiteSpace(groqKey))
                    {
                        startupLogger.LogWarning("Groq API key not configured - Groq provider will not be available");
                    }
                }
                catch
                {
                    startupLogger.LogWarning("Groq API key not configured - Groq provider will not be available");
                }
            }

            if (!providers.Any(p => p.Item1.GetType().Name.Contains("OpenRouter", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    var orKey = secrets.GetSecretAsync("AI:OpenRouterApiKey", 
                        JARVIS.Contracts.Common.ModuleIdentity.AIGateway).GetAwaiter().GetResult();
                    if (string.IsNullOrWhiteSpace(orKey))
                    {
                        startupLogger.LogWarning("OpenRouter API key not configured - OpenRouter provider will not be available");
                    }
                }
                catch
                {
                    startupLogger.LogWarning("OpenRouter API key not configured - OpenRouter provider will not be available");
                }
            }

            return new CloudAIGateway(providers, secrets, eventBus, logger, config);
        });

        // Register all three IFC-AG interfaces pointing at the same singleton
        services.AddSingleton<IGenerate>(sp        => sp.GetRequiredService<CloudAIGateway>());
        services.AddSingleton<IProposePlan>(sp      => sp.GetRequiredService<CloudAIGateway>());
        services.AddSingleton<IProviderHealth>(sp   => sp.GetRequiredService<CloudAIGateway>());

        return services;
    }

    /// <summary>
    /// Register vision analysis services based on configuration.
    /// Supports: Cloud (Gemini), Local (Tesseract OCR only), or Hybrid (Quota-aware routing).
    /// Hybrid mode prefers cloud AI, tracks quota, and auto-switches to OCR when exhausted.
    /// </summary>
    public static IServiceCollection AddVisionServices(this IServiceCollection services)
    {
        // Register quota manager as singleton
        services.AddSingleton<Vision.VisionQuotaManager>(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var dataDir = config.GetValue<string>("JARVIS:DataDirectory", 
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "JARVIS"));
            
            // Expand environment variables
            dataDir = Environment.ExpandEnvironmentVariables(dataDir);
            
            var dailyLimit = config.GetValue<int>("Vision:DailyQuotaLimit", 1500); // Gemini free tier
            var logger = sp.GetRequiredService<ILogger<Vision.VisionQuotaManager>>();
            
            return new Vision.VisionQuotaManager(dataDir, dailyLimit, logger);
        });

        services.AddSingleton<IVisionAnalysis>(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var visionMode = config.GetValue<string>("Vision:Mode", "Hybrid");

            // Always create cloud vision service (for fallback)
            var aiGateway = sp.GetRequiredService<IGenerate>();
            var cloudVision = new VisionAnalysisService(
                aiGateway,
                sp.GetRequiredService<ILogger<VisionAnalysisService>>());

            // Hybrid mode: Quota-aware routing (prefers cloud, falls back to OCR)
            if (visionMode == "Hybrid")
            {
                try
                {
                    // NEXT-7 FIX: Auto-detect Tesseract if path is null/invalid
                    var tesseractPath = config.GetValue<string>("Vision:TesseractPath");
                    if (string.IsNullOrWhiteSpace(tesseractPath) || !System.IO.File.Exists(tesseractPath))
                    {
                        tesseractPath = TryFindTesseractPath();
                        if (tesseractPath == null)
                        {
                            var fallbackLogger = sp.GetRequiredService<ILogger<VisionAnalysisService>>();
                            fallbackLogger.LogWarning(
                                "Tesseract OCR not found. Install from https://github.com/UB-Mannheim/tesseract/wiki " +
                                "or set Vision:TesseractPath in appsettings.json. Falling back to cloud-only vision.");
                            return cloudVision;
                        }
                    }
                    
                    var tesseractLanguages = config.GetValue<string>("Vision:TesseractLanguages", "eng+hin");

                    var ocrLogger = sp.GetRequiredService<ILogger<Vision.TesseractOCRService>>();
                    var ocr = new Vision.TesseractOCRService(tesseractPath, tesseractLanguages, ocrLogger);

                    var quotaManager = sp.GetRequiredService<Vision.VisionQuotaManager>();
                    var hybridLogger = sp.GetRequiredService<ILogger<Vision.IntelligentHybridVisionService>>();
                    var hybridVision = new Vision.IntelligentHybridVisionService(ocr, aiGateway, quotaManager, hybridLogger);

                    hybridLogger.LogInformation("Vision mode: Hybrid (Quota-aware: Cloud AI → OCR fallback). Tesseract: {Path}", tesseractPath);
                    return hybridVision;
                }
                catch (Exception ex)
                {
                    var fallbackLogger = sp.GetRequiredService<ILogger<VisionAnalysisService>>();
                    fallbackLogger.LogError(ex, "Failed to initialize hybrid vision, falling back to cloud only");
                    return cloudVision;
                }
            }

            // Local mode: Tesseract OCR only (no AI, offline)
            if (visionMode == "Local")
            {
                try
                {
                    // NEXT-7 FIX: Auto-detect Tesseract if path is null/invalid
                    var tesseractPath = config.GetValue<string>("Vision:TesseractPath");
                    if (string.IsNullOrWhiteSpace(tesseractPath) || !System.IO.File.Exists(tesseractPath))
                    {
                        tesseractPath = TryFindTesseractPath();
                        if (tesseractPath == null)
                        {
                            var fallbackLogger = sp.GetRequiredService<ILogger<VisionAnalysisService>>();
                            fallbackLogger.LogError(
                                "Tesseract OCR not found and Local mode requested. Install from " +
                                "https://github.com/UB-Mannheim/tesseract/wiki or set Vision:TesseractPath. " +
                                "Falling back to cloud.");
                            return cloudVision;
                        }
                    }
                    
                    var tesseractLanguages = config.GetValue<string>("Vision:TesseractLanguages", "eng+hin");

                    var ocrLogger = sp.GetRequiredService<ILogger<Vision.TesseractOCRService>>();
                    var ocr = new Vision.TesseractOCRService(tesseractPath, tesseractLanguages, ocrLogger);

                    var localLogger = sp.GetRequiredService<ILogger<Vision.TesseractOnlyVisionService>>();
                    var localVision = new Vision.TesseractOnlyVisionService(ocr, localLogger);

                    localLogger.LogInformation("Vision mode: Local (Tesseract OCR only - offline, no AI). Tesseract: {Path}", tesseractPath);
                    return localVision;
                }
                catch (Exception ex)
                {
                    var fallbackLogger = sp.GetRequiredService<ILogger<VisionAnalysisService>>();
                    fallbackLogger.LogError(ex, "Failed to initialize local vision, falling back to cloud");
                    return cloudVision;
                }
            }

            // Cloud mode: Gemini Vision AI only (intelligent but requires quota)
            var logger = sp.GetRequiredService<ILogger<VisionAnalysisService>>();
            logger.LogInformation("Vision mode: Cloud (Gemini Vision AI only)");
            return cloudVision;
        });

        return services;
    }
    
    /// <summary>
    /// NEXT-7: Auto-detect Tesseract installation in common locations.
    /// Returns null if not found.
    /// </summary>
    private static string? TryFindTesseractPath()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tesseract-OCR", "tesseract.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Tesseract-OCR", "tesseract.exe"),
            Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "", "Programs", "Tesseract-OCR", "tesseract.exe"),
            @"C:\Program Files\Tesseract-OCR\tesseract.exe",
            @"C:\Program Files (x86)\Tesseract-OCR\tesseract.exe",
        };
        
        return candidates.FirstOrDefault(System.IO.File.Exists);
    }
}
