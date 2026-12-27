using System.Text.RegularExpressions;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Contracts.Tasks;
using JARVIS.Contracts.Capabilities;

namespace JARVIS.Understanding;

/// <summary>
/// Detects and decomposes compound commands into sequential capability invocations.
/// Per ADR-041: Compound Command Sequential Execution.
/// 
/// Supported patterns:
/// - "open X and Y" → LaunchApplication(X) + action(Y)
/// - "do X then Y" → action(X) + action(Y)
/// - "X followed by Y" → action(X) + action(Y)
/// - "X, after that Y" → action(X) + action(Y)
/// 
/// Budget: ≤50ms per ADR-041 performance requirements.
/// </summary>
public static partial class CompoundCommandParser
{
    // Coordination keywords in order of specificity (most specific first)
    private static readonly string[] CoordinationKeywords =
    [
        " and then ",
        " followed by ",
        " after that ",
        " and after that ",
        " then ",
        " lekin ",
        " magar ",
        " लेकिन ",
        " मगर ",
        " but ",
        " and ",
        " also ",
        ", then ",
        ", and ",
    ];

    // Regex patterns for detecting compound structure
    private static readonly Regex CompoundPattern = new(
        @"(?:(?:open|launch|start|run)\s+\w+\s+(?:and|then)\s+)|" +  // "open X and ..."
        @"(?:(?:go|navigate)\s+to\s+\S+\s+(?:and|then)\s+)|" +       // "go to X and ..."
        @"(?:(?:find|search)\s+.+?\s+(?:and|then)\s+)|" +            // "find X and ..."
        @"(?:\w+\s+(?:and|then)\s+\w+)",                             // "X and Y"
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex Prohibition = new(
        @"\b(?:don['’]t|do\s+not|must\s+not|should\s+not|never|avoid)\s+\w",
        RegexOptions.CultureInvariant);
    private static readonly Regex ProhibitionPrefix = new(
        @"^(?:don['’]t|do\s+not|must\s+not|should\s+not|never|avoid)\s+", RegexOptions.CultureInvariant);
    private static readonly Regex ConditionalLimit = new(
        @"\b(?:unless|only\s+if|except)\b", RegexOptions.CultureInvariant);
    // "without opening it" is a constraint on this request's actions, not a condition on when to run them.
    private static readonly Regex WithoutConstraint = new(
        @"^(?:without|बिना)\s+(?<gerund>[a-zA-Z]+ing|[ऀ-ॿ]+)\b(?<rest>.*)$", Opt);
    private static readonly Regex LocalizedProhibition = new(
        @"(?:^|\s)(?:mat|मत)\s+\S|\b(?:don['’]t|do\s+not|must\s+not|should\s+not|never|avoid)\s+\w", Opt);
    private static readonly Regex StrongBoundary = new(
        @"(?:\s+(?:and\s+then|then|followed\s+by|after\s+that)\s+|[;.!?]\s+|,\s+)",
        RegexOptions.CultureInvariant);
    private const string StopPhrase = @"(?:stop|abort)(?:\s+the\s+(?:task|plan))?\s+if\s+(?:any\s+|a\s+)?(?:step|action)\s+fails|if\s+(?:(?:any\s+|a\s+)?(?:step|action)\s+fails|the\s+(?:previous|last)\s+(?:step|operation|action|command)\s+(?:failed|fails))\s*,?\s*(?:do\s+not\s+continue|stop|abort)";
    private const string OpeningPhrase = @"if\s+(?:opening|the\s+launch)\s+fails\s*,?\s*(?:do\s+not\s+continue|stop|abort)";
    private const string ContinuePhrase = @"(?:complete|continue(?:\s+with)?)\s+(?:the\s+)?(?:remaining\s+)?independent\s+(?:steps|actions|tasks)\s+even\s+if\s+(?:one|a\s+(?:step|action))\s+fails|skip\s+dependent\s+(?:steps|actions|tasks)\s+if\s+(?:a\s+)?prerequisite\s+fails";
    private static readonly Regex FailureInstructionSuffix = new(
        @"(?:\s*[.!;,]\s*(?:(?:and|but|then)\s+)?|\s+(?:and|but|then)\s+)(?:(?<stop>" + StopPhrase +
        @")|(?<opening>" + OpeningPhrase + @")|(?<continue>" + ContinuePhrase + @"))\s*[.!?]*\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FailureInstructionBody = new(
        @"\b(?:" + StopPhrase + "|" + OpeningPhrase + "|" + ContinuePhrase + @")\s*[.!?]*\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static (string Actions, StepFailurePolicy Policy, bool OpeningOnly)? ReadFailureInstruction(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = FailureInstructionSuffix.Match(text);
        if (!match.Success || ReminderCommandParser.IsCreate(text) ||
            !FailureInstructionBody.IsMatch(Prepare(text, []))) return null;
        var policy = match.Groups["continue"].Success
            ? StepFailurePolicy.ContinueOnFailure : StepFailurePolicy.StopOnFailure;
        return (text[..match.Index].TrimEnd(), policy, match.Groups["opening"].Success);
    }

    public static bool HasExplicitProhibition(string text)
    {
        if (ReminderCommandParser.IsCreate(text) || SettingsCommandParser.Timeout(text) is not null)
            return false;
        return Prohibition.IsMatch(MaskQuotedArguments(text).ToLowerInvariant());
    }

    public static bool RequestsStopOnFailure(string text) =>
        ReadFailureInstruction(text) is { Policy: StepFailurePolicy.StopOnFailure, OpeningOnly: false };

    public static bool HasConditionalLimit(string text) =>
        !ReminderCommandParser.IsCreate(text) &&
        DriveRequestParser.TryParse(text) is null &&
        ConditionalLimit.IsMatch(MaskQuotedArguments(text).ToLowerInvariant());

    internal static string MaskQuotedArguments(string text) =>
        Regex.Replace(text, @"(?<!\w)(?:""[^""]*""|'[^']*'|‘[^’]*’|“[^”]*”)", " value ");

    public static string? ProhibitedActionText(string clause)
    {
        if (string.IsNullOrWhiteSpace(clause)) return null;
        var trimmed = clause.Trim();
        var lower = trimmed.ToLowerInvariant();
        if (ProhibitionPrefix.IsMatch(lower) && SettingsCommandParser.Timeout(clause) is null)
            return ProhibitionPrefix.Replace(lower, "", 1).TrimEnd('.', '!', '?', '।');
        var hindi = HindiProhibitionClause.Match(trimmed);
        if (hindi.Success && SettingsCommandParser.Timeout(clause) is null)
            return HindiVerbToEnglish(hindi.Groups["verb"].Value, hindi.Groups["object"].Value.Trim());
        var without = WithoutConstraint.Match(trimmed);
        if (without.Success)
            return (ConvertGerund(without.Groups["gerund"].Value) + without.Groups["rest"].Value).Trim().TrimEnd('.', '!', '?', '।');
        return null;
    }

    private static readonly Regex HindiProhibitionClause = new(
        @"^(?:please\s+|abhi\s+)?(?<object>[^""',]+?)\s+(?:mat|मत)\s+(?<verb>kholo|kholna|kholiye|chalao|chalana|band\s+karo|band\s+karna|karo|karna|kariye|hatao|hatana|bhejo|bhejna|bajao|bajana|likho|likhna|chhedo|badlo|badalna|delete\s+karo|start\s+karo|खोलो|खोलना|चलाओ|चलाना|बंद\s+करो|बंद\s+करना|करो|करना|हटाओ|हटाना|भेजो|भेजना|बजाओ|बजाना|लिखो|लिखना|बदलो)\s*[.!।]*$", Opt);

    private static string HindiVerbToEnglish(string verb, string target)
    {
        var v = verb.ToLowerInvariant();
        if (v.StartsWith("khol", StringComparison.Ordinal) || v.StartsWith("खोल", StringComparison.Ordinal)) return $"open {target}";
        if (v.StartsWith("chala", StringComparison.Ordinal) || v.StartsWith("चला", StringComparison.Ordinal) || v.StartsWith("start", StringComparison.Ordinal)) return $"launch {target}";
        if (v.StartsWith("band", StringComparison.Ordinal) || v.StartsWith("बंद", StringComparison.Ordinal)) return $"close {target}";
        if (v.StartsWith("delete", StringComparison.Ordinal)) return $"delete {target}";
        return $"change {target}";
    }

    public static DeterministicMatch? MatchProhibitedAction(string clause)
    {
        if (ProhibitedActionText(clause) is not { } action) return null;
        if (Regex.IsMatch(action, @"^(?:save|store|keep|remember)\b.+\bin memory[.!?]*$|^remember\s+(?:it|that|this)[.!?]*$", Opt))
            return new DeterministicMatch("CreateQuickNote", JARVIS.Contracts.Capabilities.CapabilityId.CreateQuickNote, new());
        if (Regex.IsMatch(action, @"^cancel\s+(?:it|them|any reminders?|all reminders?)[.!?]*$", Opt))
            return new DeterministicMatch("CancelSchedule", JARVIS.Contracts.Capabilities.CapabilityId.CancelSchedule, new());
        return DeterministicCommandMatcher.TryMatch(action);
    }

    public static bool HasUnrepresentedBoundary(string text)
    {
        if (YouTubeCommandParser.IsMatch(text) || BrowserCommandParser.IsMatch(text) ||
            ReminderCommandParser.IsCreate(text) || DriveRequestParser.TryParse(text) is not null)
            return false;
        // "for this session, remember ..." is one request: its comma ends the lifetime, not a clause.
        var normalized = Prepare(DeterministicCommandMatcher.LeadingTemporaryMemory.Replace(
            DeterministicCommandMatcher.PlainRememberScope(text), ""), []);
        return StrongBoundary.Split(normalized).Skip(1).Any(LooksLikeClause) ||
               normalized.Split(CoordinationKeywords, StringSplitOptions.TrimEntries).Skip(1).Any(LooksLikeClause);
    }

    public static bool CanRepresentLocally(string segment, IEnumerable<string> earlierClauses) =>
        ConditionalCommand.TryParse(segment) is null &&
        (TryParseWait(segment) is not null || ProhibitedActionText(segment) is not null ||
            DeterministicCommandMatcher.TryMatch(segment) is not null || SegmentReference.IsCommand(segment) ||
            ConditionalCommand.TryParseConditionQuery(segment) is not null ||
            PronounResolver.CanMatchWithEarlierTarget(segment, earlierClauses
                .Select(clause => DeterministicCommandMatcher.TryMatch(clause))
                .OfType<DeterministicMatch>().SelectMany(match => match.Entities.Values.OfType<string>())));

    /// <summary>
    /// Detects if input contains a compound command with multiple intentions.
    /// Fast path: ≤10ms for common patterns.
    /// </summary>
    public static bool IsCompoundCommand(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        // "if it is raining, open the calculator and tell me the time" is one conditional request.
        if (ConditionalCommand.TryParse(text) is not null)
            return false;

        // A drive-scoped disk request ("C and D drive storage", "all drives except C") is one command,
        // even when its drive list contains a conjunction.
        if (DriveRequestParser.TryParse(text) is not null)
            return false;

        // "restart spotify" = "close spotify, then open spotify"
        if (RestartAppParser.TryGetApp(text) is not null)
            return true;

        if (InformationTopics.List(text) is not null)
            return true;

        // "open brave and search youtube for X and play it" is ONE action (a YouTube search in
        // Brave); split into steps it lost the query and the browser.
        if (YouTubeCommandParser.IsMatch(text) || BrowserCommandParser.IsMatch(text))
            return false;

        // "remind me to buy eggs and milk at 5 pm" is one reminder; its message may contain "and".
        if (ReminderCommandParser.IsCreate(text))
            return false;

        // Text being typed is not split: "type milk, eggs and bread" is one step.
        var normalized = Prepare(text, new List<string>());
        if ((Prohibition.IsMatch(normalized) || LocalizedProhibition.IsMatch(normalized) || WithoutConstraint.IsMatch(text.Trim())) &&
            TrySplit(text) is not null)
            return true;

        // Quick keyword check first (fastest path)
        foreach (var keyword in CoordinationKeywords)
        {
            if (normalized.Contains(keyword))
            {
                // Verify it's not a false positive (e.g., "rock and roll")
                // by checking for action words before/after the keyword
                if (ContainsActionContext(normalized, keyword))
                    return true;
                
                // Also handle comma-separated lists with implicit action continuation
                // e.g., "open notepad, calculator and chrome" - first segment has action verb
                // and contains comma, second segment continues the action
                if (keyword == " and " && HasImplicitActionContinuation(normalized, keyword))
                    return true;
            }
        }

        // Fallback to regex pattern matching (slower but comprehensive)
        return CompoundPattern.IsMatch(normalized);
    }

    /// <summary>
    /// Checks for comma-separated lists where the action verb from the first part
    /// implicitly continues to subsequent items.
    /// e.g., "open notepad, calculator and chrome" - "open" applies to all three.
    /// </summary>
    private static bool HasImplicitActionContinuation(string normalized, string keyword)
    {
        var index = normalized.IndexOf(keyword, StringComparison.Ordinal);
        if (index < 0) return false;

        var before = normalized[..index].Trim();
        var after = normalized[(index + keyword.Length)..].Trim();

        // First part must start with an action verb
        if (!StartsWithActionVerb(before))
            return false;

        // First part should contain a comma (suggesting a list)
        if (!before.Contains(", "))
            return false;

        // Second part should NOT start with an action verb (implicit continuation)
        if (StartsWithActionVerb(after))
            return false;

        return true;
    }

    /// <summary>
    /// Splits a compound command into its sequential text segments.
    /// Pure, stateless, synchronous text-only splitter: it does NOT classify
    /// segments and does NOT call <see cref="DeterministicCommandMatcher"/>.
    /// Classification (deterministic fast path, pronoun resolution, AI intent)
    /// happens just-in-time per segment in the orchestrator, so entity tracking
    /// from segment N is visible to segment N+1's pronoun resolution (resolves OS-9).
    ///
    /// Splitting only ever happens on a conjunction keyword (optionally
    /// comma-prefixed: ", then ", ", and "). A bare comma is never a splitter,
    /// so "open file, my notes" returns null. Returns a <see cref="CompoundSplit"/>
    /// only when 2-5 segments result, else null.
    /// 
    /// Handles comma-separated lists with implicit action continuation:
    /// "open notepad, calculator and chrome" -> ["open notepad", "open calculator", "open chrome"]
    /// </summary>
    public static CompoundSplit? TrySplitActionable(string text)
    {
        var command = Regex.Replace(text.TrimStart(), @"^(?:(?:hey|okay|ok|wake up)\s+)?jarvis,\s*",
            string.Empty, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var split = TrySplit(command);
        return split is not null && split.Segments.Any(segment =>
            DeterministicCommandMatcher.TryMatch(segment) is not null)
            ? split : null;
    }

    // "read the file. If the previous operation failed, stop. Open Calculator."
    private static readonly Regex StopBetweenSteps = new(
        @"^(?<before>.+?)\s*(?:[.;,]|\s(?:and|but))\s*(?:then\s+)?if\s+(?:that|this|it|the\s+(?:previous|last)\s+(?:step|operation|action|command))\s+(?:has\s+)?(?:failed|fails)\s*,?\s*(?:then\s+)?(?:stop|abort|do\s+not\s+continue)\s*[.;,]\s*(?:(?:otherwise|else|if\s+not|then|and)\b\s*,?\s*)?(?<after>\S.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static CompoundSplit? SplitWithStop(string text)
    {
        if (ReminderCommandParser.IsCreate(text)) return null;
        var match = StopBetweenSteps.Match(text);
        // The same words inside quotes are text to keep, not an instruction.
        if (!match.Success || !StopBetweenSteps.IsMatch(MaskQuotedArguments(text))) return null;
        string[] Steps(string part) => SplitActions(part)?.Segments.ToArray() ?? [CleanSegment(part)];
        var before = Steps(match.Groups["before"].Value);
        var all = before.Concat(Steps(match.Groups["after"].Value)).Where(step => step.Length > 0).ToArray();
        return all.Length is < 2 or > 5 ? null : new CompoundSplit
        {
            Segments = all, CoordinationType = "then",
            FailurePolicy = StepFailurePolicy.StopOnFailure, FailurePolicyStep = before.Length - 1
        };
    }

    public static CompoundSplit? TrySplit(string text)
    {
        if (SplitWithStop(text) is { } stopping) return stopping;
        var instruction = ReadFailureInstruction(text);
        var split = SplitActions(instruction?.Actions ?? text);
        if (split is null || instruction is not { } policy) return split;
        if (!policy.OpeningOnly) return split with { FailurePolicy = policy.Policy };

        var launches = split.Segments.Select((segment, index) =>
            DeterministicCommandMatcher.TryMatch(segment)?.CapabilityId == CapabilityId.LaunchApplication ? index : -1)
            .Where(index => index >= 0).ToArray();
        return launches.Length == 1
            ? split with { FailurePolicy = policy.Policy, FailurePolicyStep = launches[0] }
            : null;
    }

    private static CompoundSplit? SplitActions(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || ConditionalCommand.TryParse(text) is not null)
            return null;

        if (DriveRequestParser.TryParse(text) is not null)
            return null;

        // "the time, the date and how much memory is free": every reading is a step of its own.
        if (InformationTopics.List(text) is { } readings)
            return new CompoundSplit { Segments = readings, CoordinationType = "and" };

        // "tell me the time without launching anything": the constraint is its own clause.
        if (SplitWithoutConstraint(text) is { } constrained)
            return constrained;

        var normalized = text.ToLowerInvariant().Trim();

        // "restart spotify" = "close spotify, then open spotify"
        if (RestartAppParser.TryGetApp(text) is { } restartApp)
            return new CompoundSplit { Segments = [$"close {restartApp}", $"open {restartApp}"], CoordinationType = "then" };

        if (ReminderCommandParser.TryParse(text) is { IntentName: "CancelSchedule" } cancellation &&
            cancellation.Entities.ContainsKey("scopeUnclear"))
            return null;

        if (YouTubeCommandParser.IsMatch(text) || BrowserCommandParser.IsMatch(text) || ReminderCommandParser.IsCreate(text))
            return null;

        // Typed text is masked (kept whole, in its original case) and restored at the end.
        var typed = new List<string>();
        normalized = Prepare(text, typed);

        string? detectedKeyword = null;
        string[] segments = Array.Empty<string>();

        // Split by the first detected coordination keyword (most-specific-first).
        // Split on the normalized (lowercase) copy so that mixed-case conjunctions
        // such as "Open Chrome AND Go To Google" produce the same segments as their
        // all-lowercase equivalents. Segments will be lowercase strings, which is
        // harmless because ClassifyAsync normalises input internally.
        foreach (var keyword in CoordinationKeywords)
        {
            if (normalized.Contains(keyword))
            {
                detectedKeyword = keyword.Trim();
                segments = normalized.Split(new[] { keyword }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (segments.Length >= 2)
                    break;
            }
        }

        // A segment may itself be compound with a lower-priority keyword:
        // "set volume to 30 and brightness to 60 and then tell me the time" splits on
        // " and then " first; its left part still holds two commands joined by " and ".
        // "open notepad, after that type hello" left "open notepad," and "also open calculator"
        // became "open also open calculator": drop joining words and stray punctuation.
        segments = segments.Select(CleanSegment).Where(s => s.Length > 0).ToArray();

        if (segments.Length >= 2)
            segments = segments.SelectMany(SplitNestedSegment).Select(CleanSegment).Where(s => s.Length > 0).ToArray();
        segments = segments.SelectMany(SplitCommaClauses).Select(CleanSegment).Where(s => s.Length > 0).ToArray();

        // ADR-041: compound commands are 2-5 segments
        if (segments.Length < 2 || segments.Length > 5)
            return null;

        // Post-process: handle comma-separated lists with implicit action continuation
        // e.g., "open notepad, calculator and chrome" -> split on " and " gives
        // ["open notepad, calculator", "chrome"] -> expand to 3 segments with "open " prepended
        var expandedSegments = ExpandCommaSeparatedLists(segments);

        // "open chrome and search for X then open notepad": the browser and its search are one step.
        expandedSegments = MergeBrowserSteps(expandedSegments);
        expandedSegments = RestoreCase(expandedSegments, text);
        expandedSegments = RestoreTypedText(expandedSegments, typed);

        // Validate final segment count (2-5 per ADR-041)
        if (expandedSegments.Length < 2 || expandedSegments.Length > 5)
            return null;

        return new CompoundSplit
        {
            Segments = expandedSegments,
            CoordinationType = detectedKeyword ?? "and"
        };
    }

    /// <summary>A comma between two complete clauses is a boundary; a comma naming one item is not.</summary>
    private static IEnumerable<string> SplitCommaClauses(string segment)
    {
        if (!segment.Contains(", ", StringComparison.Ordinal) || segment.Contains(TypedMark) ||
            ConditionalCommand.TryParse(segment) is not null)
        {
            yield return segment;
            yield break;
        }
        var items = segment.Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var allClauses = items.Length >= 2 && items.All(item =>
        {
            var cleaned = CleanSegment(item);
            return cleaned.Length > 0 && (DeterministicCommandMatcher.TryMatch(cleaned) is not null ||
                SegmentReference.IsCommand(cleaned) ||
                ConditionalCommand.TryParseConditionQuery(cleaned) is not null);
        });
        if (!allClauses) { yield return segment; yield break; }
        foreach (var item in items) yield return item;
    }

    private static readonly System.Text.RegularExpressions.Regex _parameterContinuation =
        new(@"^[a-z]+(?: [a-z]+)? to \S+$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Splits one segment again on " then " / " and " when the right-hand side is a command
    /// of its own (starts with an action verb) or a parameter continuation of a set/change
    /// command ("set volume to 30 and brightness to 60"). Leaves "salt and pepper" intact.
    /// </summary>
    private static IEnumerable<string> SplitNestedSegment(string segment)
    {
        foreach (var keyword in new[] { ", then ", " then ", ", and ", " and ", ", but ", " but " })
        {
            for (var idx = segment.IndexOf(keyword, StringComparison.Ordinal); idx >= 0;
                idx = segment.IndexOf(keyword, idx + keyword.Length, StringComparison.Ordinal))
            {
                var left = segment[..idx].Trim();
                var right = segment[(idx + keyword.Length)..].Trim();
                if (left.Length == 0 || right.Length == 0) continue;

                var firstWord = right.Split(' ', 2)[0];
                var isCommand = StartsWithActionVerb(right + " ") || _clauseStarters.Contains(firstWord) ||
                                right.StartsWith("don't ", StringComparison.Ordinal) ||
                                right.StartsWith("don’t ", StringComparison.Ordinal) ||
                                right.StartsWith("do not ", StringComparison.Ordinal) ||
                                right.StartsWith("never ", StringComparison.Ordinal);
                var isParameterList = _parameterContinuation.IsMatch(right) &&
                    (left.StartsWith("set ", StringComparison.Ordinal) ||
                     left.StartsWith("change ", StringComparison.Ordinal) ||
                     left.StartsWith("adjust ", StringComparison.Ordinal) ||
                     left.StartsWith("turn ", StringComparison.Ordinal));
                // "open notepad and calculator then close notepad": the left part is a list of apps.
                var isListItem = _listVerb.IsMatch(left) && IsBareObject(right);
                if (!isCommand && !isParameterList && !isListItem) continue;

                return SplitNestedSegment(left).Concat(SplitNestedSegment(right));
            }
        }
        return new[] { segment };
    }

    // Words that open a full clause of their own; such an item never inherits the
    // previous segment's verb ("… and then tell me the time" must not become "set tell me the time").
    private static readonly HashSet<string> _clauseStarters = new(StringComparer.Ordinal)
    {
        "tell", "give", "check", "get", "let", "say", "what", "what's", "how", "is", "are",
        "do", "does", "can", "could", "please", "i", "send", "write", "summarize", "explain"
    };

    /// <summary>
    /// Expands comma-separated lists within segments by prepending the action verb
    /// from the first segment to subsequent items that lack an action verb.
    /// "open notepad, calculator" -> ["open notepad", "open calculator"]
    /// "open chrome and go to google" -> unchanged (second segment has action verb)
    /// "open notepad but don't open calculator" -> ["open notepad", "don't open calculator"] (negation preserved)
    /// </summary>
    private static string[] ExpandCommaSeparatedLists(string[] segments)
    {
        // A bare item takes the verb of the step before it, not of the first step:
        // "close notepad and open calculator and paint" → "open paint" (was "close paint").
        if (string.IsNullOrEmpty(ExtractActionVerb(segments[0].Trim())) &&
            !segments.Skip(1).Any(s => ExtractActionVerb(s.Trim()).Length > 0))
            return segments; // No action verb anywhere, return as-is

        var result = new List<string>();
        var lastVerb = string.Empty;

        // Process ALL segments including the first one
        for (int i = 0; i < segments.Length; i++)
        {
            var segment = segments[i].Trim();

            // "if X, do Y" is one request: its comma separates the condition from the action, not a list.
            if (ConditionalCommand.TryParse(segment) is not null)
            {
                result.Add(segment);
                lastVerb = string.Empty;
                continue;
            }

            // Split this segment on comma-separated items
            var items = segment.Split(new[] { ", " }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (var item in items)
            {
                var trimmedItem = CleanSegment(item);
                if (trimmedItem.Length == 0) continue;
                // If item doesn't start with an action verb AND is not a negated command, prepend the action verb
                // Only a bare object ("calculator", "brightness to 60") inherits the verb; a
                // full clause ("tell me the time") is a command of its own.
                if (lastVerb.Length > 0 && IsBareObject(trimmedItem) && !ContainsNegationPattern(trimmedItem))
                {
                    result.Add($"{lastVerb} {trimmedItem}");
                }
                else
                {
                    result.Add(trimmedItem);
                    var verb = ExtractActionVerb(trimmedItem);
                    if (verb.Length > 0) lastVerb = verb;
                    // "open notepad, tell me the time, the date": "the date" is not something to open.
                    else if (StartsWithActionVerb(trimmedItem + " ") ||
                             _clauseStarters.Contains(trimmedItem.Split(' ', 2)[0])) lastVerb = string.Empty;
                }
            }
        }

        return result.ToArray();
    }

    /// <summary>A bare object ("calculator", "night light", "brightness to 60") with no verb of its own.</summary>
    private static bool IsBareObject(string item)
    {
        var words = item.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length is > 0 and <= 3 && !_clauseStarters.Contains(words[0]) &&
               !StartsWithActionVerb(item + " ") && !item.Contains(TypedMark) && !SegmentReference.IsCommand(item);
    }

    // Verbs whose object can be a list: "open notepad and calculator", "turn on wifi and bluetooth".
    private static readonly Regex _listVerb = new(
        @"^(?:open|launch|start|run|close|quit|exit|kill|minimize|maximize|turn\s+on|turn\s+off|switch\s+on|switch\s+off|enable|disable)\s",
        RegexOptions.Compiled);

    /// <summary>
    /// Checks if text contains a negation pattern that should not have an action verb prepended.
    /// </summary>
    private static bool ContainsNegationPattern(string text)
    {
        var lower = text.ToLowerInvariant();
        var negationPatterns = new[]
        {
            "don't ", "do not ", "never ",
            "don't open", "do not open", "never open",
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
            "don't disable", "do not disable", "never disable",
        };
        
        foreach (var pattern in negationPatterns)
        {
            if (lower.Contains(pattern))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Extracts the action verb phrase from the start of a segment.
    /// e.g., "open notepad" -> "open", "go to google.com" -> "go to"
    /// </summary>
    private static string ExtractActionVerb(string segment)
    {
        var actionVerbs = new[]
        {
            // Two-word verbs first: "turn on wifi and bluetooth" → "turn on bluetooth".
            "turn on ", "turn off ", "switch on ", "switch off ", "enable ", "disable ", "kill ",
            "open ", "launch ", "start ", "run ",
            "close ", "quit ", "exit ",
            "maximize ", "minimize ", "restore ", "focus ",
            "go to ", "navigate to ", "browse to ", "visit ",
            "find ", "search ", "locate ", "look for ",
            "create ", "make ", "new ",
            "delete ", "remove ",
            "set ", "change ", "adjust ",
            "mute ", "unmute ", "silence ",
            "play ", "pause ", "stop ",
            "take ", "capture ",
            "show ", "hide ", "display ",
            "copy ", "move ", "rename ",
            "read ", "write ", "save ", "load ",
            "type ", "click ", "press ",
            "remind ",
        };

        foreach (var verb in actionVerbs)
        {
            if (segment.StartsWith(verb, StringComparison.Ordinal))
                return verb.Trim();
        }

        return string.Empty;
    }

    /// <summary>
    /// Checks if a segment starts with a known action verb.
    /// </summary>
    // Verbs that start a command of their own (each ends with a space).
    internal static readonly string[] ActionVerbs =
        {
            "open ", "launch ", "start ", "run ",
            "close ", "quit ", "exit ",
            "maximize ", "minimize ", "restore ", "focus ", "bring ",
            "go to ", "navigate to ", "browse to ", "visit ",
            "find ", "search ", "locate ", "look for ",
            "create ", "make ", "new ",
            "delete ", "remove ",
            "set ", "change ", "adjust ",
            "mute ", "unmute ", "silence ",
            "play ", "pause ", "stop ",
            "take ", "capture ",
            "show ", "hide ", "display ",
            "copy ", "move ", "rename ",
            "read ", "write ", "save ", "load ",
            "type ", "click ", "press ",
            "remind ",
            // System-control verbs: "show desktop and lock the computer" must keep "lock the
            // computer" as its own command (it became "show lock the computer").
            "lock ", "unlock ", "restart ", "reboot ", "shut down ", "shutdown ", "sleep ",
            "hibernate ", "turn ", "switch ", "snap ", "scroll ", "kill ", "terminate ",
            "resume ", "skip ", "increase ", "decrease ", "lower ", "raise ", "enable ",
            "disable ", "toggle ", "tile ", "cascade ", "arrange ", "empty ", "hit ",
            // Short follow-ups that otherwise inherited the first verb ("open downloads and sort by
            // date" became "open sort by date", "… and go back" became "open go back").
            "sort ", "go ", "refresh ", "reload ", "select ", "paste ", "undo ", "redo ", "zoom ", "print ",
            // "open notepad then wait 2 seconds and type hello" became "open wait 2 seconds".
            "wait ",
        };

    internal static bool StartsWithActionVerb(string segment)
    {
        foreach (var verb in ActionVerbs)
        {
            if (segment.StartsWith(verb, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    // ── Preparation: normalised text with typed text masked ──────────────────────

    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    // Marks a masked piece of typed text: "\u0001<n>\u0001".
    private const char TypedMark = '\u0001';
    private static readonly Regex TypedPlaceholder = new("\u0001(\\d+)\u0001", RegexOptions.Compiled);

    private static readonly string VerbAlternation = string.Join("|",
        ActionVerbs.Select(v => Regex.Escape(v.Trim()).Replace("\\ ", "\\s+")).OrderByDescending(v => v.Length));

    // "type milk, eggs and bread and then press enter": the typed text runs until a joining word
    // (or comma) followed by another command, or to the end. Quoted text is taken as it is.
    private static readonly Regex TypedText = new(
        @"(?<=^|[\s,;])(?<v>type(?:\s+out)?|write)(?:\s+|(?=:))(?<t>(?:exactly\s*)?:.+$|""[^""]*""|'[^']*'|.+?)" +
        @"(?=\s*[,;]\s*(?:(?:and\s+then|and|then|after\s+that)\s+)?(?:" + VerbAlternation + @"|don['’]t|do not|never)(?:\s|$)" +
        @"|[.!]\s+(?=(?:(?:and\s+)?then\s|after\s+that\s|afterwards\s|finally\s))|\s+(?:and\s+then|and|then|after\s+that|followed\s+by|but)\s+(?:" + VerbAlternation + @"|don['’]t|do not|never)(?:\s|$)" +
        @"|\s*$)", Opt | RegexOptions.Singleline);

    // Preserve conjunctions inside explicit web searches until the next command.
    private static readonly Regex OnlineSearchText = new(
        @"(?<=^|[\s,])(?<lead>search\s+(?:online|the\s+web)\s+for)\s+(?<query>.+?)" +
        @"(?=(?:\s*,\s*|\s+(?:and(?:\s+then)?|then|after\s+that|followed\s+by|but)\s+)" +
        @"(?:" + VerbAlternation + @"|tell|give|what|don['’]t)(?:\s|$)|\s*$)", Opt);

    /// <summary>
    /// Lower-cased, normalised text with each piece of typed text replaced by a placeholder
    /// (kept in <paramref name="typed"/> in its original case).
    /// </summary>
    internal static string MaskLiteralArguments(string text) => Prepare(text, []);

    internal static string NormalizeCommandWhitespace(string text)
    {
        var literals = new List<string>();
        var masked = TypedText.Replace(text, match =>
        {
            literals.Add(match.Groups["t"].Value);
            return $"{match.Groups["v"].Value} {TypedMark}{literals.Count - 1}{TypedMark}";
        });
        var normalized = Regex.Replace(masked, @"\s+", " ");
        return literals.Count == 0 ? normalized :
            TypedPlaceholder.Replace(normalized, match => literals[int.Parse(match.Groups[1].Value)]);
    }

    private static string Prepare(string text, List<string> typed)
    {
        // Hold quoted arguments before normalizing separators and casing.
        var t = Regex.Replace(text, @"(?<!\w)(?:""[^""]*""|'[^']*'|‘[^’]*’|“[^”]*”)", m =>
        {
            typed.Add(m.Value);
            return $"{TypedMark}{typed.Count - 1}{TypedMark}";
        });
        t = TypedText.Replace(t, m =>
        {
            typed.Add(TypedPlaceholder.Replace(m.Groups["t"].Value, p => typed[int.Parse(p.Groups[1].Value)]));
            return m.Groups["v"].Value + " " + TypedMark + (typed.Count - 1) + TypedMark;
        });
        t = Normalize(t);
        t = OnlineSearchText.Replace(t, m =>
        {
            typed.Add(TypedPlaceholder.Replace(m.Groups["query"].Value, p => typed[int.Parse(p.Groups[1].Value)]));
            return $"{m.Groups["lead"].Value} {TypedMark}{typed.Count - 1}{TypedMark}";
        });
        t = Regex.Replace(t, @"(?<=search for )([\w.-]+)(?= file\b)", m =>
        {
            typed.Add(m.Value);
            return $"{TypedMark}{typed.Count - 1}{TypedMark}";
        }, Opt);
        return t.ToLowerInvariant();
    }

    /// <summary>
    /// Joining words and punctuation people use between steps: "first open notepad then …",
    /// "open notepad; type hello", "open notepad. Then type hello", "… and also open calculator".
    /// </summary>
    private static readonly Regex ConditionalLead = new(
        @"(?:^|\b(?:and|then|otherwise)\b|[,;])\s*(?:(?:hey|ok|okay)\s+)?(?:jarvis[,\s]+)?(?:(?:please|can\s+you|could\s+you|would\s+you|zara)\s+)*(?:if|unless|agar|अगर|यदि)\s", Opt);

    internal static string Normalize(string text)
    {
        var t = StripDiscourseMarkers(text.Trim(), out _);
        t = RewriteOrderingPrefix(t);
        t = Regex.Replace(t, @"\s+", " ");
        t = Regex.Replace(t, @"^(?:please\s+)?first(?:ly)?\s*,?\s+(?=\S)", "", Opt);
        t = Regex.Replace(t, @"\s*;\s*(?=\S)", " then ", Opt);
        t = Regex.Replace(t, @"\b(then|after\s+that|afterwards)\s*,\s*", "$1 ", Opt);
        t = Regex.Replace(t, @"[.!]\s+(?=(?:and\s+)?then\s|after\s+that\s|afterwards\s|finally\s)", " ", Opt);
        t = Regex.Replace(t, @"(?<=\w)[.!]\s+(?=(?:" + VerbAlternation + @")\s)", " then ", Opt);
        t = Regex.Replace(t, @"(?:[.!?।]\s+|\s+)(?:aur|और|phir|फिर)\s+(?=\S)", match =>
        {
            var following = t[(match.Index + match.Length)..];
            return LooksLikeClause(following) ? " and " : match.Value;
        }, Opt);
        t = Regex.Replace(t, @"[.!?।]\s+(?:(?:now|ab|अब)\s+)?(?=\S)", match =>
        {
            var following = t[(match.Index + match.Length)..];
            return LooksLikeClause(following) ? " then " : match.Value;
        }, Opt);
        t = Regex.Replace(t, @",\s+just\s+(?=\S)", match =>
            StartsWithActionVerb(t[(match.Index + match.Length)..].ToLowerInvariant()) ? " and " : match.Value, Opt);
        t = Regex.Replace(t, @"\band\s+also\s+", "and ", Opt);
        // "open notepad, type hello": a comma followed by another command joins two steps.
        // "if X, do Y": the comma ends the condition, so it must stay with its action.
        t = Regex.Replace(t, @"\s*,\s*(?=(?:" + VerbAlternation + @"|tell\s+me\s+(?:the|what)|check\s+the)\s)", match =>
            ConditionalLead.IsMatch(t[..match.Index]) ? match.Value : " and ", Opt);
        t = Regex.Replace(t, @"(?:,\s*(?:and\s+)?(?:finally|afterwards|next)|\s+(?:and\s+)?(?:finally|afterwards))\s*,?\s+(?=(?:" + VerbAlternation + @")\s)",
            " and then ", Opt);
        return t;
    }

    private static bool LooksLikeClause(string text)
    {
        var cleaned = StripDiscourseMarkers(text, out _);
        var lower = cleaned.ToLowerInvariant().Trim();
        if (lower.Length == 0) return false;
        return StartsWithActionVerb(lower) || _clauseStarters.Contains(lower.Split(' ', 2)[0]) ||
               ProhibitionPrefix.IsMatch(lower) || LocalizedProhibition.IsMatch(lower) ||
               DeterministicCommandMatcher.TryMatch(cleaned) is not null ||
               SegmentReference.IsCommand(cleaned) || ConditionalCommand.TryParseConditionQuery(cleaned) is not null;
    }

    private static readonly Regex LeadingJoin = new(
        @"^(?:(?:and\s+then|and|also|then|after\s+that|afterwards|finally)\b\s*,?\s*|next\s*,\s*|(?:just|actually|please|sorry|kindly)\b\s*,?\s*)", Opt);

    /// <summary>"open notepad," → "open notepad"; "also open calculator" → "open calculator".</summary>
    private static string CleanSegment(string segment)
    {
        var s = segment.Trim().Trim(',', '.', ';', ':', '!', ' ');
        string before;
        do { before = s; s = LeadingJoin.Replace(s, "").Trim().Trim(',', '.', ';', ':', '!', ' '); }
        while (s != before);
        return s;
    }

    private static readonly Regex OpenBrowserOnly = new(
        @"^(?:open|launch|start|use)\s+(?:the\s+)?(?:brave|(?:google\s+)?chrome|(?:mozilla\s+)?firefox|(?:microsoft\s+)?edge|opera)(?:\s+browser)?$",
        Opt);

    /// <summary>
    /// "open chrome" + "search for weather" → "open chrome and search for weather" (a Google search
    /// in Chrome, not a weather lookup); "go to youtube.com" + "search for lofi" → one YouTube search.
    /// </summary>
    private static string[] MergeBrowserSteps(string[] segments)
    {
        var result = new List<string>();
        for (int i = 0; i < segments.Length; i++)
        {
            var merged = false;
            if (OpenBrowserOnly.IsMatch(segments[i]) || segments[i].Contains("youtube", StringComparison.Ordinal))
            {
                for (int take = Math.Min(2, segments.Length - 1 - i); take >= 1 && !merged; take--)
                {
                    var joined = string.Join(" and ", segments.Skip(i).Take(take + 1));
                    if (joined.Contains(TypedMark)) continue;
                    if (YouTubeCommandParser.IsMatch(joined) || BrowserCommandParser.IsMatch(joined))
                    {
                        result.Add(joined);
                        i += take;
                        merged = true;
                    }
                }
            }
            if (!merged) result.Add(segments[i]);
        }
        return result.ToArray();
    }

    private static readonly Regex OpensSomething = new(
        @"^(?:open|launch|start|run|switch\s+to|focus|go\s+to)\s", Opt);
    // "write a shopping list", "write me a poem" ask for content; "write hello" is text to type.
    private static readonly Regex DescribedContent = new(
        @"^(?:a|an|me|some|about|down|my|the|something|anything|your)\b", Opt);
    private static readonly Regex WhereToType = new(
        @"\s+(?:in|into)\s+(?:it|there|that|this|the\s+(?:file|document|note|window))$", Opt);

    /// <summary>
    /// Puts the typed text back (original case); after opening an app, "write hello" is "type hello";
    /// "type hello in it" → "type hello".
    /// </summary>
    private static readonly Regex CaseToken = new(@"[\p{L}\p{N}][\p{L}\p{N}_.'-]*", RegexOptions.Compiled);

    /// <summary>
    /// Splitting works on a lowercase copy; names the user wrote ("ProjectX", "Report.txt")
    /// get their own casing back. The leading verb stays as parsed, and a word the user wrote
    /// in more than one casing is left alone because its segment cannot be told.
    /// </summary>
    private static string[] RestoreCase(string[] segments, string original)
    {
        var casing = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (Match m in CaseToken.Matches(original))
        {
            var key = m.Value.ToLowerInvariant();
            if (!casing.TryGetValue(key, out var known)) casing[key] = m.Value;
            else if (known is not null && known != m.Value) casing[key] = null;
        }
        return segments.Select(segment =>
        {
            var first = true;
            return CaseToken.Replace(segment, m =>
            {
                if (first) { first = false; return m.Value; }
                return casing.TryGetValue(m.Value, out var written) && written is not null ? written : m.Value;
            });
        }).ToArray();
    }

    private static string[] RestoreTypedText(string[] segments, List<string> typed)
    {
        var opened = false;
        var result = new string[segments.Length];
        for (int i = 0; i < segments.Length; i++)
        {
            var s = segments[i];
            var m = Regex.Match(s, "^(?<v>type(?:\\s+out)?|write)\\s+\u0001(?<n>\\d+)\u0001$");
            if (m.Success)
            {
                var body = typed[int.Parse(m.Groups["n"].Value)].Trim();
                if (!InputCommandParser.HasLiteralTextMarker(body))
                    body = WhereToType.Replace(body, "");
                var verb = m.Groups["v"].Value;
                var quoted = body.Length >= 2 && (body[0] == '"' || body[0] == '\'' || body[0] == '‘' || body[0] == '“');
                if (verb == "write" && opened && (quoted ||
                    (body.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 6 && !DescribedContent.IsMatch(body))))
                    verb = "type";
                s = verb + " " + body;
            }
            else
            {
                s = TypedPlaceholder.Replace(s, p => typed[int.Parse(p.Groups[1].Value)]);
            }
            if (OpensSomething.IsMatch(s)) opened = true;
            result[i] = s;
        }
        return result;
    }

    // Actions JARVIS has no fixed command for, but the AI planner can build from capabilities.
    private static readonly Regex PlannableAction = new(
        @"^(?:send|message|email|mail|text|reply|call|post|share|upload|download|install|uninstall|fill|sign|" +
        @"translate|summari[sz]e|draft|book|order|schedule|add|write|sort|arrange|organi[sz]e|rename|move|copy|" +
        @"create|make|delete|remove|find|search|look\s+for|take|record|edit|clear|empty|zip|unzip|extract|compress)\b",
        Opt);
    private static readonly Regex RefersBack = new(@"\b(?:it|that|this|them|there|those|these)\b", Opt);

    /// <summary>
    /// True when one step of the split is an action JARVIS has no fixed command for
    /// ("write a shopping list", "send hi to mom", "create a folder called drafts inside projects"),
    /// so the AI planner should plan the whole sentence. Steps that refer back ("close it") are
    /// resolved while running, and questions or chat ("tell me a joke") are not plannable actions.
    /// </summary>
    public static bool HasStepNeedingAI(CompoundSplit split) =>
        split.Segments.Any(s =>
            TryParseWait(s) is null &&
            !RefersBack.IsMatch(s) &&
            PlannableAction.IsMatch(s.Trim()) &&
            DeterministicCommandMatcher.TryMatch(s, skipNegationPatterns: true) is null);

    private static readonly Regex WaitStep = new(
        @"^(?:please\s+)?(?:wait|hold\s+on|pause)\s+(?:for\s+)?(?<n>\d+(?:\.\d+)?|a|an|one|two|three|four|five|six|seven|eight|nine|ten|a\s+few|few|a\s+couple\s+of)\s*(?<u>seconds?|secs?|s|minutes?|mins?)$",
        Opt);

    /// <summary>
    /// "wait 2 seconds", "wait for a few seconds", "pause for 1 minute" — a pause between steps
    /// (at most one minute). Returns null for anything else.
    /// </summary>
    public static TimeSpan? TryParseWait(string segment)
    {
        var m = WaitStep.Match(segment.Trim().TrimEnd('.', '!'));
        if (!m.Success) return null;
        var n = m.Groups["n"].Value.ToLowerInvariant() switch
        {
            "a" or "an" or "one" => 1.0, "two" => 2, "three" or "a few" or "few" => 3, "a couple of" => 2,
            "four" => 4, "five" => 5, "six" => 6, "seven" => 7, "eight" => 8, "nine" => 9, "ten" => 10,
            var d => double.Parse(d, System.Globalization.CultureInfo.InvariantCulture),
        };
        var seconds = m.Groups["u"].Value.StartsWith("m", StringComparison.OrdinalIgnoreCase) ? n * 60 : n;
        return seconds is > 0 and <= 60 ? TimeSpan.FromSeconds(seconds) : null;
    }

    /// <summary>
    /// Splits a compound command with AI fallback for natural language patterns.
    /// Phase 2 enhancement per ADR-041: combines deterministic fast path with
    /// AI-powered decomposition for complex natural language.
    /// 
    /// Execution order:
    /// 1. Try deterministic TrySplit() [<10ms] - handles common patterns
    /// 2. If null and AI available, try AI decomposition [~500ms] - handles natural language
    /// 3. If AI confidence below 0.85, return null - treat as single command
    /// 
    /// Budget: <50ms for deterministic hit, <600ms for AI fallback.
    /// </summary>
    /// <param name="text">User input text to analyze</param>
    /// <param name="aiDecomposer">Optional AI decomposer for fallback (null = deterministic only)</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>CompoundSplit with segments, or null if not compound or low confidence</returns>
    public static async Task<CompoundSplit?> TrySplitWithAIAsync(
        string text,
        AICompoundDecomposer? aiDecomposer = null,
        CancellationToken ct = default)
    {
        // Phase 1: Fast deterministic path (existing logic)
        // This handles common patterns like "X and Y", "X then Y" with regex
        var deterministicResult = TrySplit(text);
        if (deterministicResult is not null)
        {
            // Fast path succeeded - no need for AI
            return deterministicResult;
        }

        // Phase 2: AI fallback (new logic)
        // Only invoked when deterministic parsing failed
        if (aiDecomposer is null)
        {
            // No AI decomposer available - return null
            // This maintains backward compatibility when AI is not configured
            return null;
        }

        // Call AI decomposer with timeout and confidence thresholding
        var aiResult = await aiDecomposer.TryDecomposeAsync(text, ct);
        if (aiResult is null)
        {
            // AI determined it's not compound OR confidence too low OR timeout
            return null;
        }

        // AI succeeded with high confidence - convert to CompoundSplit
        return new CompoundSplit
        {
            Segments = aiResult.Segments,
            CoordinationType = aiResult.CoordinationType
        };
    }

    /// <summary>
    /// Verifies that coordination keyword appears in an action context
    /// (not false positives like "rock and roll", "fish and chips").
    /// </summary>
    private static bool ContainsActionContext(string text, string keyword)
    {
        // Common action verbs that suggest a command
        var actionVerbs = new[]
        {
            "open", "close", "launch", "start", "run", "stop",
            "go", "navigate", "browse", "visit",
            "find", "search", "locate", "look",
            "maximize", "minimize", "restore", "focus",
            "take", "capture", "screenshot", "snap",
            "set", "change", "adjust", "turn",
            "show", "hide", "display",
            "play", "pause", "stop", "resume",
            "create", "delete", "move", "copy",
            "read", "write", "save", "load",
            "remind",
        };

        var index = text.IndexOf(keyword, StringComparison.Ordinal);
        if (index < 0)
            return false;

        // Check text before keyword
        var before = text[..index].Trim();
        // Check text after keyword  
        var after = text[(index + keyword.Length)..].Trim();

        // At least one side should start with an action verb
        return actionVerbs.Any(verb => 
            before.StartsWith(verb, StringComparison.OrdinalIgnoreCase) ||
            after.StartsWith(verb, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Estimates grace period needed between steps (for app launch, page load, etc.).
    /// FIX #4: Increased grace periods for browser operations and window commands.
    /// </summary>
    public static TimeSpan GetGracePeriod(RequestClassification fromStep, RequestClassification toStep)
    {
        // The OS can queue a URL for a cold browser. Extraction and form fill
        // await the HTTP snapshot associated with the current navigation.
        if (fromStep.IntentName == "LaunchApplication" && toStep.IntentName == "NavigateBrowser" ||
            fromStep.IntentName == "NavigateBrowser" &&
            toStep.IntentName is "ExtractPageContent" or "FillWebForm")
            return TimeSpan.Zero;

        // NavigateBrowser → any window operation: Wait for browser to be ready
        if (fromStep.IntentName == "NavigateBrowser" && 
            toStep.IntentName != null &&
            (toStep.IntentName.Contains("Window") || toStep.IntentName == "TakeScreenshot"))
            return TimeSpan.FromMilliseconds(1500); // FIX #4: Increased from 1000ms

        // LaunchApplication → window command: no fixed delay. The orchestrator waits until the
        // launched app's window is actually there before it runs the step.
        if (fromStep.IntentName == "LaunchApplication" && 
            toStep.IntentName != null &&
            (toStep.IntentName.Contains("Window") || toStep.IntentName == "TakeScreenshot"))
            return TimeSpan.Zero;

        // Window → Window operations: Animation delay
        if (fromStep.IntentName != null && fromStep.IntentName.Contains("Window") &&
            toStep.IntentName != null && toStep.IntentName.Contains("Window"))
            return TimeSpan.FromMilliseconds(500); // FIX #4: Increased from 300ms

        // Default: minimal grace period
        return TimeSpan.FromMilliseconds(200); // FIX #4: Increased from 100ms
    }
}
