using System.Text.RegularExpressions;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;

namespace JARVIS.Understanding;

public static partial class CompoundCommandParser
{
    private static readonly Regex DiscoursePrefix = new(
        @"^\s*(?:(?:actually|sorry|well|okay|ok|hey|honestly|basically|please|just|now|also)\b\s*[,;:]?\s*)+",
        Opt);
    private static readonly Regex DiscourseSuffix = new(@"\s+(?:instead|please)\s*([.!?।]*)$", Opt);

    /// <summary>
    /// Removes conversational/discourse markers around a request ("Actually, … instead").
    /// Quoted arguments and names are left untouched; the request itself is preserved elsewhere.
    /// </summary>
    internal static string StripDiscourseMarkers(string text, out string? prefix)
    {
        prefix = null;
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var trimmed = text.Trim();
        var result = trimmed;
        var lead = DiscoursePrefix.Match(trimmed);
        if (lead.Success && lead.Length < trimmed.Length)
        {
            prefix = lead.Value.Trim();
            result = trimmed[lead.Length..].TrimStart();
        }
        var trail = DiscourseSuffix.Match(result);
        if (trail.Success && !InsideQuotes(result, trail.Index))
            result = (result[..trail.Index] + trail.Groups[1].Value).Trim();
        return result;
    }

    private static bool InsideQuotes(string text, int index)
    {
        var quotes = 0;
        for (var i = 0; i < index && i < text.Length; i++)
            if (text[i] is '"' or '\'' or '“' or '”' or '‘' or '’') quotes++;
        return quotes % 2 == 1;
    }

    private static readonly Dictionary<string, string> Gerunds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["opening"] = "open", ["launching"] = "launch", ["starting"] = "start", ["running"] = "run",
        ["closing"] = "close", ["quitting"] = "quit", ["exiting"] = "exit", ["minimizing"] = "minimize",
        ["minimising"] = "minimize", ["maximizing"] = "maximize", ["maximising"] = "maximize",
        ["restoring"] = "restore", ["focusing"] = "focus", ["checking"] = "check", ["reading"] = "read",
        ["writing"] = "write", ["creating"] = "create", ["deleting"] = "delete", ["removing"] = "remove",
        ["moving"] = "move", ["copying"] = "copy", ["renaming"] = "rename", ["typing"] = "type",
        ["pressing"] = "press", ["clicking"] = "click", ["searching"] = "search", ["finding"] = "find",
        ["playing"] = "play", ["pausing"] = "pause", ["stopping"] = "stop", ["showing"] = "show",
        ["taking"] = "take", ["capturing"] = "capture", ["setting"] = "set", ["changing"] = "change",
        ["switching"] = "switch", ["telling"] = "tell", ["giving"] = "give", ["sending"] = "send",
        ["saving"] = "save", ["loading"] = "load", ["installing"] = "install", ["uninstalling"] = "uninstall",
        ["waiting"] = "wait", ["using"] = "use", ["editing"] = "edit", ["formatting"] = "format",
    };

    internal static string ConvertGerund(string gerund)
    {
        if (Gerunds.TryGetValue(gerund, out var mapped)) return mapped;
        var lower = gerund.ToLowerInvariant();
        if (lower.Length > 4 && lower.EndsWith("ing", StringComparison.Ordinal))
        {
            var stem = lower[..^3];
            if (stem.Length > 2 && stem[^1] == stem[^2]) stem = stem[..^1];
            return stem;
        }
        return lower;
    }

    internal static string ConvertGerundClause(string clause)
    {
        var m = Regex.Match(clause.Trim(), @"^(?<g>[A-Za-z]+ing)\b(?<rest>.*)$", Opt);
        return m.Success ? ConvertGerund(m.Groups["g"].Value) + m.Groups["rest"].Value : clause.Trim();
    }

    private static readonly Regex OrderingPrefix = new(
        @"^(?:(?:please|kripya)\s+)?(?<rel>before|after|prior\s+to)\s+(?<sub>\S.*?)\s*,\s*(?<main>\S.*)$", Opt);
    private static readonly Regex OrderingNoComma = new(
        @"^(?:(?:please|kripya)\s+)?(?<rel>before|after)\s+(?<sub>(?:opening|launching|starting|closing|running|checking|reading|writing|creating|switching|minimizing|maximizing)\b[^,]*?)\s+(?<main>(?:tell|show|check|give|what|open|launch|start|close|read|write|create|remind)\b.*)$", Opt);

    /// <summary>
    /// "Before opening Notepad, tell me the time" = "tell me the time, then open Notepad".
    /// The original ordering is kept in <see cref="RequestStructure.Ordering"/>.
    /// </summary>
    internal static string RewriteOrderingPrefix(string text) =>
        MatchOrderingPrefix(text) is { } ordering ? ordering.Rewritten : text;

    private static (string Rel, string Sub, string Main, string Rewritten, Match Match)? MatchOrderingPrefix(string text)
    {
        var m = OrderingPrefix.Match(text);
        if (!m.Success) m = OrderingNoComma.Match(text);
        if (!m.Success) return null;
        var rel = m.Groups["rel"].Value.ToLowerInvariant().Replace("  ", " ");
        var subRaw = m.Groups["sub"].Value.Trim();
        var mainRaw = m.Groups["main"].Value.Trim();
        if (subRaw.Length == 0 || mainRaw.Length == 0) return null;
        var sub = ConvertGerundClause(subRaw);
        var isAfter = rel.StartsWith("after", StringComparison.Ordinal);
        var rewritten = isAfter ? $"{sub} then {mainRaw}" : $"{mainRaw} then {sub}";
        return (isAfter ? "after" : "before", sub, mainRaw, rewritten, m);
    }

    private static readonly Regex WithoutClause = new(
        @"\s+without\s+(?:opening|launching|starting|running|closing|quitting|exiting|deleting|removing|creating|writing|moving|copying|renaming|minimizing|maximizing|restoring|focusing|switching|using|changing|installing|uninstalling|typing)\b.*$",
        Opt);

    internal static string MaskQuotedPreservingLength(string text) =>
        Regex.Replace(text, @"(?<!\w)(?:""[^""]*""|'[^']*'|‘[^’]*’|“[^”]*”)",
            match => new string('\u0002', match.Length));

    private static CompoundSplit? SplitWithoutConstraint(string text)
    {
        if (ReminderCommandParser.IsCreate(text) || YouTubeCommandParser.IsMatch(text) || BrowserCommandParser.IsMatch(text))
            return null;
        var masked = MaskQuotedPreservingLength(text);
        var match = WithoutClause.Match(masked);
        if (!match.Success) return null;
        var prefix = text[..match.Index].Trim();
        if (prefix.Length == 0) return null;
        var constraint = CleanSegment(text[match.Index..].Trim());
        if (constraint.Length == 0) return null;
        var prefixSplit = SplitActions(prefix);
        var segments = (prefixSplit?.Segments ?? [CleanSegment(prefix)]).Append(constraint).ToArray();
        if (segments.Length is < 2 or > 5) return null;
        return new CompoundSplit
        {
            Segments = segments,
            CoordinationType = prefixSplit?.CoordinationType ?? "without",
            FailurePolicy = prefixSplit?.FailurePolicy ?? JARVIS.Contracts.Tasks.StepFailurePolicy.ContinueOnFailure,
            FailurePolicyStep = prefixSplit?.FailurePolicyStep
        };
    }

    private static readonly Regex SharedModifier = new(
        @"\b(?:together|all\s+together|at\s+once|in\s+total)\b|\b(?:ek\s+saath|ek\s+sath|saath\s+mein|sabhi\s+saath)\b|एक\s+साथ|साथ\s+में", Opt);
    private static readonly Regex AssessmentClause = new(
        @"^(?:(?:and\s+)?(?:then\s+)?)?(?:please\s+)?(?:" +
        @"(?:tell\s+me|say|explain|assess|evaluate|judge|advise|let\s+me\s+know|batao|bata\s+do|bataiye|bataye|बताओ|बता\s+दो|बताइए)\s+(?:whether|if|how|what|which|why|kya|क्या|ki|कि)\b" +
        @"|(?:assess|evaluate|judge|decide)\b" +
        @"|(?:check|dekho)\s+(?:if|whether|kya|क्या)\b" +
        @"|(?:should\s+i|does\s+it\s+need|do\s+i\s+need)\b" +
        @"|(?:do\s+i\s+have|have\s+i|does\s+\w+\s+have)\s+(?:enough|sufficient)\b" +
        @"|(?:is|are)\s+(?:it|that|this|there|my\s+(?:ram|memory|cpu|disk|storage|battery|system)|the\s+(?:ram|memory|cpu|disk|storage|battery|system))\s+(?:enough|sufficient|safe|ok|okay|kaafi|paryapt)\b" +
        @"|\b(?:ram|memory|cpu|disk|storage|battery|रैम|मेमोरी)\b.{0,30}\b(?:enough|sufficient|kaafi|paryapt)\b" +
        @"|.{0,40}\b(?:kaafi|paryapt|chahiye|chahie|zaroorat|zarurat)\b|.{0,40}(?:काफी|पर्याप्त|चाहिए|ज़रूरत|जरूरत)" +
        @")",
        Opt);
    private static readonly Regex InformationalIntent = new(
        @"^(?:Get(?:CurrentTime|CpuInfo|MemoryInfo|DiskInfo|BatteryInfo|Weather|SystemHealthReport|ActiveWindowInfo|NetworkInfo|PublicIp|FileInfo|UiElementText)|List(?:OpenWindows|RunningProcesses|Processes|Workflows)|RecallMemory|UnsupportedResourceOperation|CheckInternetConnection)$",
        Opt);
    private static readonly Regex ComparisonCue = new(
        @"\b(?:higher|lower|more|less|greater|smaller|bigger|larger|heavier|lighter|vs\.?|versus|compare|comparison|compared)\b|\b(?:zyada|zyaada|adhik|kam)\b|ज्यादा|ज़्यादा|अधिक|कम|तुलना|मुकाबले",
        Opt);
    private static readonly Regex CompareVerb = new(@"\b(?:compare|comparison)\b|तुलना", Opt);
    private static readonly Regex RankingCue = new(
        @"\b(?:most|least|highest|lowest|top|greatest|maximum|minimum|largest|smallest|max|min)\b|\b(?:sabse|sab\s+se)\b|सबसे", Opt);
    private static readonly Regex FilteringCue = new(
        @"\b(?:filter|only\s+(?:show|list|include)|(?:more|less|greater|smaller)\s+than|over|under|above|below|at\s+least|at\s+most)\b", Opt);
    private static readonly Regex ExplanationCue = new(
        @"\b(?:explain|why|how\s+come|reason|justify)\b|\b(?:kyun|kyu|kyon)\b|क्यों|क्यूँ|समझाओ|samjhao", Opt);
    private static readonly Regex OperandConnector = new(
        @"\s*(?:,|\b(?:and|or|vs\.?|versus|than|with|ya|aur|ke\s+muqable|compared\s+(?:to|with))\b|(?<![\p{L}\p{M}])(?:और|या|से)(?![\p{L}\p{M}]))\s*", Opt);
    private static readonly Regex WrapperStart = new(
        @"^(?:tell|show|say|give|check|let|which|what|who|compare|explain|assess|evaluate|judge|rank|is|are|do|does|can|could|please|batao|bata\s+do|kaun|konsa|konsi|कौन|बताओ)\b", Opt);
    private static readonly Regex WhichQuestion = new(
        @"\b(?:which|what|who|kis|kaun\s*sa|kaun\s*si|kaun\s*se|kaun|konsa|konsi)\b|कौन|कौन\s*सा|कौन\s*सी|किस", Opt);

    /// <summary>
    /// Parses the whole request once into ordered clauses with roles, polarity, spans,
    /// modifiers, ordering relations and scoped negative constraints. Pure and synchronous.
    /// </summary>
    public static RequestStructure ParseStructure(string? text)
    {
        var original = text ?? string.Empty;
        var normalized = NormalizeCommandWhitespace(original.Trim());
        normalized = Regex.Replace(normalized, @"^(?:(?:hey|okay|ok|wake up) )?jarvis,\s*", "",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var cleaned = StripDiscourseMarkers(normalized, out var discourse);
        var modifiers = SharedModifier.Matches(cleaned).Select(match => match.Value.ToLowerInvariant()).Distinct().ToArray();

        var rawClauses = new List<(string Text, string Span, int Start, int Length, string? Ordering, string? Connector)>();
        var ordering = new List<OrderingConstraint>();

        if (MatchOrderingPrefix(cleaned) is { } prefix)
        {
            var (rel, sub, main, _, match) = prefix;
            var subSpan = match.Groups["sub"];
            var mainSpan = match.Groups["main"];
            if (rel == "after")
            {
                rawClauses.Add((sub, cleaned.Substring(subSpan.Index, subSpan.Length).Trim(), subSpan.Index, subSpan.Length, rel, "then"));
                rawClauses.Add((main, cleaned.Substring(mainSpan.Index, mainSpan.Length).Trim(), mainSpan.Index, mainSpan.Length, rel, "then"));
            }
            else
            {
                rawClauses.Add((main, cleaned.Substring(mainSpan.Index, mainSpan.Length).Trim(), mainSpan.Index, mainSpan.Length, rel, "then"));
                rawClauses.Add((sub, cleaned.Substring(subSpan.Index, subSpan.Length).Trim(), subSpan.Index, subSpan.Length, rel, "then"));
            }
            ordering.Add(new OrderingConstraint(0, 1, rel));
        }
        else
        {
            var rawItems = InformationTopics.RawItems(cleaned);
            if (rawItems is not null)
            {
                foreach (var item in rawItems)
                {
                    var start = FindSpan(cleaned, item, 0);
                    rawClauses.Add((item, start >= 0 ? cleaned.Substring(start, item.Length) : item,
                        start >= 0 ? start : 0, start >= 0 ? item.Length : 0, null, "and"));
                }
            }
            else if (TrySplit(cleaned) is { } split && split.Segments.Count > 1)
            {
                var cursor = 0;
                for (var i = 0; i < split.Segments.Count; i++)
                {
                    var segment = split.Segments[i];
                    var start = FindSpan(cleaned, segment, cursor);
                    var span = start >= 0 ? cleaned.Substring(start, segment.Length) : segment;
                    if (start >= 0) cursor = start + segment.Length;
                    rawClauses.Add((segment, span, start >= 0 ? start : 0, start >= 0 ? segment.Length : 0,
                        IsThenOrdering(split.CoordinationType) ? "then" : null,
                        split.CoordinationType));
                }
                if (IsThenOrdering(split.CoordinationType))
                    for (var i = 0; i + 1 < rawClauses.Count; i++)
                        ordering.Add(new OrderingConstraint(i, i + 1, "then"));
            }
            else
            {
                var start = cleaned.IndexOf(cleaned, StringComparison.OrdinalIgnoreCase);
                rawClauses.Add((cleaned, cleaned, 0, cleaned.Length, null, null));
            }
        }

        var positiveContext = string.Join(" ", rawClauses
            .Select(clause => clause.Text)
            .Where(textValue => !IsNegativeClause(textValue)));

        var clauses = new List<RequestClause>();
        var requirements = new List<RequestRequirement>();
        var constraints = new List<NegativeConstraint>();
        var unresolvedConstraint = false;
        for (var i = 0; i < rawClauses.Count; i++)
        {
            var raw = rawClauses[i];
            var clauseText = raw.Text.Trim().TrimEnd('.', '!', '?', '।').Trim();
            if (clauseText.Length == 0) continue;
            var clauseIndex = clauses.Count;
            var sourceSpan = string.IsNullOrWhiteSpace(raw.Span) ? clauseText : raw.Span.Trim();

            if (IsNegativeClause(clauseText))
            {
                var match = MatchProhibitedAction(clauseText) ?? DeterministicCommandMatcher.TryMatchForNegation(clauseText);
                var actionText = ProhibitedActionText(clauseText);
                var constraint = BuildNegativeConstraint(clauseText, actionText, positiveContext);
                constraints.Add(constraint);
                unresolvedConstraint |= constraint.Unresolved;
                clauses.Add(new RequestClause(clauseIndex, clauseText, raw.Span, raw.Start, raw.Length,
                    RequestClauseRole.NegativeConstraint, RequestPolarity.Negative, raw.Connector, raw.Ordering,
                    match?.IntentName == "NegatedCommand" ? match : match));
                continue;
            }

            var conditionCommand = ConditionalCommand.TryParse(clauseText);
            var conditionQuery = ConditionalCommand.TryParseConditionQuery(clauseText);
            if (conditionCommand is not null || conditionQuery is not null)
            {
                clauses.Add(new RequestClause(clauseIndex, clauseText, raw.Span, raw.Start, raw.Length,
                    RequestClauseRole.Condition, RequestPolarity.Positive, raw.Connector, raw.Ordering));
                requirements.Add(new RequestRequirement($"R{clauseIndex}", RequestRequirementKind.Condition,
                    clauseIndex, sourceSpan, []));
                continue;
            }

            var earlyReasoning = DetectReasoning(clauseText);
            if (earlyReasoning is not null && earlyReasoning != RequestClauseRole.Ranking)
            {
                clauses.Add(new RequestClause(clauseIndex, clauseText, raw.Span, raw.Start, raw.Length,
                    earlyReasoning.Value, RequestPolarity.Positive, raw.Connector, raw.Ordering));
                AddReasoningRequirements(requirements, clauseIndex, clauseText, sourceSpan, earlyReasoning.Value);
                continue;
            }

            var deterministic = DeterministicCommandMatcher.TryMatch(clauseText);
            if (deterministic?.IntentName == "NegatedCommand")
            {
                var actionText = ProhibitedActionText(clauseText);
                var constraint = BuildNegativeConstraint(clauseText, actionText, positiveContext);
                constraints.Add(constraint);
                unresolvedConstraint |= constraint.Unresolved;
                clauses.Add(new RequestClause(clauseIndex, clauseText, raw.Span, raw.Start, raw.Length,
                    RequestClauseRole.NegativeConstraint, RequestPolarity.Negative, raw.Connector, raw.Ordering, deterministic));
                continue;
            }

            if (deterministic is not null)
            {
                var role = InformationalIntent.IsMatch(deterministic.IntentName)
                    ? RequestClauseRole.InformationQuery
                    : RequestClauseRole.Action;
                clauses.Add(new RequestClause(clauseIndex, clauseText, raw.Span, raw.Start, raw.Length,
                    role, RequestPolarity.Positive, raw.Connector, raw.Ordering, deterministic));
                var readId = $"R{clauseIndex}";
                requirements.Add(new RequestRequirement(readId,
                    role == RequestClauseRole.InformationQuery ? RequestRequirementKind.InformationRead : RequestRequirementKind.ExecutableAction,
                    clauseIndex, sourceSpan, [], deterministic.CapabilityId, deterministic));
                if (role == RequestClauseRole.InformationQuery && RankingCue.IsMatch(clauseText))
                    requirements.Add(new RequestRequirement($"{readId}.response", RequestRequirementKind.Ranking,
                        clauseIndex, clauseText, [readId],
                        HandledByCapability: deterministic.CapabilityId != CapabilityId.GetDiskInfo));
                continue;
            }

            if (TryParseWait(clauseText) is not null)
            {
                clauses.Add(new RequestClause(clauseIndex, clauseText, raw.Span, raw.Start, raw.Length,
                    RequestClauseRole.Action, RequestPolarity.Positive, raw.Connector, raw.Ordering));
                requirements.Add(new RequestRequirement($"R{clauseIndex}", RequestRequirementKind.ExecutableAction,
                    clauseIndex, sourceSpan, [], HandledByCapability: true));
                continue;
            }

            if (SegmentReference.Find(clauseText) is { } reference && SegmentReference.IsCommand(clauseText))
            {
                var referenceMatch = DeterministicCommandMatcher.TryMatch(reference.Text);
                clauses.Add(new RequestClause(clauseIndex, clauseText, raw.Span, raw.Start, raw.Length,
                    RequestClauseRole.Action, RequestPolarity.Positive, raw.Connector, raw.Ordering, referenceMatch));
                requirements.Add(new RequestRequirement($"R{clauseIndex}", RequestRequirementKind.ExecutableAction,
                    clauseIndex, sourceSpan, [], referenceMatch?.CapabilityId, referenceMatch, Unresolved: referenceMatch is null));
                continue;
            }

            if (DetectReasoning(clauseText) is { } reasoningRole)
            {
                clauses.Add(new RequestClause(clauseIndex, clauseText, raw.Span, raw.Start, raw.Length,
                    reasoningRole, RequestPolarity.Positive, raw.Connector, raw.Ordering));
                AddReasoningRequirements(requirements, clauseIndex, clauseText, sourceSpan, reasoningRole);
                continue;
            }

            clauses.Add(new RequestClause(clauseIndex, clauseText, raw.Span, raw.Start, raw.Length,
                RequestClauseRole.Unresolved, RequestPolarity.Positive, raw.Connector, raw.Ordering));
            var bareAction = DeterministicCommandMatcher.TryMatchBareAction(clauseText);
            requirements.Add(new RequestRequirement($"R{clauseIndex}", RequestRequirementKind.Unresolved,
                clauseIndex, sourceSpan, [], bareAction?.CapabilityId, bareAction, Unresolved: true));
        }

        return new RequestStructure
        {
            OriginalText = original,
            NormalizedText = cleaned,
            Clauses = clauses,
            Requirements = requirements,
            NegativeConstraints = constraints,
            Ordering = ordering,
            Modifiers = modifiers,
            DiscoursePrefix = discourse,
            HasUnresolvedClause = clauses.Any(clause =>
                clause.Polarity == RequestPolarity.Positive &&
                (clause.Role == RequestClauseRole.Unresolved ||
                 requirements.Any(requirement => requirement.SourceClauseIndex == clause.Index &&
                     requirement.Unresolved && requirement.Kind != RequestRequirementKind.Condition))),
            HasUnresolvedNegativeConstraint = unresolvedConstraint
        };
    }

    private static RequestClauseRole? DetectReasoning(string clauseText)
    {
        var mentions = InformationTopics.MentionedTopics(clauseText).Count;
        var question = WhichQuestion.IsMatch(clauseText);
        if (ExplanationCue.IsMatch(clauseText)) return RequestClauseRole.Explanation;
        if (FilteringCue.IsMatch(clauseText) && (mentions > 0 || question)) return RequestClauseRole.Filtering;
        if (ComparisonCue.IsMatch(clauseText) &&
            (mentions >= 2 || CompareVerb.IsMatch(clauseText) || (mentions >= 1 && question) ||
             (question && OperandConnector.IsMatch(clauseText))))
            return RequestClauseRole.Comparison;
        if (RankingCue.IsMatch(clauseText) && (mentions > 0 || question)) return RequestClauseRole.Ranking;
        if (AssessmentClause.IsMatch(clauseText)) return RequestClauseRole.Assessment;
        return null;
    }

    private static void AddReasoningRequirements(List<RequestRequirement> requirements, int clauseIndex,
        string clauseText, string sourceSpan, RequestClauseRole role)
    {
        var kind = role switch
        {
            RequestClauseRole.Comparison => RequestRequirementKind.Comparison,
            RequestClauseRole.Explanation => RequestRequirementKind.Explanation,
            RequestClauseRole.Filtering => RequestRequirementKind.Filtering,
            RequestClauseRole.Ranking => RequestRequirementKind.Ranking,
            _ => RequestRequirementKind.Assessment
        };
        var priorReads = requirements
            .Where(requirement => requirement.Kind == RequestRequirementKind.InformationRead &&
                !requirement.Unresolved && requirement.Match is not null)
            .ToArray();
        var operands = ExtractReasoningOperands(clauseText, kind, out var operandUnresolved);
        var inputIds = new List<string>();
        var anyUnresolved = operandUnresolved;
        var syntheticIndex = 0;
        foreach (var sentence in operands)
        {
            var match = DeterministicCommandMatcher.TryMatch(sentence);
            var existing = match is null
                ? null
                : priorReads.FirstOrDefault(read => read.Match is not null && SameReadTarget(read.Match, match));
            if (existing is not null)
            {
                if (!inputIds.Contains(existing.Id)) inputIds.Add(existing.Id);
                continue;
            }
            var resolved = match is not null && match.CapabilityId is { IsEmpty: false } &&
                InformationalIntent.IsMatch(match.IntentName);
            var id = $"R{clauseIndex}.{syntheticIndex++}";
            requirements.Add(new RequestRequirement(id, RequestRequirementKind.InformationRead, clauseIndex,
                sentence, [], match?.CapabilityId, match, Unresolved: !resolved));
            if (!inputIds.Contains(id)) inputIds.Add(id);
            anyUnresolved |= !resolved;
        }
        if (inputIds.Count == 0)
            foreach (var read in priorReads)
                if (!inputIds.Contains(read.Id)) inputIds.Add(read.Id);
        if (kind == RequestRequirementKind.Comparison)
        {
            if (inputIds.Count < 2) anyUnresolved = true;
        }
        else if (inputIds.Count == 0)
        {
            anyUnresolved = true;
        }
        requirements.Add(new RequestRequirement($"R{clauseIndex}", kind, clauseIndex, sourceSpan, inputIds,
            Unresolved: anyUnresolved));
    }

    private static IReadOnlyList<string> ExtractReasoningOperands(string clauseText, RequestRequirementKind kind, out bool unresolved)
    {
        var request = DriveRequestParser.TryParse(clauseText);
        if (request is { IsAmbiguous: false })
        {
            unresolved = false;
            if (kind == RequestRequirementKind.Comparison && request.Drives.Count >= 2)
                return request.Drives.Select(label => DriveScopeSentence([label], [])).ToArray();
            if (kind is RequestRequirementKind.Filtering or RequestRequirementKind.Ranking or RequestRequirementKind.Comparison)
                return [DriveScopeSentence(request.Drives, request.ExcludeDrives)];
        }
        return ExtractOperandSentences(clauseText, out unresolved);
    }

    private static string DriveScopeSentence(IReadOnlyList<string> drives, IReadOnlyList<string> excludes)
    {
        string Letter(string label) => label.TrimEnd(':');
        var main = drives.Count switch
        {
            0 => "all drives",
            1 => $"{Letter(drives[0])} drive",
            _ => $"{string.Join(" and ", drives.Select(Letter))} drives"
        };
        var except = excludes.Count == 0
            ? string.Empty
            : $" except {string.Join(" and ", excludes.Select(label => Letter(label) + " drive"))}";
        return drives.Count == 0 && excludes.Count == 0 ? "disk space" : $"disk space on {main}{except}";
    }

    private static bool SameReadTarget(DeterministicMatch left, DeterministicMatch right)
    {
        if (left.CapabilityId != right.CapabilityId) return false;
        return ScopeSignature(left.Entities) == ScopeSignature(right.Entities);
    }

    private static string ScopeSignature(IReadOnlyDictionary<string, object>? entities)
    {
        if (entities is null || entities.Count == 0) return string.Empty;
        var parts = new List<string>();
        foreach (var key in new[] { "drive", "drives", "excludeDrives" })
        {
            object? value = null;
            foreach (var pair in entities)
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)) { value = pair.Value; break; }
            if (value is null) continue;
            var text = value is System.Collections.IEnumerable items and not string
                ? string.Join(",", items.Cast<object?>().Select(item => item?.ToString() ?? string.Empty))
                : value.ToString() ?? string.Empty;
            if (text.Length > 0) parts.Add($"{key}={text.ToLowerInvariant()}");
        }
        return string.Join("|", parts);
    }

    private static IReadOnlyList<string> ExtractOperandSentences(string text, out bool unresolved)
    {
        unresolved = false;
        var sentences = new List<string>();
        var parts = OperandConnector.Split(text)
            .Select(part => part.Trim()).Where(part => part.Length > 0).ToArray();
        if (parts.Length < 2)
        {
            foreach (var topic in InformationTopics.MentionedTopics(text))
                if (!sentences.Contains(topic)) sentences.Add(topic);
            if (sentences.Count == 0 && InformationTopics.Single(text) is { } single) sentences.Add(single);
            return sentences;
        }
        foreach (var part in parts)
        {
            var single = InformationTopics.Single(part);
            if (single is not null)
            {
                if (!sentences.Contains(single)) sentences.Add(single);
                continue;
            }
            var mentions = InformationTopics.MentionedTopics(part);
            if (mentions.Count > 0)
            {
                foreach (var mention in mentions)
                    if (!sentences.Contains(mention)) sentences.Add(mention);
                continue;
            }
            if (WrapperStart.IsMatch(part)) continue;
            unresolved = true;
        }
        return sentences;
    }

    private static bool IsThenOrdering(string? coordination) =>
        coordination is "then" or "and then" or "after that" or "and after that" or "followed by";

    private static int FindSpan(string text, string value, int startAt)
    {
        if (string.IsNullOrEmpty(value) || startAt >= text.Length || value.Length > text.Length - startAt) return -1;
        return text.IndexOf(value, startAt, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNegativeClause(string clause) =>
        ProhibitedActionText(clause) is not null ||
        DeterministicCommandMatcher.TryMatchForNegation(clause) is not null ||
        DeterministicCommandMatcher.TryMatch(clause, skipNegationPatterns: true)?.IntentName == "NegatedCommand";

    private static readonly Regex WildcardTarget = new(
        @"\b(?:anything|everything|all\s+(?:apps?|applications?|programs?|windows?)|any\s+(?:app|application|program|window|application\s+at\s+all))\b",
        Opt);
    private static readonly Regex PronounTarget = new(
        @"^(?:it|that|this|them|those|that\s+(?:app|application|window|program)|the\s+(?:app|application|window|program))$",
        Opt);

    private static NegativeConstraint BuildNegativeConstraint(string source, string? actionText, string positiveContext)
    {
        if (string.IsNullOrWhiteSpace(actionText))
            return new NegativeConstraint(source, actionText, null, null, Unresolved: true);

        var anyTarget = WildcardTarget.IsMatch(actionText);
        var match = DeterministicCommandMatcher.TryMatch(actionText);
        CapabilityId? capability = match is { CapabilityId.IsEmpty: false } ? match.CapabilityId : null;
        if (capability is null && MatchProhibitedAction(source) is { CapabilityId.IsEmpty: false } prohibitedMatch)
            capability = prohibitedMatch.CapabilityId;
        string? target = ExtractConstraintTarget(match);

        if (capability is null)
            capability = VerbCapability(actionText);

        if (anyTarget)
        {
            if (capability is null)
                return new NegativeConstraint(source, actionText, null, null, AnyTarget: true);
            return new NegativeConstraint(source, actionText, capability, null, AnyTarget: true);
        }

        if (target is null || PronounTarget.IsMatch(target))
        {
            var resolved = ResolveContextTarget(positiveContext);
            if (resolved is not null)
                return new NegativeConstraint(source, actionText, capability, resolved,
                    Unresolved: capability is null);
            var rawTarget = ExtractTargetAfterVerb(actionText);
            if (rawTarget is not null && PronounTarget.IsMatch(rawTarget))
                return new NegativeConstraint(source, actionText, capability, null, Unresolved: capability is null);
            if (rawTarget is null)
                return new NegativeConstraint(source, actionText, capability, null,
                    Unresolved: capability is null);
            return new NegativeConstraint(source, actionText, capability, rawTarget,
                Unresolved: capability is null);
        }

        return new NegativeConstraint(source, actionText, capability, target,
            Unresolved: capability is null);
    }

    private static CapabilityId? VerbCapability(string action)
    {
        var lower = action.ToLowerInvariant();
        if (Regex.IsMatch(lower, @"^(?:open|launch|start|run)\b")) return CapabilityId.LaunchApplication;
        if (Regex.IsMatch(lower, @"^(?:close|quit|exit|shut\s*down)\b")) return CapabilityId.CloseWindow;
        if (Regex.IsMatch(lower, @"^minimi[sz]e\b")) return CapabilityId.MinimizeWindow;
        if (Regex.IsMatch(lower, @"^maximi[sz]e\b")) return CapabilityId.MaximizeWindow;
        if (Regex.IsMatch(lower, @"^restore\b")) return CapabilityId.RestoreWindow;
        if (Regex.IsMatch(lower, @"^(?:focus|switch)\b")) return CapabilityId.FocusWindow;
        if (Regex.IsMatch(lower, @"^(?:type|write)\b")) return CapabilityId.TypeText;
        if (Regex.IsMatch(lower, @"^(?:create|make)\s+(?:a\s+)?(?:new\s+)?(?:file|folder|directory)\b")) return null;
        if (Regex.IsMatch(lower, @"^(?:delete|remove)\b")) return null;
        return null;
    }

    private static string? ExtractConstraintTarget(DeterministicMatch? match)
    {
        if (match is null) return null;
        foreach (var key in new[] { "appIdentifier", "windowPattern", "processName", "path", "query", "url", "name", "source", "destination" })
            if (match.Entities.TryGetValue(key, out var value) && value is string text && text.Trim().Length > 0)
                return text.Trim();
        return null;
    }

    private static string? ExtractTargetAfterVerb(string action)
    {
        var m = Regex.Match(action.Trim(), @"^(?:open|launch|start|run|close|quit|exit|minimi[sz]e|maximi[sz]e|restore|focus|switch\s+to)\s+(?:(?:the|my|a|an)\s+)?(?<target>\S.*)$", Opt);
        if (!m.Success) return null;
        var target = m.Groups["target"].Value.Trim().TrimEnd('.', '!', '?', '।');
        target = Regex.Replace(target, @"\s+(?:app|application|program|window)$", "", Opt).Trim();
        return target.Length == 0 ? null : target;
    }

    private static string? ResolveContextTarget(string positiveContext)
    {
        if (string.IsNullOrWhiteSpace(positiveContext)) return null;
        foreach (var clause in positiveContext.Split(['.', ';', '!', '?', '।'], StringSplitOptions.RemoveEmptyEntries))
        {
            var query = ConditionalCommand.TryParseConditionQuery(clause.Trim());
            if (query?.Condition.Subject is { Length: > 0 } subject) return subject;
            var match = DeterministicCommandMatcher.TryMatch(clause.Trim());
            var target = ExtractConstraintTarget(match);
            if (target is not null && !PronounTarget.IsMatch(target) && !WildcardTarget.IsMatch(target)) return target;
        }
        return null;
    }
}
