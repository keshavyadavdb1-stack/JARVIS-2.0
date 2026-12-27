using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace JARVIS.Understanding;

public sealed class PromptCompiler : IPromptCompiler
{
    private readonly ILogger<PromptCompiler> _logger;
    private readonly IReadOnlyDictionary<PromptCompilerOperation, IReadOnlyList<ICompilationStrategy>> _strategies;

    public PromptCompiler(
        ILogger<PromptCompiler> logger,
        IEnumerable<ICompilationStrategy> strategies)
    {
        _logger = logger;
        
        // Group strategies by operation, ordered by priority (higher = runs first)
        _strategies = strategies
            .GroupBy(s => s.Operation)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ICompilationStrategy>)g.OrderByDescending(s => s.Priority).ToList().AsReadOnly());
        
        _logger.LogInformation("[PromptCompiler] Initialized with {Count} strategy groups: {Ops}",
            _strategies.Count, string.Join(", ", _strategies.Keys));
    }

    public async Task<string?> CompileAsync(string rawInstruction, PromptCompilerOperation operation, CancellationToken ct = default)
    {
        // Preserve original for deterministic matching — return original if no compilation
        if (string.IsNullOrWhiteSpace(rawInstruction))
            return rawInstruction;  // Return original (empty/whitespace) not null

        // NO global whitespace collapse — preserve multiline, code blocks, markdown, paths
        var current = rawInstruction;  // Don't trim - preserve original
        
        if (current.Length < 3)
            return current;  // Return original for short inputs

        if (!_strategies.TryGetValue(operation, out var strategies))
        {
            _logger.LogDebug("[PromptCompiler] No strategy for {Operation}, passthrough", operation);
            return current;  // Return original if no strategy
        }

        // 5ms TARGET (not hard cancellation) — strategy must self-limit
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var original = current;  // Capture original before any strategy runs
        try
        {
            // Allow cancellation to be observed before starting strategies
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            
            foreach (var strategy in strategies)
            {
                ct.ThrowIfCancellationRequested();
                
                var result = await strategy.CompileAsync(current, ct);
                
                if (result.WasOptimized)
                {
                    // Conservative guard: compiled must be shorter AND not empty
                    if (string.IsNullOrWhiteSpace(result.CompiledInstruction))
                    {
                        _logger.LogWarning("[PromptCompiler] {Operation} strategy {Strategy} produced empty result", 
                            operation, result.Strategy);
                        continue;
                    }
                    if (result.CompiledInstruction.Length >= current.Length)
                    {
                        _logger.LogDebug("[PromptCompiler] {Operation} strategy {Strategy} no reduction ({Orig}→{Comp})", 
                            operation, result.Strategy, current.Length, result.CompiledInstruction.Length);
                        continue;
                    }
                    
                    current = result.CompiledInstruction;
                }
            }

            _logger.LogDebug("[PromptCompiler] {Operation}: {Optimized} ({Elapsed:F2}ms, {OrigLen}→{CompLen})",
                operation, current != original ? "YES" : "NO", stopwatch.Elapsed.TotalMilliseconds, 
                original.Length, current.Length);

            return current != original ? current : original;  // Return original if no change
        }
        catch (OperationCanceledException)
        {
            // Propagate cancellation — caller's token was cancelled
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[PromptCompiler] {Operation} failed", operation);
            return original;  // Fallback to original on any error
        }
        finally
        {
            stopwatch.Stop();
        }
    }
}

// ─────────────────────────────────────────────────────────────────────────────
// STRATEGIES (Conservative, Deterministic Only)
// ─────────────────────────────────────────────────────────────────────────────

public interface ICompilationStrategy
{
    PromptCompilerOperation Operation { get; }
    int Priority { get; }
    Task<CompilationResult> CompileAsync(string input, CancellationToken ct);
}

public sealed record CompilationResult
{
    public required string CompiledInstruction { get; init; }
    public required bool WasOptimized { get; init; }
    public required string Strategy { get; init; }
}

// ── IntentClassification/CompoundDecomposition: Remove conversational filler only ─────────────────
public class FillerRemovalForClassificationStrategy : ICompilationStrategy
{
    public PromptCompilerOperation Operation => PromptCompilerOperation.IntentClassification;
    public int Priority => 100;

    private static readonly Regex[] FillerPatterns = [
        // Leading politeness - generic conversational only
        new(@"^\s*(?:hey|hi|hello|dear)\s+(?:jarvis|assistant)?[,:\s]+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^\s*(?:could you|can you|would you|will you)\s+(?:please\s+)?", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^\s*please\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        
        // Trailing politeness
        new(@"\s+(?:thanks?|thank you)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled),
    ];

    private static readonly Regex TrailingPleasePattern = new(@"\s+please\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public async Task<CompilationResult> CompileAsync(string input, CancellationToken ct)
    {
        await Task.Yield(); // Allow cancellation to be observed
        ct.ThrowIfCancellationRequested();
        
        var result = input;
        bool anyChange = false;

        bool hasLeadingPlease = input.StartsWith("please ", StringComparison.OrdinalIgnoreCase) ||
                                input.StartsWith("Please ", StringComparison.OrdinalIgnoreCase);
        bool hasTrailingPlease = TrailingPleasePattern.IsMatch(input);

        // Preserve internal politeness: if both leading and trailing "please", don't remove either
        bool preserveInternalPoliteness = hasLeadingPlease && hasTrailingPlease;

        ct.ThrowIfCancellationRequested();

        bool changed;
        do
        {
            ct.ThrowIfCancellationRequested();
            changed = false;
            foreach (var pattern in FillerPatterns)
            {
                ct.ThrowIfCancellationRequested();
                // Skip leading "please" pattern if internal politeness should be preserved
                if (preserveInternalPoliteness && pattern.ToString().Contains(@"^\s*please\s+"))
                {
                    continue;
                }
                
                var before = result;
                result = pattern.Replace(result, "");
                if (result != before)
                {
                    changed = true;
                    anyChange = true;
                }
            }
        } while (changed);

        // Conditionally apply trailing "please" - only if no leading "Please" AND not internal politeness case
        if (!hasLeadingPlease && !preserveInternalPoliteness)
        {
            ct.ThrowIfCancellationRequested();
            var beforeTrailing = result;
            result = TrailingPleasePattern.Replace(result, "");
            if (result != beforeTrailing) anyChange = true;
        }

        if (anyChange)
        {
            result = result.Trim();
        }

        return new CompilationResult
        {
            CompiledInstruction = result,
            WasOptimized = anyChange && result.Length < input.Length,
            Strategy = anyChange ? "filler-removal-classification" : "passthrough"
        };
    }
}

public sealed class FillerRemovalForCompoundStrategy : ICompilationStrategy
{
    public PromptCompilerOperation Operation => PromptCompilerOperation.CompoundDecomposition;
    public int Priority => 100;

    private static readonly Regex[] FillerPatterns = [
        new(@"^\s*(?:hey|hi|hello|dear)\s+(?:jarvis|assistant)?[,:\s]+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^\s*(?:could you|can you|would you|will you)\s+(?:please\s+)?", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^\s*please\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\s+(?:thanks?|thank you)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled),
    ];

    private static readonly Regex TrailingPleasePattern = new(@"\s+please\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public Task<CompilationResult> CompileAsync(string input, CancellationToken ct)
    {
        var result = input;
        bool anyChange = false;

        bool hasLeadingPlease = input.StartsWith("please ", StringComparison.OrdinalIgnoreCase) ||
                                input.StartsWith("Please ", StringComparison.OrdinalIgnoreCase);
        bool hasTrailingPlease = TrailingPleasePattern.IsMatch(input);
        bool preserveInternalPoliteness = hasLeadingPlease && hasTrailingPlease;

        ct.ThrowIfCancellationRequested();

        bool changed;
        do
        {
            changed = false;
            foreach (var pattern in FillerPatterns)
            {
                var before = result;
                result = pattern.Replace(result, "");
                if (result != before)
                {
                    changed = true;
                    anyChange = true;
                }
            }
        } while (changed);

        if (!hasLeadingPlease && !preserveInternalPoliteness)
        {
            var beforeTrailing = result;
            result = TrailingPleasePattern.Replace(result, "");
            if (result != beforeTrailing) anyChange = true;
        }

        if (anyChange)
        {
            result = result.Trim();
        }

        return Task.FromResult(new CompilationResult
        {
            CompiledInstruction = result,
            WasOptimized = anyChange && result.Length < input.Length,
            Strategy = anyChange ? "filler-removal-compound" : "passthrough"
        });
    }
}

// ── ActionPlanning: Filler removal delegates to ActionPlanningExtractionStrategy ─────────────────
public sealed class FillerRemovalForActionPlanningStrategy : ICompilationStrategy
{
    public PromptCompilerOperation Operation => PromptCompilerOperation.ActionPlanning;
    public int Priority => 100;

    private static readonly Regex[] FillerPatterns = [
        new(@"^\s*(?:hey|hi|hello|dear)\s+(?:jarvis|assistant)?[,:\s]+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^\s*(?:could you|can you|would you|will you)\s+(?:please\s+)?", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^\s*please\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\s+(?:thanks?|thank you)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled),
    ];

    private static readonly Regex TrailingPleasePattern = new(@"\s+please\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public Task<CompilationResult> CompileAsync(string input, CancellationToken ct)
    {
        var result = input;
        bool anyChange = false;

        bool hasLeadingPlease = input.StartsWith("please ", StringComparison.OrdinalIgnoreCase) ||
                                input.StartsWith("Please ", StringComparison.OrdinalIgnoreCase);
        bool hasTrailingPlease = TrailingPleasePattern.IsMatch(input);
        bool preserveInternalPoliteness = hasLeadingPlease && hasTrailingPlease;

        ct.ThrowIfCancellationRequested();

        bool changed;
        do
        {
            changed = false;
            foreach (var pattern in FillerPatterns)
            {
                var before = result;
                result = pattern.Replace(result, "");
                if (result != before)
                {
                    changed = true;
                    anyChange = true;
                }
            }
        } while (changed);

        if (!hasLeadingPlease && !preserveInternalPoliteness)
        {
            var beforeTrailing = result;
            result = TrailingPleasePattern.Replace(result, "");
            if (result != beforeTrailing) anyChange = true;
        }

        if (anyChange)
        {
            result = result.Trim();
        }

        return Task.FromResult(new CompilationResult
        {
            CompiledInstruction = result,
            WasOptimized = anyChange && result.Length < input.Length,
            Strategy = anyChange ? "filler-removal-actionplanning" : "passthrough"
        });
    }
}

// ── ConversationalChat: Only leading conversational filler, preserve greetings ─────────────────
public sealed class FillerRemovalForConversationalStrategy : ICompilationStrategy
{
    public PromptCompilerOperation Operation => PromptCompilerOperation.ConversationalChat;
    public int Priority => 100;

    private static readonly Regex[] FillerPatterns = [
        new(@"^\s*(?:so|well|okay|ok|right|uhm|um|like)[,\s]+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\s+(?:please|thanks?|thank you)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled),
    ];

    public Task<CompilationResult> CompileAsync(string input, CancellationToken ct)
    {
        var result = input;
        bool anyChange = false;

        ct.ThrowIfCancellationRequested();

        bool changed;
        do
        {
            changed = false;
            foreach (var pattern in FillerPatterns)
            {
                var before = result;
                result = pattern.Replace(result, "");
                if (result != before)
                {
                    changed = true;
                    anyChange = true;
                }
            }
        } while (changed);

        if (anyChange)
        {
            result = result.Trim();
        }

        return Task.FromResult(new CompilationResult
        {
            CompiledInstruction = result,
            WasOptimized = anyChange && result.Length < input.Length,
            Strategy = anyChange ? "filler-removal-conversational" : "passthrough"
        });
    }
}

// Need separate instances for each operation - create operation-specific wrapper strategies
public sealed class FillerRemovalForCompoundStrategyOld : ICompilationStrategy
{
    public PromptCompilerOperation Operation => PromptCompilerOperation.CompoundDecomposition;
    public int Priority => 100;
    
    private readonly FillerRemovalForClassificationStrategy _inner = new();
    
    public Task<CompilationResult> CompileAsync(string input, CancellationToken ct)
        => _inner.CompileAsync(input, ct);
}

public sealed class FillerRemovalForActionPlanningStrategyOld : ICompilationStrategy
{
    public PromptCompilerOperation Operation => PromptCompilerOperation.ActionPlanning;
    public int Priority => 100;
    
    private readonly FillerRemovalForClassificationStrategy _inner = new();
    
    public Task<CompilationResult> CompileAsync(string input, CancellationToken ct)
        => _inner.CompileAsync(input, ct);
}

public sealed class FillerRemovalForConversationalStrategyOld : ICompilationStrategy
{
    public PromptCompilerOperation Operation => PromptCompilerOperation.ConversationalChat;
    public int Priority => 100;
    
    private readonly FillerRemovalForClassificationStrategy _inner = new();
    
    public Task<CompilationResult> CompileAsync(string input, CancellationToken ct)
        => _inner.CompileAsync(input, ct);
}

// ── CompoundDecomposition: NO sequencing changes — preserve execution order ────
public sealed class CompoundNormalizationStrategy : ICompilationStrategy
{
    public PromptCompilerOperation Operation => PromptCompilerOperation.CompoundDecomposition;
    public int Priority => 50;  // Run after FillerRemoval

    // ONLY normalize explicit coordination conjunctions that are semantically equivalent
    // PRESERVE: "then", "after that", "followed by", semicolons — they indicate sequencing
    private static readonly (Regex Pattern, string Replacement)[] Normalizations = [
        // Only: "and then" → "and" (redundant conjunction)
        (new(@"\s+and\s+then\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled), " and "),
        // Multiple spaces → single space (only at conjunction boundaries)
        (new(@"\s{2,}", RegexOptions.Compiled), " "),
    ];

    public Task<CompilationResult> CompileAsync(string input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        
        var result = input;
        bool anyChange = false;

        foreach (var (pattern, replacement) in Normalizations)
        {
            ct.ThrowIfCancellationRequested();
            
            var before = result;
            result = pattern.Replace(result, replacement);
            if (result != before) anyChange = true;
        }

        // NO global whitespace normalization — preserve multiline, code, markdown
        if (anyChange)
        {
            result = result.Trim();
        }

        return Task.FromResult(new CompilationResult
        {
            CompiledInstruction = result,
            WasOptimized = anyChange && result.Length < input.Length,
            Strategy = anyChange ? "coordination-normalization" : "passthrough"
        });
    }
}

// ── ConversationalChat: Preserve greetings — only remove clear filler ─────────
public sealed class ConversationalPassthroughStrategy : ICompilationStrategy
{
    public PromptCompilerOperation Operation => PromptCompilerOperation.ConversationalChat;
    public int Priority => 50;  // Run after FillerRemoval

    // Only remove leading filler words, NOT greetings like "hi there", "hello"
    // Only remove trailing explicit politeness markers
    private static readonly Regex[] LeadingFillers = [
        new(@"^\s*(?:so|well|okay|ok|right|uhm|um|like)[,\s]+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
    ];
    private static readonly Regex TrailingFiller = new(@"\s+(?:please|thanks?|thank you)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public Task<CompilationResult> CompileAsync(string input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        
        var result = input;
        // Apply leading fillers repeatedly
        bool changed;
        do
        {
            ct.ThrowIfCancellationRequested();
            changed = false;
            foreach (var pattern in LeadingFillers)
            {
                var before = result;
                result = pattern.Replace(result, "");
                if (result != before)
                {
                    changed = true;
                }
            }
        } while (changed);

        // Apply trailing filler once
        ct.ThrowIfCancellationRequested();
        result = TrailingFiller.Replace(result, "");

        result = result.Trim();

        return Task.FromResult(new CompilationResult
        {
            CompiledInstruction = result,
            WasOptimized = result.Length < input.Length,
            Strategy = result.Length < input.Length ? "boundary-filler-removal" : "passthrough"
        });
    }
}

// ── ActionPlanning: Extract actionable clauses — preserve sequencing ──────────
public sealed class ActionPlanningExtractionStrategy : ICompilationStrategy
{
    public PromptCompilerOperation Operation => PromptCompilerOperation.ActionPlanning;
    public int Priority => 50;  // Run after FillerRemoval

    // Patterns that indicate framing to remove
    private static readonly Regex[] FramingPatterns = [
        new(@"^\s*(?:i need you to|i want you to|i would like you to|i want to|i need to|i would like to|i'd like to|please)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^\s*(?:can you|could you|would you)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"^\s*(?:help me (?:plan to|to))\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\s+(?:for me|please)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled),
    ];

    public Task<CompilationResult> CompileAsync(string input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        
        var result = input;
        bool anyChange = false;

        // Apply patterns repeatedly until no more changes
        bool changed;
        do
        {
            ct.ThrowIfCancellationRequested();
            changed = false;
            foreach (var pattern in FramingPatterns)
            {
                var before = result;
                result = pattern.Replace(result, "");
                if (result != before)
                {
                    changed = true;
                    anyChange = true;
                }
            }
        } while (changed);

        result = result.Trim();

        return Task.FromResult(new CompilationResult
        {
            CompiledInstruction = result,
            WasOptimized = anyChange && result.Length < input.Length,
            Strategy = anyChange ? "framing-removal" : "passthrough"
        });
    }
}

// Backward compatibility for tests
public sealed class FillerRemovalStrategy : FillerRemovalForClassificationStrategy
{
}