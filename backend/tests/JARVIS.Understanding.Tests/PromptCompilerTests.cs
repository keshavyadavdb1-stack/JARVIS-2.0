using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Understanding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.Understanding.Tests;

/// <summary>
/// Prompt Compiler v1 unit tests.
///
/// Scope (v1): 4 operations — IntentClassification, CompoundDecomposition, ConversationalChat, ActionPlanning
/// Strategies: FillerRemoval, CompoundNormalization, ConversationalPassthrough, ActionPlanningExtraction
/// 
/// Key invariants:
/// - Preserve original input for deterministic matching
/// - No global whitespace collapse (preserve multiline, code, Markdown, paths, Hinglish, technical terms)
/// - CancellationToken propagation (OperationCanceledException not caught)
/// - Other failures → fallback to original (no throw)
/// - Performance target: <5ms p99
/// </summary>
public sealed class PromptCompilerTests
{
    // ── Test helpers ────────────────────────────────────────────────────────

    private static PromptCompiler CreateCompiler(ILogger<PromptCompiler>? logger = null)
    {
        // Register strategies as they would be in DI
        var strategies = new List<ICompilationStrategy>
        {
            new FillerRemovalStrategy(),
            new FillerRemovalForCompoundStrategy(),
            new FillerRemovalForActionPlanningStrategy(),
            new FillerRemovalForConversationalStrategy(),
            new CompoundNormalizationStrategy(),
            new ConversationalPassthroughStrategy(),
            new ActionPlanningExtractionStrategy()
        };

        return new PromptCompiler(logger ?? NullLogger<PromptCompiler>.Instance, strategies);
    }

    // ── FillerRemovalStrategy tests ──────────────────────────────────────────

    [Fact]
    public async Task FillerRemoval_RemovesBoundaryPoliteness_ForIntentClassification()
    {
        var compiler = CreateCompiler();
        var input = "Please could you open Notepad?";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.IntentClassification, CancellationToken.None);

        Assert.Equal("open Notepad?", result);
    }

    [Fact]
    public async Task FillerRemoval_RemovesBoundaryPoliteness_ForCompoundDecomposition()
    {
        var compiler = CreateCompiler();
        var input = "Please open Notepad and then open Calculator";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.CompoundDecomposition, CancellationToken.None);

        // FillerRemoval runs first (removes "Please "), then CompoundNormalization runs (normalizes "and then" → "and")
        Assert.Equal("open Notepad and open Calculator", result);
    }

    [Fact]
    public async Task FillerRemoval_PreservesInternalPoliteness_ForIntentClassification()
    {
        var compiler = CreateCompiler();
        var input = "Please open Notepad please"; // "please" in middle, not boundary
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.IntentClassification, CancellationToken.None);

        Assert.Equal("Please open Notepad please", result); // unchanged
    }

    [Fact]
    public async Task FillerRemoval_PreservesGreetings_ForConversationalChat()
    {
        var compiler = CreateCompiler();
        var input = "Hello, how are you?";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.ConversationalChat, CancellationToken.None);

        Assert.Equal("Hello, how are you?", result); // unchanged - greetings preserved
    }

    [Fact]
    public async Task FillerRemoval_HandlesCaseInsensitive_PleaseThankYou()
    {
        var compiler = CreateCompiler();
        var input = "PLEASE open Notepad THANK YOU";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.IntentClassification, CancellationToken.None);

        Assert.Equal("open Notepad", result);
    }

    // ── CompoundNormalizationStrategy tests ──────────────────────────────────

    [Fact]
    public async Task CompoundNormalization_NormalizesAndThen_ForCompoundDecomposition()
    {
        var compiler = CreateCompiler();
        var input = "open Notepad and then open Calculator";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.CompoundDecomposition, CancellationToken.None);

        Assert.Equal("open Notepad and open Calculator", result);
    }

    [Fact]
    public async Task CompoundNormalization_PreservesOtherConjunctions()
    {
        var compiler = CreateCompiler();
        var input = "open Notepad but don't close Calculator";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.CompoundDecomposition, CancellationToken.None);

        Assert.Equal("open Notepad but don't close Calculator", result); // unchanged
    }

    [Fact]
    public async Task CompoundNormalization_OnlyForCompoundDecomposition()
    {
        var compiler = CreateCompiler();
        var input = "open Notepad and then open Calculator";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.IntentClassification, CancellationToken.None);

        Assert.Equal("open Notepad and then open Calculator", result); // unchanged for other ops
    }

    // ── ConversationalPassthroughStrategy tests ──────────────────────────────

    [Fact]
    public async Task ConversationalPassthrough_PreservesGreetings()
    {
        var compiler = CreateCompiler();
        var input = "Hi there!";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.ConversationalChat, CancellationToken.None);

        Assert.Equal("Hi there!", result);
    }

    [Fact]
    public async Task ConversationalPassthrough_RemovesLeadingFiller_NotGreeting()
    {
        var compiler = CreateCompiler();
        var input = "So, like, what's the weather?";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.ConversationalChat, CancellationToken.None);

        Assert.Equal("what's the weather?", result);
    }

    [Fact]
    public async Task ConversationalPassthrough_OnlyForConversationalChat()
    {
        var compiler = CreateCompiler();
        var input = "So, like, open Notepad";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.IntentClassification, CancellationToken.None);

        Assert.Equal("So, like, open Notepad", result); // unchanged for other ops
    }

    // ── ActionPlanningExtractionStrategy tests ───────────────────────────────

    [Fact]
    public async Task ActionPlanningExtraction_RemovesFraming()
    {
        var compiler = CreateCompiler();
        var input = "I want to open Notepad and then save a file";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.ActionPlanning, CancellationToken.None);

        Assert.Equal("open Notepad and then save a file", result);
    }

    [Fact]
    public async Task ActionPlanningExtraction_HandlesMultipleFrames()
    {
        var compiler = CreateCompiler();
        var input = "Can you help me plan to open Notepad and save a file";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.ActionPlanning, CancellationToken.None);

        Assert.Equal("open Notepad and save a file", result);
    }

    [Fact]
    public async Task ActionPlanningExtraction_OnlyForActionPlanning()
    {
        var compiler = CreateCompiler();
        var input = "I want to open Notepad";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.IntentClassification, CancellationToken.None);

        Assert.Equal("I want to open Notepad", result); // unchanged for other ops
    }

    // ── Preservation tests (no global whitespace collapse) ────────────────────

    [Fact]
    public async Task Preserves_MultilineInput()
    {
        var compiler = CreateCompiler();
        var input = "open Notepad\nthen type hello";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.IntentClassification, CancellationToken.None);

        Assert.Equal("open Notepad\nthen type hello", result);
    }

    [Fact]
    public async Task Preserves_CodeBlocks()
    {
        var compiler = CreateCompiler();
        var input = "run `git status` please";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.IntentClassification, CancellationToken.None);

        Assert.Equal("run `git status`", result); // filler removed, code preserved
    }

    [Fact]
    public async Task Preserves_Markdown()
    {
        var compiler = CreateCompiler();
        var input = "please **bold** text";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.IntentClassification, CancellationToken.None);

        Assert.Equal("**bold** text", result); // filler removed, Markdown preserved
    }

    [Fact]
    public async Task Preserves_Paths()
    {
        var compiler = CreateCompiler();
        var input = "open C:\\Users\\test\\file.txt please";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.IntentClassification, CancellationToken.None);

        Assert.Equal("open C:\\Users\\test\\file.txt", result);
    }

    [Fact]
    public async Task Preserves_Hinglish()
    {
        var compiler = CreateCompiler();
        var input = "Notepad khol do please";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.IntentClassification, CancellationToken.None);

        Assert.Equal("Notepad khol do", result); // Hinglish preserved, filler removed
    }

    [Fact]
    public async Task Preserves_TechnicalTerms()
    {
        var compiler = CreateCompiler();
        var input = "please check CPU usage";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.IntentClassification, CancellationToken.None);

        Assert.Equal("check CPU usage", result);
    }

    // ── Sequencing / ordering tests ──────────────────────────────────────────

    [Fact]
    public async Task Strategies_ExecuteInCorrectOrder_CompoundDecomposition()
    {
        // FillerRemoval → CompoundNormalization
        var compiler = CreateCompiler();
        var input = "Please open Notepad and then open Calculator";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.CompoundDecomposition, CancellationToken.None);

        // "Please " removed, "and then" → "and"
        Assert.Equal("open Notepad and open Calculator", result);
    }

    [Fact]
    public async Task Strategies_ExecuteInCorrectOrder_ActionPlanning()
    {
        // FillerRemoval → ActionPlanningExtraction
        var compiler = CreateCompiler();
        var input = "Please I want to open Notepad and then save a file";
        var result = await compiler.CompileAsync(input, PromptCompilerOperation.ActionPlanning, CancellationToken.None);

        // "Please " removed, "I want to " removed, "and then" preserved (not CompoundDecomposition)
        Assert.Equal("open Notepad and then save a file", result);
    }

    // ── CancellationToken tests ──────────────────────────────────────────────

    [Fact]
    public async Task CancellationToken_Propagates_OperationCanceledException()
    {
        var compiler = CreateCompiler();
        var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            compiler.CompileAsync("test input", PromptCompilerOperation.IntentClassification, cts.Token));
    }

    [Fact]
    public async Task CancellationToken_WorksMidCompilation()
    {
        // Use a custom compiler with a strategy that signals when it starts processing
        var startedTcs = new TaskCompletionSource<bool>();
        var strategies = new List<ICompilationStrategy>
        {
            new TestableFillerRemovalStrategy(startedTcs),
        };
        var compiler = new PromptCompiler(NullLogger<PromptCompiler>.Instance, strategies);
        var cts = new CancellationTokenSource();

        var input = "please could you please can you would you kindly open Notepad please thanks thank you";
        
        var task = compiler.CompileAsync(input, PromptCompilerOperation.IntentClassification, cts.Token);
        
        // Wait for the strategy to signal it has started processing
        await startedTcs.Task;
        
        // Now cancel - the strategy should observe it on the next check
        cts.Cancel();

        // TaskCanceledException is thrown by Task.Delay when cancelled, 
        // which wraps OperationCanceledException
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    // Test strategy with synchronization for reliable cancellation testing
    private sealed class TestableFillerRemovalStrategy : ICompilationStrategy
    {
        private readonly TaskCompletionSource<bool> _startedTcs;

        public TestableFillerRemovalStrategy(TaskCompletionSource<bool> startedTcs)
        {
            _startedTcs = startedTcs;
        }

        public PromptCompilerOperation Operation => PromptCompilerOperation.IntentClassification;
        public int Priority => 100;

        public async Task<CompilationResult> CompileAsync(string input, CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            
            // Signal that we've started processing
            _startedTcs.TrySetResult(true);
            
            // Simulate work with cancellation checks
            var result = input;
            var patterns = new[]
            {
                @"^\s*(?:could you|can you|would you|will you)\s+(?:please\s+)?",
                @"^\s*please\s+",
                @"\s+(?:thanks?|thank you)\s*$",
                @"\s+please\s*$",
            };

            foreach (var pattern in patterns)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(10, ct); // Small delay to allow cancellation
                result = System.Text.RegularExpressions.Regex.Replace(result, pattern, "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }

            return new CompilationResult
            {
                CompiledInstruction = result,
                WasOptimized = result != input,
                Strategy = "TestableFillerRemoval"
            };
        }
    }

    // ── Failure fallback tests ───────────────────────────────────────────────

    [Fact]
    public async Task StrategyException_FallsBackToOriginal()
    {
        var strategies = new List<ICompilationStrategy>
        {
            new ThrowingStrategy(), // throws on every call
            new FillerRemovalStrategy()
        };
        var compiler = new PromptCompiler(NullLogger<PromptCompiler>.Instance, strategies);

        var result = await compiler.CompileAsync("please open Notepad", PromptCompilerOperation.IntentClassification, CancellationToken.None);

        // Should fall back to original when first strategy throws
        Assert.Equal("please open Notepad", result);
    }

    // ── Null/empty handling ──────────────────────────────────────────────────

    [Fact]
    public async Task NullInput_ReturnsNull()
    {
        var compiler = CreateCompiler();
        var result = await compiler.CompileAsync(null!, PromptCompilerOperation.IntentClassification, CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task EmptyInput_ReturnsEmpty()
    {
        var compiler = CreateCompiler();
        var result = await compiler.CompileAsync("", PromptCompilerOperation.IntentClassification, CancellationToken.None);

        Assert.Equal("", result);
    }

    [Fact]
    public async Task WhitespaceOnlyInput_ReturnsWhitespace()
    {
        var compiler = CreateCompiler();
        var result = await compiler.CompileAsync("   ", PromptCompilerOperation.IntentClassification, CancellationToken.None);

        Assert.Equal("   ", result);
    }

    // ── Performance test (informational) ──────────────────────────────────────

    [Fact]
    public async Task Performance_Under5ms_P99()
    {
        var compiler = CreateCompiler();
        var inputs = new[]
        {
            "please open Notepad",
            "open Notepad and then open Calculator",
            "I want to open Notepad and save a file",
            "Hi, how are you doing today?",
            "run `git status` and check the output"
        };

        var times = new List<double>();
        for (int i = 0; i < 1000; i++)
        {
            var input = inputs[i % inputs.Length];
            var sw = Stopwatch.StartNew();
            await compiler.CompileAsync(input, PromptCompilerOperation.IntentClassification, CancellationToken.None);
            sw.Stop();
            times.Add(sw.Elapsed.TotalMilliseconds);
        }

        times.Sort();
        var p99 = times[(int)(times.Count * 0.99)];
        
        Assert.True(p99 < 5.0, $"P99 latency {p99:F2}ms exceeds 5ms target");
    }

    // ── Throwing strategy for failure fallback test ──────────────────────────

    private sealed class ThrowingStrategy : ICompilationStrategy
    {
        public PromptCompilerOperation Operation { get; } = PromptCompilerOperation.IntentClassification;
        public int Priority { get; } = 0;

        public Task<CompilationResult> CompileAsync(string text, CancellationToken ct)
            => throw new InvalidOperationException("Test exception");
    }
}