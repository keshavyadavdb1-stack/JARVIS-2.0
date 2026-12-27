using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using JARVIS.CapabilityPlatform;
using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.Integration.Tests;

/// <summary>AUD-008: no handler runs with arguments that do not satisfy its contract, whoever the caller is.</summary>
public sealed class CapabilityArgumentContractTests
{
    /// <summary>Every handler's arguments type, by capability.</summary>
    private static readonly Dictionary<string, Type> Contracts = typeof(FocusWindowHandler).Assembly.GetTypes()
        .Where(type => !type.IsAbstract && ArgumentType(type) is not null)
        .Select(type => (Type: type, Metadata: type.GetProperty("Metadata", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as CapabilityMetadata))
        .Where(entry => entry.Metadata is not null)
        .GroupBy(entry => entry.Metadata!.CapabilityId.Value)
        .ToDictionary(group => group.Key, group => ArgumentType(group.First().Type)!);

    private static Type? ArgumentType(Type? type)
    {
        for (; type is not null; type = type.BaseType)
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(CapabilityHandlerBase<>))
                return type.GetGenericArguments()[0];
        return null;
    }

    private static IReadOnlyList<ArgumentProblem> Check(CapabilityId id, string json) =>
        CapabilityArgumentCheck.Check(Contracts[id.Value], JsonSerializer.Deserialize<JsonElement>(json));

    public static TheoryData<string, string, bool> Malformed => new()
    {
        { "FocusWindow", """{"windowPatern":"notes"}""", false },                  // unknown name: would have focused nothing
        { "MinimizeWindow", """{"window":"notes"}""", false },                     // ... and this the window in front
        { "CopyFile", """{"sourcePath":"a.txt"}""", true },
        { "CopyFile", """{"sourcePath":"a.txt","destinationPath":"  "}""", true },
        { "CopyFile", """{"sourcePath":"a.txt","destinationPath":null}""", true },
        { "CopyFile", """{"sourcePath":"a","SourcePath":"b","destinationPath":"c"}""", false },
        { "CopyFile", """{"sourcePath":["a","b"],"destinationPath":"c"}""", false },
        { "DeleteFolder", """{"path":"a","recursive":"yes"}""", false },
        { "SetSystemVolume", """{"level":500}""", false },                         // was silently 100
        { "SetSystemVolume", """{"level":"loud"}""", false },
        { "SetDisplayBrightness", """{"level":-5}""", false },
        { "SetDisplayBrightness", """{"level":50.5}""", false },
        { "SetPowerState", """{"state":"explode"}""", false },
        { "SetPowerState", """{"state":"Restart","delaySeconds":-1}""", false },
        { "ClickMouse", """{"button":"rigth"}""", false },                         // was a left click
        { "ScrollMouse", """{"lines":3,"direction":"down"}""", false },            // scrolled up
        { "ArrangeWindows", """{"layout":"stack"}""", false },                     // was "tile"
        { "FocusWindow", """{"cycle":"back"}""", false },                          // was "next"
        { "SendKeystrokes", """{"keys":"enter"}""", false },
        { "ListRemindersNotAnObject", "[1]", false },
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public void MalformedArguments_AreRefused(string capability, string json, bool onlyMissing)
    {
        var id = capability == "ListRemindersNotAnObject" ? CapabilityId.ListReminders
            : (CapabilityId)typeof(CapabilityId).GetField(capability)!.GetValue(null)!;
        var problems = Check(id, json);
        Assert.NotEmpty(problems);
        Assert.Equal(onlyMissing, problems.All(problem => problem.IsMissing));
    }

    [Theory]
    [InlineData("SetSystemVolume", """{"level":50.0}""")]
    [InlineData("SetDisplayBrightness", """{"delta":-10}""")]
    [InlineData("SetPowerState", """{"state":"lock"}""")]
    [InlineData("ArrangeWindows", "{}")]                               // the default stays the default
    [InlineData("TypeText", """{"text":" "}""")]
    [InlineData("SetConfigValue", """{"key":"Shell:Theme","value":""}""")]
    [InlineData("FillWebForm", """{"fields":{"name":"Ada"}}""")]
    [InlineData("SearchFiles", """{"query":"report","maxResults":5,"searchPath":null}""")]
    [InlineData("RecallMemory", """{"query":"x","sessionId":"7d4b8f9e-5f43-4b1f-9b0b-0d8c6d1f2a11"}""")]
    public void ValidArguments_AreAccepted(string capability, string json) =>
        Assert.Empty(Check((CapabilityId)typeof(CapabilityId).GetField(capability)!.GetValue(null)!, json));

    /// <summary>The dispatcher refuses unknown names, so the local command rules must not produce any.</summary>
    [Theory]
    [InlineData("set volume to 40")]
    [InlineData("mute")]
    [InlineData("make it dimmer")]
    [InlineData("set brightness to 70")]
    [InlineData("turn on dark mode")]
    [InlineData("turn off wifi")]
    [InlineData("lock the computer")]
    [InlineData("show desktop")]
    [InlineData("show windows side by side")]
    [InlineData("next window")]
    [InlineData("previous window")]
    [InlineData("take a screenshot")]
    [InlineData("take a screenshot of this window")]
    [InlineData("right click")]
    [InlineData("scroll down")]
    [InlineData("scroll up 5 lines")]
    [InlineData("press ctrl+s")]
    [InlineData("type hello world")]
    [InlineData("pause the music")]
    [InlineData("play lofi beats on youtube")]
    [InlineData("open notepad")]
    [InlineData("open downloads")]
    [InlineData("go to downloads")]
    [InlineData("find my photos")]
    [InlineData("open notes.txt")]
    [InlineData("open report file from downloads")]
    [InlineData("search for budget file in documents")]
    [InlineData("find files named report")]
    [InlineData("get file info notes.txt")]
    [InlineData("what is the size of notes.txt")]
    [InlineData("rename file a.txt to b.txt")]
    [InlineData("copy file a.txt to b.txt")]
    [InlineData("create folder called Reports on the desktop")]
    [InlineData("delete folder Old")]
    [InlineData("go to example.com")]
    [InlineData("search online for dotnet")]
    [InlineData("what's the weather in London tomorrow")]
    [InlineData("what time is it in Tokyo")]
    [InlineData("what date is tomorrow")]
    [InlineData("how much ram am i using")]
    [InlineData("list windows")]
    [InlineData("force close notepad")]
    [InlineData("remind me to stretch in 10 minutes")]
    [InlineData("remind me every weekday at 9 am to stretch")]
    [InlineData("show my reminders")]
    [InlineData("what is my next reminder")]
    [InlineData("cancel all reminders")]
    [InlineData("snooze the stretch reminder for 5 minutes")]
    [InlineData("remember that my desk is blue")]
    [InlineData("for this session, remember that my desk is blue")]
    [InlineData("what do you remember about my desk")]
    [InlineData("forget about my desk")]
    [InlineData("summarize this text: the meeting moved to Monday")]
    [InlineData("export diagnostic logs")]
    [InlineData("run workflow backup")]
    [InlineData("list workflows")]
    [InlineData("get config Shell:Theme")]
    public void LocalCommands_ProduceArgumentsTheirHandlerAccepts(string command)
    {
        var match = DeterministicCommandMatcher.TryMatch(command);
        Assert.NotNull(match);
        Assert.Empty(CapabilityArgumentCheck.Check(Contracts[match!.CapabilityId.Value], match.Entities));
    }

    [Theory]
    [InlineData("get config Shell:AlwaysOnTop", "Shell:AlwaysOnTop")]
    [InlineData("get config value for Shell:AlwaysOnTop", "Shell:AlwaysOnTop")]
    [InlineData("show config Shell:AlwaysOnTop", "Shell:AlwaysOnTop")]
    [InlineData("config value for AI:MaxTokensPerTurn", "AI:MaxTokensPerTurn")]
    public void GetConfigValue_ExtractsTheConfiguredKey(string command, string expectedKey)
    {
        var match = DeterministicCommandMatcher.TryMatch(command);
        Assert.NotNull(match);
        Assert.Equal(CapabilityId.GetConfigValue, match!.CapabilityId);
        Assert.Equal(expectedKey, match.Entities["key"]);
    }

    // ── The dispatcher is the boundary ────────────────────────────────────────

    private sealed class SpyArgs { public required string Path { get; init; } }

    private sealed class SpyHandler() : CapabilityHandlerBase<SpyArgs>(NullLogger.Instance)
    {
        public int Runs { get; private set; }
        protected override Task<CapabilityResult> ExecuteAsync(SpyArgs args, CancellationToken ct)
        {
            Runs++;
            return Task.FromResult(CapabilityResult.Success(args.Path));
        }
    }

    private sealed class Tokens(string? failure) : ITokenValidator
    {
        public string? Validate(AuthorizationToken token, CapabilityId expectedCapabilityId, object arguments) => failure;
    }

    private static (IInvokeCapability Dispatcher, SpyHandler Handler) Build(string? tokenFailure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<JARVIS.Contracts.Events.IEventBus>(new QuietBus());
        services.AddSingleton<IJarvisLogger>(new QuietLogger());
        services.AddCapabilityPlatform();
        services.AddSingleton<ITokenValidator>(new Tokens(tokenFailure));
        var provider = services.BuildServiceProvider();
        var handler = new SpyHandler();
        provider.GetRequiredService<ICapabilityRegistry>().Register(MoveFileHandler.Metadata);
        provider.GetRequiredService<CapabilityHandlerResolver>().Register(CapabilityId.MoveFile, handler);
        return (provider.GetRequiredService<IInvokeCapability>(), handler);
    }

    private static AuthorizationToken Token() => new()
    {
        TokenId = Guid.NewGuid(), CapabilityId = CapabilityId.MoveFile.Value, ArgumentHash = "", CorrelationId = CorrelationId.New(),
        RequestingModuleIdentity = ModuleIdentity.OrchestrationKernel, IssuedAt = DateTimeOffset.UtcNow,
        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1), Signature = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
    };

    [Theory]
    [InlineData("""{"path":"a","overwrite":true}""", CapabilityFailureCause.InvalidValue)]
    [InlineData("""{"path":7}""", CapabilityFailureCause.InvalidValue)]
    [InlineData("{}", CapabilityFailureCause.ClarificationRequired)]
    public async Task InvalidArguments_NeverReachTheHandler_EvenWithAValidToken(string json, CapabilityFailureCause cause)
    {
        var (dispatcher, handler) = Build();
        var result = await dispatcher.InvokeAsync(CapabilityId.MoveFile, JsonSerializer.Deserialize<JsonElement>(json), Token(), CorrelationId.New());
        Assert.Equal(cause, result.FailureCause);
        Assert.Equal(0, handler.Runs);
    }

    [Fact]
    public async Task ValidArguments_StillNeedAValidToken()
    {
        var arguments = new Dictionary<string, object> { ["path"] = "a" };
        var (denied, untouched) = Build("expired");
        var result = await denied.InvokeAsync(CapabilityId.MoveFile, arguments, Token(), CorrelationId.New());
        Assert.Equal(CapabilityFailureCause.Unauthorized, result.FailureCause);
        Assert.Equal(0, untouched.Runs);

        var (allowed, handler) = Build();
        Assert.Equal(CapabilityResultOutcome.Success,
            (await allowed.InvokeAsync(CapabilityId.MoveFile, arguments, Token(), CorrelationId.New())).Outcome);
        Assert.Equal(1, handler.Runs);
    }

    [Fact]
    public async Task UnknownCapability_IsRefused()
    {
        var (dispatcher, _) = Build();
        var result = await dispatcher.InvokeAsync(new CapabilityId("CAP-NONE-001"), new { }, Token(), CorrelationId.New());
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
    }

    private sealed class QuietBus : JARVIS.Contracts.Events.IEventBus
    {
        public void Publish<TEvent>(TEvent eventPayload) where TEvent : JARVIS.Contracts.Events.JarvisEventBase { }
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JARVIS.Contracts.Events.JarvisEventBase => new Nothing();
        private sealed class Nothing : IDisposable { public void Dispose() { } }
    }

    private sealed class QuietLogger : IJarvisLogger
    {
        public void LogDiagnostic(string message, CorrelationId? correlationId = null, object? data = null) { }
        public void LogAudit(AuditEntry entry) { }
        public void LogUserActivity(string message, CorrelationId correlationId, object? data = null) { }
    }
}
