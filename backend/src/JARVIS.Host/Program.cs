using System.Windows;
using System.Linq;
using System.Security.Cryptography;
using JARVIS.AIGateway;
using JARVIS.BrowserBridge;
using JARVIS.CapabilityPlatform;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.ContextService;
using JARVIS.Infrastructure.Configuration;
using JARVIS.Infrastructure.Database;
using JARVIS.Infrastructure.EventBus;
using JARVIS.Infrastructure.Logging;
using JARVIS.Infrastructure.Secrets;
using JARVIS.Infrastructure.Updates;
using JARVIS.InteractionAndSession;
using JARVIS.MemoryAndKnowledge;
using JARVIS.OrchestrationKernel;
using JARVIS.PolicyAndTrust;
using JARVIS.PluginPlatform;
using JARVIS.Scheduling;
using JARVIS.Understanding;
using JARVIS.VoiceRuntime;
using JARVIS.WorkflowRuntime;
using IWorkflowRecipeStore = JARVIS.Contracts.Interfaces.IWorkflowRecipeStore;
using IWorkflowExecutor    = JARVIS.Contracts.Interfaces.IWorkflowExecutor;
using IWorkflowTriggerRecognizer = JARVIS.Contracts.Interfaces.IWorkflowTriggerRecognizer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using JarvisApp = JARVIS.Shell.App;

namespace JARVIS.Host;

/// <summary>
/// JARVIS Trusted Host — the single composition root.
/// ADR-012: ONE place that wires adapters to ports. No service locator anywhere else.
///
/// Startup sequence (canonical spec §8 lifecycle):
///   1. Build configuration (layered: defaults → appsettings.json → env vars)
///   2. Resolve data/log/vault directories
///   3. Build DI container
///   4. Initialize database (integrity check + migrations)
///   5. Register capability handlers
///   6. Start WPF shell on STA thread
/// </summary>
internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // DIAGNOSTIC: Write to fallback file so we can see what's happening
        var setupOnly = args.Contains("--setup", StringComparer.OrdinalIgnoreCase);
        if (args.Contains("--console", StringComparer.OrdinalIgnoreCase))
            ConsoleWindow.UseCallerOrOpen();

        // Before anything is written: a second copy must not touch the running one's files.
        using var running = setupOnly ? null : SingleInstance.TryAcquire();
        if (running is null && !setupOnly)
        {
            MessageBox.Show("JARVIS is already running.\n\nPress Win+J or use its icon near the clock to open it.",
                "JARVIS", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string? diagFile = null;
        try
        {
            var defaults = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false).Build();
            var trusted = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.Deployment.json", optional: true, reloadOnChange: false)
                .AddEnvironmentVariables("JARVIS_").Build();
            var startup = new ConfigurationBuilder().AddConfiguration(defaults).AddConfiguration(trusted).Build();
            var testToken = Environment.GetEnvironmentVariable("JARVIS_TEST_HTTP_TOKEN");
            string? testingProfile = null;
            if (args.Contains("--testing", StringComparer.OrdinalIgnoreCase))
            {
                if (!JARVIS.Host.TestingApi.CanEnable(startup, args, testToken))
                {
                    Console.Error.WriteLine("Testing mode requires a development build, Testing:HttpApiEnabled and a development token.");
                    Environment.ExitCode = 1;
                    return;
                }
                testingProfile = Directory.CreateTempSubdirectory("JARVIS-Testing-").FullName;
            }

            var profile = new JARVIS.Host.HostConfiguration(defaults, trusted, testingProfile);
            diagFile = Path.Combine(profile.LogDirectory, "diagnostic.txt");
            Directory.CreateDirectory(profile.LogDirectory);
            File.WriteAllText(diagFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] JARVIS Main() started\n");
            
            Console.WriteLine("=========================================");
            Console.WriteLine("JARVIS Trusted Host - Starting...");
            Console.WriteLine("=========================================");
            Console.WriteLine();
            
            File.AppendAllText(diagFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] About to call RunJarvis()\n");
            RunJarvis(args, profile, diagFile, testingProfile, testToken);
            File.AppendAllText(diagFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] RunJarvis() returned normally\n");
        }
        catch (Exception ex)
        {
            try
            {
                if (diagFile is not null)
                    File.AppendAllText(diagFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Startup failed ({ex.GetType().Name}).\n");
            }
            catch { /* ignore diagnostic write errors */ }
            
            Console.WriteLine($"JARVIS startup failed ({ex.GetType().Name}).");
            MessageBox.Show($"JARVIS had to close because of an error ({ex.GetType().Name}).\n\nDetails: {diagFile}",
                "JARVIS", MessageBoxButton.OK, MessageBoxImage.Error);
            Environment.Exit(1);
        }
    }

    private static void RunJarvis(string[] args, JARVIS.Host.HostConfiguration profile, string diagFile,
        string? testingProfile, string? testToken)
    {
        var testingApiEnabled = testingProfile is not null;
        var cleanShutdownMarkerPath = Path.Combine(profile.DataDirectory, ".shutdown-clean");

        void LogDiag(string message)
        {
            try
            {
                File.AppendAllText(diagFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\n");
                Console.WriteLine($"[DIAG] {message}");
            }
            catch { /* ignore */ }
        }
        
        LogDiag("RunJarvis() started");
        foreach (var warning in profile.Warnings) LogDiag(warning);
        
        // ── EXEC-008: Crash recovery — Detect unclean shutdown (ADR-019) ──────
        // Check for clean-shutdown marker BEFORE any failures can occur.
        // Marker absence + database existence = unclean prior shutdown (crash).
        bool hadCleanShutdownMarker = File.Exists(cleanShutdownMarkerPath);
        
        LogDiag($"Clean shutdown marker: {hadCleanShutdownMarker}");
        
        // Delete marker immediately so any crash during THIS session is detected next time.
        // Do this early, before database init or any other failure points.
        try
        {
            // Entering keys only is not a session: the marker must survive it.
            if (hadCleanShutdownMarker && !args.Contains("--setup", StringComparer.OrdinalIgnoreCase))
                File.Delete(cleanShutdownMarkerPath);
        }
        catch
        {
            // Non-critical — worst case is false-positive crash detection next startup
        }

        if (!args.Contains("--setup", StringComparer.OrdinalIgnoreCase)
            && !PrivacyNotice.SkippedForTesting(args, testingProfile, profile.DataDirectory)
            && !PrivacyNotice.Accepted(profile.DataDirectory))
        {
            LogDiag("Privacy notice not accepted, exiting");
            return;
        }

        var configuration = profile.Effective;
        var browserBridgeEnabled = BrowserBridgeSettings.IsEnabled(configuration);
        var dataDir = profile.DataDirectory;
        var logDir = profile.LogDirectory;
        var vaultDir = profile.VaultDirectory;
        var dbPath = Path.Combine(dataDir, "jarvis.db");

        LogDiag($"Browser Bridge: {(browserBridgeEnabled ? "enabled" : "disabled")}");
        LogDiag($"Data dir: {dataDir}");
        LogDiag($"Log dir: {logDir}");
        
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(logDir);
        WindowsSecretsAdapter.EnsurePrivateVault(vaultDir);

        // ── Step 3: Build DI container ────────────────────────────────────────
        LogDiag("Step 3: Building DI container");
        var services = new ServiceCollection();

        // --- Microsoft.Extensions.Logging (Diagnostics sink) ---
        services.AddLogging(lb =>
        {
            lb.AddConsole();
            // Also to %APPDATA%\JARVIS\logs\jarvis-YYYYMMDD.log: START_JARVIS runs the host hidden,
            // so console output alone was lost.
            lb.AddProvider(new JARVIS.Host.FileLoggerProvider(logDir));
            lb.SetMinimumLevel(LogLevel.Debug);
            lb.AddConfiguration(configuration.GetSection("Logging"));
        });

        // --- Configuration snapshot (IFC-IP-02) ---
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IConfigurationSnapshot>(
            _ => new JarvisConfigurationSnapshot(configuration));
        services.AddSingleton<IConfigurationMutation>(sp =>
            new UserConfigOverlay(
                Path.Combine(dataDir, JARVIS.Host.HostConfiguration.FileName),
                profile.UserValues, profile.TrustedOverrides,
                sp.GetRequiredService<IEventBus>(),
                sp.GetRequiredService<ILogger<UserConfigOverlay>>()));

        // --- Database (ADR-024) ---
        services.AddSingleton<JarvisDatabase>(sp =>
            new JarvisDatabase(dbPath, sp.GetRequiredService<ILogger<JarvisDatabase>>()));

        // --- Audit sink (SQLite-backed, queued) ---
        services.AddSingleton<IAuditSink>(sp =>
            new SqliteAuditRepository(
                sp.GetRequiredService<JarvisDatabase>(),
                Path.Combine(dataDir, "audit-recovery.jsonl"),
                sp.GetRequiredService<ILogger<SqliteAuditRepository>>()));

        // --- User activity sink (in-memory, GUI-visible) ---
        services.AddSingleton<IUserActivitySink>(sp =>
            new InMemoryUserActivitySink(sp.GetRequiredService<IEventBus>()));

        // --- Three-sink logger (IFC-IP, ADR-034) ---
        services.AddSingleton<IJarvisLogger>(sp =>
            new ThreeSinkLogger(
                sp.GetRequiredService<ILogger<ThreeSinkLogger>>(),
                sp.GetRequiredService<IUserActivitySink>(),
                sp.GetRequiredService<IAuditSink>()));

        // --- Event bus (ADR-009, IEventBus) ---
        services.AddSingleton<IEventBus>(sp =>
            new InProcessEventBus(sp.GetRequiredService<ILogger<InProcessEventBus>>()));

        // --- Secrets adapter (IFC-IP-01, DPAPI) ---
        services.AddSingleton<ISecretsAdapter>(sp =>
        {
            var adapter = new WindowsSecretsAdapter(
                vaultDir,
                sp.GetRequiredService<IJarvisLogger>(),
                sp.GetRequiredService<ILogger<WindowsSecretsAdapter>>());

            // Grant AIGateway read access to provider API keys
            adapter.AuthorizeReader("AI:GroqApiKey",       ModuleIdentity.AIGateway);
            adapter.AuthorizeReader("AI:GeminiApiKey",     ModuleIdentity.AIGateway);
            adapter.AuthorizeReader("AI:OpenRouterApiKey", ModuleIdentity.AIGateway);
            return adapter;
        });

        // --- Policy and Trust (IFC-PT-01/02, ADR-014) ---
        // Signing key: load from vault or generate + store on first run
        var signingKey = LoadOrCreateSigningKey(vaultDir);
        services.AddPolicyAndTrust(signingKey);

        // --- ITokenValidator bridge (composition root adapter, ADR-012) ---
        // Bridges CapabilityPlatform ↔ PolicyAndTrust without a direct assembly dependency
        services.AddSingleton<ITokenValidator>(sp =>
            new TokenValidatorBridge(sp.GetRequiredService<ITokenIssuer>()));

        // --- Capability Platform (IFC-CP-01/02/03/04, ADR-013) ---
        services.AddCapabilityPlatform();

        // --- AI Gateway (IFC-AG-01/02/03) --- Phase 0 stub ---
        services.AddAIGateway();
        services.AddVisionServices(); // Local vision (Tesseract+Ollama) or Cloud (Gemini)

        // --- Context Service (IFC-CS-01) --- Phase 0 stub ---
        services.AddContextService();

        // --- Memory and Knowledge (IFC-MK-01/02/03, ADR-024/025/027) ---
        services.AddMemoryAndKnowledge();

        // --- Scheduling (IFC-SC-01, ADR-029) ---
        services.AddScheduling();

        // --- Phase 2: Workflow / Plugin / Voice / Network ---
        services.AddWorkflowRuntime();
        services.AddPluginPlatform(configuration["Plugins:TrustedSignerThumbprint"]);
        
        // --- Phase 4: Voice Pipeline (ADR-031, ADR-033) ---
        var voiceSettingsStore = new VoiceSettingsStore(Path.Combine(dataDir, "voice-settings.json"));
        VoiceSettings voiceSettings;
        try
        {
            voiceSettings = voiceSettingsStore.Load();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            LogDiag($"Unable to read voice settings. Using defaults. {ex.Message}");
            voiceSettings = new VoiceSettings();
        }
        services.AddSingleton(voiceSettingsStore);
        services.AddSingleton(voiceSettings);
        // Not saved: Google is used again as soon as Python and its packages are there.
        var recognizeOffline = voiceSettings.UsePythonWorkers || !GoogleSpeechHelper.IsInstalled();
        LogDiag($"Speech recognition: {(recognizeOffline ? "offline (Vosk)" : "Google")}");
        services.AddVoiceRuntime(new VoiceRuntimeConfiguration
        {
            UsePythonWorkers = recognizeOffline,
            VoskModelPath = string.IsNullOrWhiteSpace(voiceSettings.VoskModelPath)
                ? InstallPaths.Find("models", "vosk", "vosk-model-small-en-us-0.15") : voiceSettings.VoskModelPath
        });

        // --- Phase 3: Browser Extension Bridge (IFC-BB-01, port 8765) ---
        if (browserBridgeEnabled)
            services.AddBrowserBridge();
        services.AddSingleton<ICapabilityAvailability>(
            _ => new JARVIS.CapabilityPlatform.Browser.BrowserBridgeCapabilityAvailability(browserBridgeEnabled));

        // --- Phase 4 F3: User Workflow Recipes (IFC-WF-UserWorkflows) ---
        services.AddSingleton<JARVIS.WorkflowRuntime.UserWorkflows.WorkflowRecipeStore>();
        services.AddSingleton<IWorkflowRecipeStore>(sp =>
            sp.GetRequiredService<JARVIS.WorkflowRuntime.UserWorkflows.WorkflowRecipeStore>());
        services.AddSingleton<IWorkflowExecutor>(sp =>
            new JARVIS.WorkflowRuntime.UserWorkflows.WorkflowExecutor(
                sp.GetRequiredService<IInvokeCapability>(),
                sp.GetRequiredService<IAuthorizeExecution>(),
                sp.GetRequiredService<IEventBus>(),
                sp.GetRequiredService<ILogger<JARVIS.WorkflowRuntime.UserWorkflows.WorkflowExecutor>>()));
        services.AddSingleton<IWorkflowTriggerRecognizer>(sp =>
            new JARVIS.WorkflowRuntime.UserWorkflows.WorkflowTriggerRecognizer(
                sp.GetRequiredService<IWorkflowRecipeStore>(),
                sp.GetRequiredService<ILogger<JARVIS.WorkflowRuntime.UserWorkflows.WorkflowTriggerRecognizer>>()));
        
        // --- Phase 4 F4: Multi-Modal Vision Services ---        // NOTE: IVisionAnalysis now registered by AddVisionServices() above (supports Local/Cloud modes)        // services.AddSingleton<IVisionAnalysis>(sp =>        //     new JARVIS.AIGateway.VisionAnalysisService(        //         sp.GetRequiredService<IGenerate>(),        //         sp.GetRequiredService<ILogger<JARVIS.AIGateway.VisionAnalysisService>>()));
        services.AddSingleton<IImageSearch>(sp =>
            new JARVIS.AIGateway.ImageSearchService(
                sp.GetRequiredService<IVisionAnalysis>(),
                sp.GetRequiredService<ILogger<JARVIS.AIGateway.ImageSearchService>>()));

        // --- Phase 4 F5: Dashboard Analytics Services ---
        // RISK-002 fix: inject JarvisDatabase directly so all analytics operations
        // route through ExecuteWriteAsync and participate in the existing write lock.
        // The raw IDbConnection singleton has been removed.
        services.AddSingleton<IDashboardAnalytics>(sp =>
            new JARVIS.Infrastructure.Analytics.DashboardAnalyticsService(
                sp.GetRequiredService<JarvisDatabase>(),
                sp.GetRequiredService<ILogger<JARVIS.Infrastructure.Analytics.DashboardAnalyticsService>>()));
        services.AddHostedService<JARVIS.Infrastructure.Analytics.SystemHealthMonitor>();
        
        // --- STT Service Lifecycle (EXEC-004 Phase 3, ADR-004 isolated worker) ---
        services.AddSingleton<JARVIS.VoiceRuntime.SttServiceLifecycleManager>();
        
        services.AddSingleton<JARVIS.Infrastructure.Network.NetworkHealthMonitor>();

        // --- Authenticode verifier for plugin and update security ---
        services.AddSingleton<IAuthenticodeVerifier, JARVIS.Infrastructure.Updates.WindowsAuthenticodeVerifier>();

        // --- Phase 2: updater (IFC-IP-03, ADR-036) — local staging only ---
        services.AddSingleton<IUpdateStaging>(sp =>
            new JARVIS.Infrastructure.Updates.FileSystemUpdateStaging(
                Path.Combine(dataDir, "updates"),
                sp.GetRequiredService<IEventBus>(),
                sp.GetRequiredService<ILogger<JARVIS.Infrastructure.Updates.FileSystemUpdateStaging>>(),
                sp.GetRequiredService<IAuthenticodeVerifier>()));

        // --- Understanding (IFC-UN-01/02) ---
        services.AddUnderstanding();

        // --- Orchestration Kernel (IFC-OK-01/02) ---
        services.AddOrchestrationKernel();

        // --- Interaction and Session (IFC-IS-01/02/03) ---
        services.AddInteractionAndSession();

        // --- Phase 4 Feature 2: Smart Notification System ---
        services.AddSingleton<INotificationRuleStore>(sp =>
            new JARVIS.InteractionAndSession.Notifications.NotificationRuleStore(
                sp.GetRequiredService<JarvisDatabase>(),
                sp.GetRequiredService<ILogger<JARVIS.InteractionAndSession.Notifications.NotificationRuleStore>>()));
        services.AddSingleton<INotificationHistoryStore>(sp =>
            new JARVIS.InteractionAndSession.Notifications.NotificationHistoryStore(
                sp.GetRequiredService<JarvisDatabase>(),
                sp.GetRequiredService<ILogger<JARVIS.InteractionAndSession.Notifications.NotificationHistoryStore>>()));
        services.AddSingleton<IDoNotDisturbService>(sp =>
            new JARVIS.InteractionAndSession.Notifications.DoNotDisturbService(
                sp.GetRequiredService<JarvisDatabase>(),
                sp.GetRequiredService<ILogger<JARVIS.InteractionAndSession.Notifications.DoNotDisturbService>>()));
        services.AddSingleton<JARVIS.InteractionAndSession.Notifications.NotificationDispatcher>(sp =>
            new JARVIS.InteractionAndSession.Notifications.NotificationDispatcher(
                sp.GetRequiredService<INotificationRuleStore>(),
                sp.GetRequiredService<INotificationHistoryStore>(),
                sp.GetRequiredService<IDoNotDisturbService>(),
                sp.GetRequiredService<IEventBus>(),
                sp.GetRequiredService<IJarvisLogger>(),
                sp.GetRequiredService<ILogger<JARVIS.InteractionAndSession.Notifications.NotificationDispatcher>>(),
                sp.GetService<ITextToSpeech>(),
                reminderDelivery: sp.GetRequiredService<JARVIS.InteractionAndSession.ScheduleTriggeredSubscriber>()));
        services.AddSingleton<INotificationDispatcher>(sp =>
            sp.GetRequiredService<JARVIS.InteractionAndSession.Notifications.NotificationDispatcher>());
        services.AddSingleton<JARVIS.InteractionAndSession.Notifications.SystemConditionMonitor>();

        // --- Orb ViewModel (depends on IS interfaces) ---
        services.AddSingleton<JARVIS.Shell.ViewModels.OrbViewModel>(sp => new JARVIS.Shell.ViewModels.OrbViewModel(
            sp.GetRequiredService<ITurnLifecycle>(),
            sp.GetRequiredService<ITurnCancellation>(),
            sp.GetRequiredService<ISessionManager>(),
            sp.GetRequiredService<ITextToSpeech>(),
            sp.GetService<IProviderHealth>(),   // MED-7: Provider health for UI display
            sp.GetService<IScheduleManagement>())); // Reminder display

        // OrbViewModel implements IShellStatusSink (IFC-PS-01) — forward the registration
        services.AddSingleton<IShellStatusSink>(sp =>
            sp.GetRequiredService<JARVIS.Shell.ViewModels.OrbViewModel>());

        // --- Voice Settings ViewModel (Phase 4 Step 5) ---
        services.AddTransient<JARVIS.Shell.ViewModels.VoiceSettingsViewModel>();

        // --- Plugin Manager ViewModel (Phase 2) ---
        services.AddTransient<JARVIS.Shell.ViewModels.PluginManagerViewModel>();

        // --- Memory Manager ViewModel (Phase 6 Part 3) ---
        services.AddTransient<JARVIS.Shell.ViewModels.MemoryManagerViewModel>();
        services.AddTransient<JARVIS.Shell.ViewModels.PermissionsViewModel>();

        // --- Permission prompt surface (IFC-PS-02) ---
        services.AddSingleton<IPermissionPromptSurface, JARVIS.Shell.Services.PermissionPromptSurface>();

        // --- Shell event coordinator ---
        services.AddSingleton<JARVIS.Shell.Services.ShellEventCoordinator>();

        // --- Schedule event subscriber (EVT-12 → turn execution bridge) ---
        services.AddSingleton<JARVIS.InteractionAndSession.ScheduleTriggeredSubscriber>();

        if (testingApiEnabled)
        {
            services.AddSingleton<IHostedService>(sp => new JARVIS.Host.TestingApi(
                sp.GetRequiredService<ITurnLifecycle>(), sp.GetRequiredService<ISessionManager>(),
                sp.GetRequiredService<ILogger<JARVIS.Host.TestingApi>>(), configuration, testToken!));
        }

        // --- Network health monitor ---
        services.AddSingleton<JARVIS.Infrastructure.Network.NetworkHealthMonitor>();

        // --- Permanent fix: Audio volume initialization ---
        services.AddSingleton<AudioSessionInitializer>();

        var serviceProvider = services.BuildServiceProvider();

        // ── Step 4: Initialize database ───────────────────────────────────────
        var db = serviceProvider.GetRequiredService<JarvisDatabase>();
        bool databaseIntegrityPassed;
        try
        {
            databaseIntegrityPassed = db.InitializeAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (JarvisDatabase.IsDamaged(ex) && DatabaseBackups.Latest(dbPath) is { } backup)
        {
            LogDiag($"Database is damaged: {ex.Message}");
            if (MessageBox.Show(
                    $"JARVIS's saved data (memories and reminders) is damaged and can't be opened.\n\n" +
                    $"Restore the backup from {backup.TakenAt:f}? Anything saved after that is lost. The damaged file is kept.",
                    "JARVIS", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            db.Close();
            DatabaseBackups.Restore(dbPath, backup);
            databaseIntegrityPassed = db.InitializeAsync().GetAwaiter().GetResult();
        }

        var keySetup = new ApiKeySetup(serviceProvider.GetRequiredService<ISecretsAdapter>(),
            serviceProvider.GetRequiredService<ICheckApiKey>());
        // ── --setup flag OR first-run key check ───────────────────────────────
        // Run in a console window so the user can type their keys.
        // After setup completes, continue with normal startup.
        LogDiag("Checking for --setup flag or missing API keys");
        bool setupFlag = args.Contains("--setup", StringComparer.OrdinalIgnoreCase);
        if (!testingApiEnabled && (setupFlag || !keySetup.HasAnyKey()))
        {
            LogDiag("Entering setup mode");
            ConsoleWindow.Open();
            Console.Title = "JARVIS Setup";

            if (!setupFlag)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine();
                Console.WriteLine("  No API keys found. Let's set them up.");
                Console.WriteLine("  (Run JARVIS.Host.exe --setup anytime to change keys)");
                Console.ResetColor();
            }

            keySetup.RunInteractive();

            if (setupFlag)
            {
                keySetup.ShowStatus();
                Console.WriteLine("  Press any key to close...");
                Console.ReadKey(true);
                ConsoleWindow.Close();
                LogDiag("Setup complete, exiting");
                return;  // --setup only — don't launch the orb
            }

            ConsoleWindow.Close();
        }

        // ── Step 4b: Load persisted schedules after DB is ready ───────────────
        var scheduleStore = serviceProvider.GetRequiredService<JARVIS.Scheduling.ScheduleStore>();

        // ── Step 4c: Seed built-in workflow recipes (Phase 4 F3) ──────────────
        var recipeStore = serviceProvider.GetRequiredService<IWorkflowRecipeStore>();
        JARVIS.WorkflowRuntime.UserWorkflows.BuiltInRecipes.SeedAsync(recipeStore).GetAwaiter().GetResult();

        // ── EXEC-008: Crash recovery detection and EVT-20 publication (ADR-019) ─
        // If marker was absent and database exists, we had an unclean shutdown.
        // First-run detection: if database didn't exist, this isn't a crash.
        bool isDatabaseNewlyCreated = !File.Exists(dbPath) || new FileInfo(dbPath).Length == 0;
        bool wasUncleanShutdown = !hadCleanShutdownMarker && !isDatabaseNewlyCreated;
        
        // ── Permanent fix: Initialize Windows audio volume ────────────────────
        try
        {
            var audioInit = serviceProvider.GetRequiredService<AudioSessionInitializer>();
            if (!testingApiEnabled) audioInit.InitializeOnStartup();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Warning: Audio initialization failed: {ex.Message}");
        }
        
        if (wasUncleanShutdown)
        {
            var eventBus = serviceProvider.GetRequiredService<IEventBus>();
            var crashLogger = serviceProvider.GetRequiredService<ILogger<JarvisApp>>();
            
            var recoveryEvent = new CrashRecoveryCompleted
            {
                CorrelationId = CorrelationId.New(),
                RecoveryActionsTaken = new[]
                {
                    "Database integrity check (WAL validation)",
                    "Schedule persistence reload"
                },
                ReconciledTurnCount = 0,     // Turns not persisted (ephemeral)
                IncompleteTurnCount = 0,     // Turns not persisted (ephemeral)
                DatabaseIntegrityPassed = databaseIntegrityPassed
            };
            
            eventBus.Publish(recoveryEvent);
            crashLogger.LogWarning(
                "Unclean shutdown detected. Crash recovery completed successfully. " +
                "Database integrity: {IntegrityStatus}. Turns/workflows were ephemeral (not persisted).",
                databaseIntegrityPassed ? "PASSED" : "FAILED");
        }

        // ── Step 5: Register capability handlers ──────────────────────────────
        // Handlers for the 5 Phase 0 capabilities are registered here.
        // Each handler is resolved from DI — Task 10 adds them.
        RegisterCapabilityHandlers(serviceProvider, logDir);

        // ── Step 5b: Activate Shell event subscribers (ADR-009 reactive layer) ──
        serviceProvider.GetRequiredService<JARVIS.Shell.Services.ShellEventCoordinator>().Start();
        serviceProvider.GetRequiredService<JARVIS.InteractionAndSession.ScheduleTriggeredSubscriber>().Start();
        serviceProvider.GetRequiredService<JARVIS.Infrastructure.Network.NetworkHealthMonitor>().Start();

        // ── Step 5c: Python STT worker starts lazily on the first online transcription ──
        // (EXEC-004 Phase 3, ADR-004 isolated worker). Typed-only and offline sessions need no worker.

        // ── Step 5d: Start HTTP Testing API (BUG-001 fix) ── RISK-001 guarded
        // RISK-001 fix: only start TestingApi when explicitly enabled in configuration.
        // testingApiEnabled was set above during DI registration.
        if (testingApiEnabled)
        {
            var hostLoggerTestApi = serviceProvider.GetRequiredService<ILogger<JarvisApp>>();
            hostLoggerTestApi.LogInformation("[Startup] Starting TestingApi...");
            var testingApi = serviceProvider.GetServices<IHostedService>()
                .OfType<JARVIS.Host.TestingApi>()
                .FirstOrDefault();
            if (testingApi != null)
            {
                testingApi.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
                hostLoggerTestApi.LogInformation("[Startup] TestingApi initialization completed (check TestingApi logs for status)");
            }
            else
            {
                hostLoggerTestApi.LogWarning("[Startup] TestingApi not found in registered services");
            }
        }

        // ── Step 5e: Start Browser Extension Bridge (Phase 3) ──────────────────
        var browserBridge = browserBridgeEnabled && !testingApiEnabled
            ? serviceProvider.GetService<JARVIS.BrowserBridge.BrowserBridgeServer>()
            : null;
        if (!browserBridgeEnabled)
            LogDiag("Browser Extension Bridge not started: BrowserBridge:Enabled is false");
        else if (browserBridge != null)
        {
            var bridgeLogger = serviceProvider.GetRequiredService<ILogger<JarvisApp>>();
            try
            {
                browserBridge.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
                bridgeLogger.LogInformation("Browser Extension Bridge started on port {Port}", browserBridge.Port);
            }
            catch (System.Net.HttpListenerException ex)
            {
                bridgeLogger.LogWarning(ex, "Browser Extension Bridge could not listen on port {Port}", browserBridge.Port);
            }
        }

        // ── Step 5f: Start Smart Notification System (Phase 4 Feature 2) ───────
        var ruleStore = serviceProvider.GetRequiredService<INotificationRuleStore>()
            as JARVIS.InteractionAndSession.Notifications.NotificationRuleStore;
        if (ruleStore != null)
            ruleStore.SeedDefaultsAsync().GetAwaiter().GetResult();

        var notificationDispatcher =
            serviceProvider.GetRequiredService<JARVIS.InteractionAndSession.Notifications.NotificationDispatcher>();
        notificationDispatcher.Start();

        var conditionMonitor =
            serviceProvider.GetRequiredService<JARVIS.InteractionAndSession.Notifications.SystemConditionMonitor>();
        conditionMonitor.Start();

        var hostLogger2 = serviceProvider.GetRequiredService<ILogger<JarvisApp>>();
        hostLogger2.LogInformation("Smart Notification System started");

        // ── Step 5g: Start Memory Enrichment Service (Phase 7) ─────────────────
        var memoryEnrichment = serviceProvider.GetRequiredService<JARVIS.MemoryAndKnowledge.MemoryEnrichmentService>();
        memoryEnrichment.Start();
        hostLogger2.LogInformation("Memory enrichment service started (graph enrichment + conversation threading)");

        // ── Step 5h: Start Background Services (NEXT-1 fix) ────────────────────
        // SystemHealthMonitor and MemoryConsolidationHostedService are registered via AddHostedService<>
        // but the app doesn't use Generic Host, so we must start them manually.
        hostLogger2.LogInformation("[Startup] Starting background services...");
        
        var systemHealthMonitor = serviceProvider.GetServices<IHostedService>()
            .OfType<JARVIS.Infrastructure.Analytics.SystemHealthMonitor>()
            .FirstOrDefault();
        if (systemHealthMonitor != null)
        {
            try
            {
                systemHealthMonitor.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
                hostLogger2.LogInformation("[Startup] ✅ System Health Monitor started (captures health snapshots every 5 minutes)");
            }
            catch (Exception ex)
            {
                hostLogger2.LogError(ex, "[Startup] ❌ Failed to start System Health Monitor");
            }
        }
        else
        {
            hostLogger2.LogWarning("[Startup] System Health Monitor not found in registered services");
        }

        var memoryConsolidation = serviceProvider.GetServices<IHostedService>()
            .OfType<JARVIS.MemoryAndKnowledge.MemoryConsolidationHostedService>()
            .FirstOrDefault();
        if (memoryConsolidation != null)
        {
            try
            {
                memoryConsolidation.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
                hostLogger2.LogInformation("[Startup] ✅ Memory Consolidation Service started (runs nightly at 2:00 AM)");
            }
            catch (Exception ex)
            {
                hostLogger2.LogError(ex, "[Startup] ❌ Failed to start Memory Consolidation Service");
            }
        }
        else
        {
            hostLogger2.LogWarning("[Startup] Memory Consolidation Service not found in registered services");
        }

        // ── Step 6: Start WPF shell on the current STA thread ─────────────────
        LogDiag("Step 6: About to create WPF application");
        var logger = serviceProvider.GetRequiredService<ILogger<JarvisApp>>();
        logger.LogInformation("JARVIS Host starting — launching Shell...");

        LogDiag("Creating JarvisApp instance");
        var app = new JarvisApp();
        
        LogDiag("Setting ServiceProvider on app");
        app.SetServiceProvider(serviceProvider);
        
        // Catch-up events can be published immediately after load. Wait until the shell,
        // tray and all notification subscribers are ready to receive them.
        app.Dispatcher.InvokeAsync(async () =>
        {
            try { await scheduleStore.InitializeAsync(); }
            catch (Exception ex) { logger.LogError(ex, "Could not load persisted schedules."); }
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

        LogDiag("Calling app.Run() - WPF message loop starting");
        app.Run();
        
        LogDiag("app.Run() returned - application has shut down");

        // ── Shutdown: Stop Python STT service ─────────────────────────────────
        if (serviceProvider.GetService<JARVIS.VoiceRuntime.SttServiceLifecycleManager>() is { } sttLifecycle)
            sttLifecycle.Dispose();

        // ── Shutdown: Smart Notification System ───────────────────────────────
        if (serviceProvider.GetService<JARVIS.InteractionAndSession.Notifications.NotificationDispatcher>()
                is IDisposable dispatcherDisposable)
            dispatcherDisposable.Dispose();
        if (serviceProvider.GetService<JARVIS.InteractionAndSession.Notifications.SystemConditionMonitor>()
                is IDisposable monitorDisposable)
            monitorDisposable.Dispose();

        // ── Shutdown: Background Services (NEXT-1 cleanup) ────────────────────
        var hostedServices = serviceProvider.GetServices<IHostedService>();
        foreach (var service in hostedServices)
        {
            try
            {
                service.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error stopping hosted service {service.GetType().Name}: {ex.Message}");
            }
        }

        // ── Shutdown: flush sinks ─────────────────────────────────────────────
        // The service provider owns and disposes the audit sink.
        if (serviceProvider is IDisposable spDisposable)
            spDisposable.Dispose();

        // ── EXEC-008: Write clean-shutdown marker (ADR-019) ───────────────────
        // If we reach here, shutdown was clean. Write marker for next startup.
        try
        {
            File.WriteAllText(cleanShutdownMarkerPath, DateTimeOffset.UtcNow.ToString("O"));
        }
        catch
        {
            // Non-critical — worst case is false-positive crash detection next startup
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static void RegisterCapabilityHandlers(IServiceProvider sp, string logDir)
    {
        var resolver = sp.GetRequiredService<CapabilityHandlerResolver>();
        var registry = sp.GetRequiredService<ICapabilityRegistry>();

        // ── CAP-SYS-001: SetSystemVolume ──────────────────────────────────────
        var volumeHandler = new JARVIS.CapabilityPlatform.Handlers.SetSystemVolumeHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.SetSystemVolumeHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.SetSystemVolumeHandler.Metadata);
        resolver.Register(CapabilityId.SetSystemVolume, volumeHandler);

        // ── CAP-SYS-002: SetDisplayBrightness ─────────────────────────────────
        var brightnessHandler = new JARVIS.CapabilityPlatform.Handlers.SetDisplayBrightnessHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.SetDisplayBrightnessHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.SetDisplayBrightnessHandler.Metadata);
        resolver.Register(CapabilityId.SetDisplayBrightness, brightnessHandler);

        // ── CAP-FILE-001: SearchFiles ─────────────────────────────────────────
        var searchHandler = new JARVIS.CapabilityPlatform.Handlers.SearchFilesHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.SearchFilesHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.SearchFilesHandler.Metadata);
        resolver.Register(CapabilityId.SearchFiles, searchHandler);

        // ── CAP-WIN-001: FocusWindow ──────────────────────────────────────────
        var focusHandler = new JARVIS.CapabilityPlatform.Handlers.FocusWindowHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.FocusWindowHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.FocusWindowHandler.Metadata);
        resolver.Register(CapabilityId.FocusWindow, focusHandler);

        // ── CAP-PROC-001: LaunchApplication ──────────────────────────────────
        var launchHandler = new JARVIS.CapabilityPlatform.Handlers.LaunchApplicationHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.LaunchApplicationHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.LaunchApplicationHandler.Metadata);
        resolver.Register(CapabilityId.LaunchApplication, launchHandler);

        // ── CAP-SYS-003: SetPowerState ────────────────────────────────────────
        var powerHandler = new JARVIS.CapabilityPlatform.Handlers.SetPowerStateHandler(
            sp.GetRequiredService<IAuditSink>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.SetPowerStateHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.SetPowerStateHandler.Metadata);
        resolver.Register(CapabilityId.SetPowerState, powerHandler);

        // ── CAP-PROC-002: TerminateProcess ────────────────────────────────────
        var terminateHandler = new JARVIS.CapabilityPlatform.Handlers.TerminateProcessHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.TerminateProcessHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.TerminateProcessHandler.Metadata);
        resolver.Register(CapabilityId.TerminateProcess, terminateHandler);

        // ── CAP-WIN-003: ListOpenWindows ──────────────────────────────────────
        var listWindowsHandler = new JARVIS.CapabilityPlatform.Handlers.ListOpenWindowsHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ListOpenWindowsHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.ListOpenWindowsHandler.Metadata);
        resolver.Register(CapabilityId.ListOpenWindows, listWindowsHandler);

        // ── CAP-WIN-004: MinimizeWindow ───────────────────────────────────────
        var minimizeHandler = new JARVIS.CapabilityPlatform.Handlers.MinimizeWindowHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.MinimizeWindowHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.MinimizeWindowHandler.Metadata);
        resolver.Register(CapabilityId.MinimizeWindow, minimizeHandler);

        // ── CAP-WIN-005: MaximizeWindow ───────────────────────────────────────
        var maximizeHandler = new JARVIS.CapabilityPlatform.Handlers.MaximizeWindowHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.MaximizeWindowHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.MaximizeWindowHandler.Metadata);
        resolver.Register(CapabilityId.MaximizeWindow, maximizeHandler);

        // ── CAP-WIN-006: RestoreWindow ────────────────────────────────────────
        var restoreHandler = new JARVIS.CapabilityPlatform.Handlers.RestoreWindowHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.RestoreWindowHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.RestoreWindowHandler.Metadata);
        resolver.Register(CapabilityId.RestoreWindow, restoreHandler);

        // ── CAP-WIN-007: CloseWindow ──────────────────────────────────────────
        var closeWindowHandler = new JARVIS.CapabilityPlatform.Handlers.CloseWindowHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.CloseWindowHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.CloseWindowHandler.Metadata);
        resolver.Register(CapabilityId.CloseWindow, closeWindowHandler);

        // ── CAP-WIN-008: ShowDesktop ──────────────────────────────────────────
        var showDesktopHandler = new JARVIS.CapabilityPlatform.Handlers.ShowDesktopHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ShowDesktopHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.ShowDesktopHandler.Metadata);
        resolver.Register(CapabilityId.ShowDesktop, showDesktopHandler);

        // ── CAP-SYS-011: TakeScreenshot ───────────────────────────────────────
        var screenshotHandler = new JARVIS.CapabilityPlatform.Handlers.TakeScreenshotHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.TakeScreenshotHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.TakeScreenshotHandler.Metadata);
        resolver.Register(CapabilityId.TakeScreenshot, screenshotHandler);

        // ── CAP-VI-001: AnalyzeScreenshot ─────────────────────────────────────
        var analyzeScreenshotHandler = new JARVIS.CapabilityPlatform.Handlers.AnalyzeScreenshotHandler(
            sp.GetRequiredService<IVisionAnalysis>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.AnalyzeScreenshotHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.AnalyzeScreenshotHandler.Metadata);
        resolver.Register(CapabilityId.AnalyzeScreenshot, analyzeScreenshotHandler);

        // ── CAP-VI-002: FindSimilarImages ─────────────────────────────────────
        var findSimilarImagesHandler = new JARVIS.CapabilityPlatform.Handlers.FindSimilarImagesHandler(
            sp.GetRequiredService<IImageSearch>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.FindSimilarImagesHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.FindSimilarImagesHandler.Metadata);
        resolver.Register(CapabilityId.FindSimilarImages, findSimilarImagesHandler);

        // ── CAP-SCHED-001: CreateReminder ─────────────────────────────────────
        var reminderHandler = new JARVIS.CapabilityPlatform.Handlers.CreateReminderHandler(
            sp.GetRequiredService<IScheduleManagement>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.CreateReminderHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.CreateReminderHandler.Metadata);
        resolver.Register(CapabilityId.CreateReminder, reminderHandler);

        // ── CAP-DIAG-001: GetSystemHealthReport ───────────────────────────────
        var healthHandler = new JARVIS.CapabilityPlatform.Handlers.GetSystemHealthReportHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.GetSystemHealthReportHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.GetSystemHealthReportHandler.Metadata);
        resolver.Register(CapabilityId.GetSystemHealthReport, healthHandler);

        // ── CAP-DIAG-002: ExportDiagnosticLogs ────────────────────────────────
        var exportLogs = new JARVIS.CapabilityPlatform.Handlers.ExportDiagnosticLogsHandler(
            logDir,
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ExportDiagnosticLogsHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.ExportDiagnosticLogsHandler.Metadata);
        resolver.Register(CapabilityId.ExportDiagnosticLogs, exportLogs);

        // ── CAP-SCHED-002: CancelSchedule ─────────────────────────────────────
        var cancelSched = new JARVIS.CapabilityPlatform.Handlers.CancelScheduleHandler(
            sp.GetRequiredService<IScheduleManagement>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.CancelScheduleHandler>>(),
            sp.GetService<IRecentScheduleFires>());   // "done" / "stop reminding me" = the reminder that just went off
        registry.Register(JARVIS.CapabilityPlatform.Handlers.CancelScheduleHandler.Metadata);
        resolver.Register(CapabilityId.CancelSchedule, cancelSched);

        // — CAP-SCHED-003: ListReminders —
        var listRemindersHandler = new JARVIS.CapabilityPlatform.Handlers.ListRemindersHandler(
            sp.GetRequiredService<IScheduleManagement>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ListRemindersHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.ListRemindersHandler.Metadata);
        resolver.Register(CapabilityId.ListReminders, listRemindersHandler);

        // — CAP-SCHED-004: GetReminder —
        var getReminderHandler = new JARVIS.CapabilityPlatform.Handlers.GetReminderHandler(
            sp.GetRequiredService<IScheduleManagement>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.GetReminderHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.GetReminderHandler.Metadata);
        resolver.Register(CapabilityId.GetReminder, getReminderHandler);

// — CAP-SCHED-005: ModifyReminder —
        var modifyReminderHandler = new JARVIS.CapabilityPlatform.Handlers.ModifyReminderHandler(
            sp.GetRequiredService<IScheduleManagement>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ModifyReminderHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.ModifyReminderHandler.Metadata);
        resolver.Register(CapabilityId.ModifyReminder, modifyReminderHandler);

        // — CAP-SCHED-006: SnoozeReminder —
        var snoozeReminderHandler = new JARVIS.CapabilityPlatform.Handlers.SnoozeReminderHandler(
            sp.GetRequiredService<IScheduleManagement>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.SnoozeReminderHandler>>(),
            sp.GetService<IRecentScheduleFires>());   // bare "snooze" = the reminder that just went off
        registry.Register(JARVIS.CapabilityPlatform.Handlers.SnoozeReminderHandler.Metadata);
        resolver.Register(CapabilityId.SnoozeReminder, snoozeReminderHandler);


        // ??? CAP-FILE-005: CreateFolder ??????????????????????????????????????????????????????????????
        var createFolder = new JARVIS.CapabilityPlatform.Handlers.CreateFolderHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.CreateFolderHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.CreateFolderHandler.Metadata);
        resolver.Register(CapabilityId.CreateFolder, createFolder);

        // ── CAP-FILE-006: DeleteFolder ────────────────────────────────────────
        var deleteFolder = new JARVIS.CapabilityPlatform.Handlers.DeleteFolderHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.DeleteFolderHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.DeleteFolderHandler.Metadata);
        resolver.Register(CapabilityId.DeleteFolder, deleteFolder);

        // ── CAP-FILE-007: OpenFile ────────────────────────────────────────────
        var openFile = new JARVIS.CapabilityPlatform.Handlers.OpenFileHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.OpenFileHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.OpenFileHandler.Metadata);
        resolver.Register(CapabilityId.OpenFile, openFile);

        // ── CAP-FILE-008: GetFileInfo ─────────────────────────────────────────
        var getFileInfo = new JARVIS.CapabilityPlatform.Handlers.GetFileInfoHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.GetFileInfoHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.GetFileInfoHandler.Metadata);
        resolver.Register(CapabilityId.GetFileInfo, getFileInfo);

        // ── CAP-FILE-009: CreateFile ──────────────────────────────────────────
        var createFile = new JARVIS.CapabilityPlatform.Handlers.CreateFileHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.CreateFileHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.CreateFileHandler.Metadata);
        resolver.Register(CapabilityId.CreateFile, createFile);

        // ── CAP-FILE-012: VerifyContent ───────────────────────────────────────
        var verifyContent = new JARVIS.CapabilityPlatform.Handlers.VerifyContentHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.VerifyContentHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.VerifyContentHandler.Metadata);
        resolver.Register(CapabilityId.VerifyContent, verifyContent);

        // ── CAP-FILE-010: RenameFile ──────────────────────────────────────────
        var renameFile = new JARVIS.CapabilityPlatform.Handlers.RenameFileHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.RenameFileHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.RenameFileHandler.Metadata);
        resolver.Register(CapabilityId.RenameFile, renameFile);

        // ── CAP-FILE-011: CopyFile ────────────────────────────────────────────
        var copyFile = new JARVIS.CapabilityPlatform.Handlers.CopyFileHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.CopyFileHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.CopyFileHandler.Metadata);
        resolver.Register(CapabilityId.CopyFile, copyFile);

        // ── CAP-SYS-012: GetCpuInfo ───────────────────────────────────────────
        var getCpuInfo = new JARVIS.CapabilityPlatform.Handlers.GetCpuInfoHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.GetCpuInfoHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.GetCpuInfoHandler.Metadata);
        resolver.Register(CapabilityId.GetCpuInfo, getCpuInfo);

        // ── CAP-SYS-013: GetMemoryInfo ────────────────────────────────────────
        var getMemoryInfo = new JARVIS.CapabilityPlatform.Handlers.GetMemoryInfoHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.GetMemoryInfoHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.GetMemoryInfoHandler.Metadata);
        resolver.Register(CapabilityId.GetMemoryInfo, getMemoryInfo);

        // ── CAP-SYS-014: GetDiskInfo ──────────────────────────────────────────
        var getDiskInfo = new JARVIS.CapabilityPlatform.Handlers.GetDiskInfoHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.GetDiskInfoHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.GetDiskInfoHandler.Metadata);
        resolver.Register(CapabilityId.GetDiskInfo, getDiskInfo);

        // ── CAP-SYS-015: GetBatteryInfo ───────────────────────────────────────
        var getBatteryInfo = new JARVIS.CapabilityPlatform.Handlers.GetBatteryInfoHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.GetBatteryInfoHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.GetBatteryInfoHandler.Metadata);
        resolver.Register(CapabilityId.GetBatteryInfo, getBatteryInfo);

        // ── CAP-SYS-016: ListProcesses ────────────────────────────────────────
        var listProcesses = new JARVIS.CapabilityPlatform.Handlers.ListProcessesHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ListProcessesHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.ListProcessesHandler.Metadata);
        resolver.Register(CapabilityId.ListProcesses, listProcesses);

        // ── CAP-SYS-017: GetNetworkInfo ───────────────────────────────────────
        var getNetworkInfo = new JARVIS.CapabilityPlatform.Handlers.GetNetworkInfoHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.GetNetworkInfoHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.GetNetworkInfoHandler.Metadata);
        resolver.Register(CapabilityId.GetNetworkInfo, getNetworkInfo);

        // ── CAP-PROC-003: ListRunningProcesses ────────────────────────────────
        var listProc = new JARVIS.CapabilityPlatform.Handlers.ListRunningProcessesHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ListRunningProcessesHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.ListRunningProcessesHandler.Metadata);
        resolver.Register(CapabilityId.ListRunningProcesses, listProc);

        // ── CAP-MEM-001 / CAP-MEM-003 ─────────────────────────────────────────
        var recall = new JARVIS.CapabilityPlatform.Handlers.RecallMemoryHandler(
            sp.GetRequiredService<IMemoryRetrieve>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.RecallMemoryHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.RecallMemoryHandler.Metadata);
        resolver.Register(CapabilityId.RecallMemory, recall);

        var deleteMem = new JARVIS.CapabilityPlatform.Handlers.DeleteMemoryHandler(
            sp.GetRequiredService<IMemoryGovernance>(),
            sp.GetRequiredService<IMemoryRetrieve>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.DeleteMemoryHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.DeleteMemoryHandler.Metadata);
        resolver.Register(CapabilityId.DeleteMemory, deleteMem);

        // ── CAP-CFG-001: GetConfigValue ───────────────────────────────────────
        var getCfg = new JARVIS.CapabilityPlatform.Handlers.GetConfigValueHandler(
            sp.GetRequiredService<IConfigurationSnapshot>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.GetConfigValueHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.GetConfigValueHandler.Metadata);
        resolver.Register(CapabilityId.GetConfigValue, getCfg);

        var correctMem = new JARVIS.CapabilityPlatform.Handlers.CorrectMemoryHandler(
            sp.GetRequiredService<IMemoryGovernance>(),
            sp.GetRequiredService<IMemoryRetrieve>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.CorrectMemoryHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.CorrectMemoryHandler.Metadata);
        resolver.Register(CapabilityId.CorrectMemory, correctMem);

        var exportMem = new JARVIS.CapabilityPlatform.Handlers.ExportMemoryHandler(
            sp.GetRequiredService<IMemoryGovernance>(),
            sp.GetRequiredService<IMemoryRetrieve>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ExportMemoryHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.ExportMemoryHandler.Metadata);
        resolver.Register(CapabilityId.ExportMemory, exportMem);

        var readFile = new JARVIS.CapabilityPlatform.Handlers.ReadFileContentHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ReadFileContentHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.ReadFileContentHandler.Metadata);
        resolver.Register(CapabilityId.ReadFileContent, readFile);

        var note = new JARVIS.CapabilityPlatform.Handlers.CreateQuickNoteHandler(
            sp.GetRequiredService<IMemoryWrite>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.CreateQuickNoteHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.CreateQuickNoteHandler.Metadata);
        resolver.Register(CapabilityId.CreateQuickNote, note);

        var installPlug = new JARVIS.CapabilityPlatform.Handlers.InstallPluginHandler(
            sp.GetRequiredService<IPluginLifecycle>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.InstallPluginHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.InstallPluginHandler.Metadata);
        resolver.Register(CapabilityId.InstallPlugin, installPlug);

        var runWf = new JARVIS.CapabilityPlatform.Handlers.RunWorkflowHandler(
            sp.GetRequiredService<IWorkflowExecution>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.RunWorkflowHandler>>(),
            sp.GetRequiredService<IWorkflowTriggerRecognizer>(),
            sp.GetRequiredService<IWorkflowExecutor>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.RunWorkflowHandler.Metadata);
        resolver.Register(CapabilityId.RunWorkflow, runWf);

        var listWf = new JARVIS.CapabilityPlatform.Handlers.ListWorkflowsHandler(
            sp.GetRequiredService<IWorkflowRecipeStore>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ListWorkflowsHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.ListWorkflowsHandler.Metadata);
        resolver.Register(CapabilityId.ListWorkflows, listWf);

        var enablePlug = new JARVIS.CapabilityPlatform.Handlers.EnableDisablePluginHandler(
            sp.GetRequiredService<IPluginLifecycle>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.EnableDisablePluginHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.EnableDisablePluginHandler.Metadata);
        resolver.Register(CapabilityId.EnableDisablePlugin, enablePlug);

        var cancelWf = new JARVIS.CapabilityPlatform.Handlers.CancelWorkflowRunHandler(
            sp.GetRequiredService<IWorkflowExecution>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.CancelWorkflowRunHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.CancelWorkflowRunHandler.Metadata);
        resolver.Register(CapabilityId.CancelWorkflowRun, cancelWf);

        var localSearch = new JARVIS.CapabilityPlatform.Handlers.LocalSearchHandler(
            sp.GetRequiredService<IMemoryRetrieve>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.LocalSearchHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.LocalSearchHandler.Metadata);
        resolver.Register(CapabilityId.LocalSearch, localSearch);

        var persona = new JARVIS.CapabilityPlatform.Handlers.SetVoicePersonaHandler(
            sp.GetRequiredService<IMemoryWrite>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.SetVoicePersonaHandler>>(),
            WindowsTtsVoiceRuntime.ResolveInstalledPersona,
            name => sp.GetRequiredService<VoiceSettingsStore>().Update(settings => settings with { Persona = name }));
        registry.Register(JARVIS.CapabilityPlatform.Handlers.SetVoicePersonaHandler.Metadata);
        resolver.Register(CapabilityId.SetVoicePersona, persona);

        var wake = new JARVIS.CapabilityPlatform.Handlers.SetWakeWordSensitivityHandler(
            sp.GetRequiredService<IMemoryWrite>(),
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.SetWakeWordSensitivityHandler>>(),
            level => sp.GetRequiredService<VoiceSettingsStore>().Update(settings => settings with { WakeWordSensitivity = level }));
        registry.Register(JARVIS.CapabilityPlatform.Handlers.SetWakeWordSensitivityHandler.Metadata);
        resolver.Register(CapabilityId.SetWakeWordSensitivity, wake);

        var session = sp.GetRequiredService<JARVIS.CapabilityPlatform.Browser.BrowserSessionStore>();

        void Add<T>(CapabilityId id, CapabilityMetadata meta, T handler) where T : JARVIS.CapabilityPlatform.ICapabilityHandler
        {
            registry.Register(meta);
            resolver.Register(id, handler);
        }

        Add(CapabilityId.MoveFile, JARVIS.CapabilityPlatform.Handlers.MoveFileHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.MoveFileHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.MoveFileHandler>>()));
        Add(CapabilityId.DeleteFile, JARVIS.CapabilityPlatform.Handlers.DeleteFileHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.DeleteFileHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.DeleteFileHandler>>()));
        Add(CapabilityId.ArrangeWindows, JARVIS.CapabilityPlatform.Handlers.ArrangeWindowsHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.ArrangeWindowsHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ArrangeWindowsHandler>>(),
                sp.GetRequiredService<IConfiguration>()["JARVIS:DataDirectory"]));
        Add(CapabilityId.NavigateBrowser, JARVIS.CapabilityPlatform.Handlers.NavigateBrowserHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.NavigateBrowserHandler(session, sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.NavigateBrowserHandler>>()));
        Add(CapabilityId.ExtractPageContent, JARVIS.CapabilityPlatform.Handlers.ExtractPageContentHandler.MetadataFor(session, sp.GetService<IBrowserFormBridge>()),
            new JARVIS.CapabilityPlatform.Handlers.ExtractPageContentHandler(session, sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ExtractPageContentHandler>>(), sp.GetService<IBrowserFormBridge>()));
        Add(CapabilityId.FillWebForm, JARVIS.CapabilityPlatform.Handlers.FillWebFormHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.FillWebFormHandler(session, sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.FillWebFormHandler>>(), sp.GetService<IBrowserFormBridge>()));
        Add(CapabilityId.SubmitWebForm, JARVIS.CapabilityPlatform.Handlers.SubmitWebFormHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.SubmitWebFormHandler(session, sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.SubmitWebFormHandler>>(), sp.GetService<IBrowserFormBridge>()));

        // ── CAP-APP-001: ControlMediaPlayback ────────────────────────────────
        var mediaControl = new JARVIS.CapabilityPlatform.Handlers.ControlMediaPlaybackHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ControlMediaPlaybackHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.ControlMediaPlaybackHandler.Metadata);
        resolver.Register(CapabilityId.ControlMediaPlayback, mediaControl);

        // ── CAP-APP-002: SendApplicationCommand ──────────────────────────────
        var sendAppCommand = new JARVIS.CapabilityPlatform.Handlers.SendApplicationCommandHandler(
            sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.SendApplicationCommandHandler>>());
        registry.Register(JARVIS.CapabilityPlatform.Handlers.SendApplicationCommandHandler.Metadata);
        resolver.Register(CapabilityId.SendApplicationCommand, sendAppCommand);

        Add(CapabilityId.WebSearch, JARVIS.CapabilityPlatform.Handlers.WebSearchHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.WebSearchHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.WebSearchHandler>>()));
        Add(CapabilityId.GetWeather, JARVIS.CapabilityPlatform.Handlers.GetWeatherHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.GetWeatherHandler(
                sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.GetWeatherHandler>>(),
                sp.GetRequiredService<IConfiguration>()));
        Add(CapabilityId.GetCurrentTime, JARVIS.CapabilityPlatform.Handlers.GetCurrentTimeHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.GetCurrentTimeHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.GetCurrentTimeHandler>>()));
        Add(CapabilityId.ComposeEmailDraft, JARVIS.CapabilityPlatform.Handlers.ComposeEmailDraftHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.ComposeEmailDraftHandler(sp.GetRequiredService<IMemoryWrite>(), sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ComposeEmailDraftHandler>>()));
        Add(CapabilityId.SendEmail, JARVIS.CapabilityPlatform.Handlers.SendEmailHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.SendEmailHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.SendEmailHandler>>()));
        Add(CapabilityId.CaptureClipboardNote, JARVIS.CapabilityPlatform.Handlers.CaptureClipboardNoteHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.CaptureClipboardNoteHandler(sp.GetRequiredService<IMemoryWrite>(), sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.CaptureClipboardNoteHandler>>()));
        Add(CapabilityId.SummarizeText, JARVIS.CapabilityPlatform.Handlers.SummarizeTextHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.SummarizeTextHandler(sp.GetRequiredService<IGenerate>(), sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.SummarizeTextHandler>>()));
        Add(CapabilityId.GenerateText, JARVIS.CapabilityPlatform.Handlers.GenerateTextHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.GenerateTextHandler(sp.GetRequiredService<IGenerate>(), sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.GenerateTextHandler>>()));
        Add(CapabilityId.SetConfigValue, JARVIS.CapabilityPlatform.Handlers.SetConfigValueHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.SetConfigValueHandler(sp.GetRequiredService<IConfigurationMutation>(), sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.SetConfigValueHandler>>()));
        Add(CapabilityId.ToggleSystemSetting, JARVIS.CapabilityPlatform.Handlers.ToggleSystemSettingHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.ToggleSystemSettingHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ToggleSystemSettingHandler>>()));
        Add(CapabilityId.IntelligentSystemControl, JARVIS.CapabilityPlatform.Handlers.IntelligentSystemControlHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.IntelligentSystemControlHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.IntelligentSystemControlHandler>>()));

        // ── UI Automation (CAP-UI-xxx) ───────────────────────────────────────────
        Add(CapabilityId.GetActiveWindowInfo, JARVIS.CapabilityPlatform.Handlers.GetActiveWindowInfoHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.GetActiveWindowInfoHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.GetActiveWindowInfoHandler>>()));
        Add(CapabilityId.FindUiElement, JARVIS.CapabilityPlatform.Handlers.FindUiElementHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.FindUiElementHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.FindUiElementHandler>>()));
        Add(CapabilityId.ClickUiElement, JARVIS.CapabilityPlatform.Handlers.ClickUiElementHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.ClickUiElementHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ClickUiElementHandler>>()));
        Add(CapabilityId.GetUiElementText, JARVIS.CapabilityPlatform.Handlers.GetUiElementTextHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.GetUiElementTextHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.GetUiElementTextHandler>>()));
        Add(CapabilityId.TakeDesktopControl, JARVIS.CapabilityPlatform.Handlers.TakeDesktopControlHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.TakeDesktopControlHandler(
                sp.GetRequiredService<IInvokeCapability>(),
                sp.GetRequiredService<IAuthorizeExecution>(),
                sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.TakeDesktopControlHandler>>()));

        // ── NET capabilities (CAP-NET-xxx) ──────────────────────────────────────
        Add(CapabilityId.OpenUrl, JARVIS.CapabilityPlatform.Handlers.OpenUrlHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.OpenUrlHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.OpenUrlHandler>>()));
        Add(CapabilityId.PingHost, JARVIS.CapabilityPlatform.Handlers.PingHostHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.PingHostHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.PingHostHandler>>()));
        Add(CapabilityId.GetPublicIp, JARVIS.CapabilityPlatform.Handlers.GetPublicIpHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.GetPublicIpHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.GetPublicIpHandler>>()));
        Add(CapabilityId.CheckInternetConnection, JARVIS.CapabilityPlatform.Handlers.CheckInternetConnectionHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.CheckInternetConnectionHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.CheckInternetConnectionHandler>>()));
        Add(CapabilityId.SetRadioState, JARVIS.CapabilityPlatform.Handlers.SetRadioStateHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.SetRadioStateHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.SetRadioStateHandler>>()));
        Add(CapabilityId.CloseAllWindows, JARVIS.CapabilityPlatform.Handlers.CloseAllWindowsHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.CloseAllWindowsHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.CloseAllWindowsHandler>>()));
        Add(CapabilityId.SearchYouTube, JARVIS.CapabilityPlatform.Handlers.SearchYouTubeHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.SearchYouTubeHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.SearchYouTubeHandler>>()));

        // ── INPUT Automation (CAP-INPUT-xxx) ───────────────────────────────────
        Add(CapabilityId.SendKeystrokes, JARVIS.CapabilityPlatform.Handlers.SendKeystrokesHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.SendKeystrokesHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.SendKeystrokesHandler>>()));
        Add(CapabilityId.SendKeyboardShortcut, JARVIS.CapabilityPlatform.Handlers.SendKeyboardShortcutHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.SendKeyboardShortcutHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.SendKeyboardShortcutHandler>>()));
        Add(CapabilityId.MoveMouse, JARVIS.CapabilityPlatform.Handlers.MoveMouseHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.MoveMouseHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.MoveMouseHandler>>()));
        Add(CapabilityId.ClickMouse, JARVIS.CapabilityPlatform.Handlers.ClickMouseHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.ClickMouseHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ClickMouseHandler>>()));
        Add(CapabilityId.ScrollMouse, JARVIS.CapabilityPlatform.Handlers.ScrollMouseHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.ScrollMouseHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.ScrollMouseHandler>>()));
        Add(CapabilityId.TypeText, JARVIS.CapabilityPlatform.Handlers.TypeTextHandler.Metadata,
            new JARVIS.CapabilityPlatform.Handlers.TypeTextHandler(sp.GetRequiredService<ILogger<JARVIS.CapabilityPlatform.Handlers.TypeTextHandler>>()));
    }

    /// <summary>
    /// Load the HMAC-SHA256 signing key from the vault, or create and persist a new one on first run.
    ///
    /// Storage format: DPAPI-protected binary (ProtectedData.Protect, CurrentUser scope).
    /// Legacy migration: if the existing file contains a 44-char Base64 plaintext key
    /// (the format written by earlier versions), it is transparently re-protected in place.
    ///
    /// Failure policy: a corrupt or unrecognized file throws — no silent key replacement.
    /// </summary>
    private static byte[] LoadOrCreateSigningKey(string vaultDir)
    {
        const int ExpectedKeyBytes = 32;
        var keyPath = Path.Combine(vaultDir, "signing.key");

        if (File.Exists(keyPath))
        {
            var stored = File.ReadAllBytes(keyPath);

            // ── Try DPAPI-protected format (normal path) ─────────────────────
            try
            {
                var key = ProtectedData.Unprotect(stored, null, DataProtectionScope.CurrentUser);
                if (key.Length != ExpectedKeyBytes)
                    throw new InvalidOperationException(
                        $"Signing key has unexpected length {key.Length}; expected {ExpectedKeyBytes} bytes.");
                return key;
            }
            catch (CryptographicException)
            {
                // Not a DPAPI blob — check whether it is the legacy plaintext Base64 format.
                // A 32-byte key Base64-encodes to exactly 44 characters (with padding).
                // Any other content is treated as corrupt and re-throws below.
            }

            // ── Legacy plaintext migration ───────────────────────────────────
            // Validate strictly: must be exactly 44 chars of Base64 that decode to 32 bytes.
            var text = System.Text.Encoding.ASCII.GetString(stored).Trim();
            if (text.Length != 44)
                throw new InvalidOperationException(
                    "signing.key could not be decrypted by DPAPI and is not a valid 44-char Base64 key. " +
                    "The file may be corrupt. Remove it to allow JARVIS to generate a new signing key.");

            byte[] legacyKey;
            try
            {
                legacyKey = Convert.FromBase64String(text);
            }
            catch (FormatException ex)
            {
                throw new InvalidOperationException(
                    "signing.key could not be decrypted by DPAPI and contains invalid Base64. " +
                    "The file may be corrupt. Remove it to allow JARVIS to generate a new signing key.", ex);
            }

            if (legacyKey.Length != ExpectedKeyBytes)
                throw new InvalidOperationException(
                    $"Legacy signing.key decoded to {legacyKey.Length} bytes; expected {ExpectedKeyBytes}. " +
                    "The file may be corrupt. Remove it to allow JARVIS to generate a new signing key.");

            // Re-protect the existing key with DPAPI using a safe atomic write.
            var protected_ = ProtectedData.Protect(legacyKey, null, DataProtectionScope.CurrentUser);
            var tempPath = keyPath + ".tmp";
            File.WriteAllBytes(tempPath, protected_);
            File.Move(tempPath, keyPath, overwrite: true);

            return legacyKey;
        }

        // ── First run: generate and persist a new DPAPI-protected key ────────
        var newKey = PolicyAndTrustModule.GenerateSigningKey();
        var protectedNew = ProtectedData.Protect(newKey, null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(keyPath, protectedNew);
        return newKey;
    }



}







