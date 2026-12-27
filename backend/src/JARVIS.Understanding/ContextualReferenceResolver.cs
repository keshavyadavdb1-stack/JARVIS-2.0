using System.Text.RegularExpressions;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.Understanding;

/// <summary>
/// Interprets contextual back-references ("that file", "this folder", "it", "those files",
/// "the second one", "us file", "woh wala folder", "pehle wala", "dusra wala", "us application ko")
/// against the session's existing entity context.
///
/// Compositional: a determiner/ordinal/pronoun grammar is combined with the noun's entity type and the
/// command verb's expected type, then matched by exact entity identity in the current session only.
/// References that cannot be resolved uniquely are reported as unresolved, ambiguous, expired or
/// incompatible so the caller can ask a targeted question. Nothing here executes or authorizes anything.
/// </summary>
public sealed class ContextualReferenceResolver
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const int ScanLimit = 20;

    private static readonly Regex Quoted = new(
        @"(?<!\w)(?:""[^""]*""|'[^']*'|‘[^’]*’|“[^”]*”)", RegexOptions.CultureInvariant);

    private const string EnNouns =
        @"files?|folders?|director(?:y|ies)|documents?|windows?|apps?|applications?|programs?|reminders?|tabs?|items?";

    private static readonly Regex EnDemonstrative = new(
        @"(?<![\w\\/.-])(?<det>that|those|these|this)\s+(?<noun>" + EnNouns + @")(?![\w\\/-]|\.\w)", Options);

    private static readonly Regex EnOrdinal = new(
        @"(?<![\w\\/.-])(?:the\s+)?(?<ord>first|second|third|fourth|fifth|last)\s+" +
        @"(?:one|(?<noun>files?|folders?|documents?|windows?|apps?|applications?|programs?|reminders?|items?|results?))(?![\w\\/-]|\.\w)",
        Options);

    private static readonly Regex EnPrevious = new(
        @"(?<![\w\\/.-])(?:the\s+)?(?:previous|earlier|former)\s+" +
        @"(?:one|(?<noun>files?|folders?|documents?|windows?|apps?|applications?|programs?|reminders?|items?))(?![\w\\/-]|\.\w)",
        Options);

    private static readonly Regex EnOther = new(
        @"(?<![\w\\/.-])(?:the\s+)?other\s+(?:one|(?<noun>" + EnNouns + @"))(?![\w\\/-]|\.\w)", Options);

    private static readonly Regex EnPluralCue = new(
        @"(?<![\w\\/.-])(?:both|the\s+remaining|all\s+(?:of\s+)?the|all)\s+(?<noun>" + EnNouns + @")(?![\w\\/-]|\.\w)",
        Options);

    private static readonly Regex EnPronoun = new(
        @"(?<![\w\\/.-])(?<p>it|that|this|them|those)(?![\w\\/-]|\.\w)", Options);

    private const string HiNouns =
        @"files|file|folders|folder|directory|documents|document|windows|window|apps|app|applications|application|programs|program|reminders|reminder|tabs|tab";

    private static readonly Regex HiDemonstrative = new(
        @"(?<![\p{L}\p{N}])(?<det>us|is|usi|isi|woh|wo|yeh|ye)\s+(?:(?<w>wala|wali|wale)\s+)?(?<noun>" + HiNouns + @")(?![\p{L}\p{N}])",
        Options);

    private static readonly Regex HiWala = new(
        @"(?<![\p{L}\p{N}])(?:woh|wo|yeh|ye|us|is)\s+(?<w>wala|wali|wale)(?:\s+(?<noun>" + HiNouns + @"))?(?![\p{L}\p{N}])",
        Options);

    private static readonly Regex HiOrdinal = new(
        @"(?<![\p{L}\p{N}])(?<ord>pehla|pehle|pehli|pehley|dusra|dusre|dusri|doosra|doosre|doosri|teesra|teesre|teesri|aakhri|akhri|akhiri)\s+" +
        @"(?:(?<w>wala|wali|wale)\s+)?(?<noun>" + HiNouns + @"|result|results)?(?![\p{L}\p{N}])",
        Options);

    private static readonly Regex HiOrdinalWala = new(
        @"(?<![\p{L}\p{N}])(?<ord>pehla|pehle|pehli|pehley|dusra|dusre|dusri|doosra|doosre|doosri|teesra|teesre|teesri|aakhri|akhri|akhiri)\s+(?<w>wala|wali|wale)(?![\p{L}\p{N}])",
        Options);

    // "usko band kar do", "ise kholo". "use" is left out: it is an ordinary English word.
    private static readonly Regex HiPronoun = new(
        @"(?<![\p{L}\p{N}])(?<p>isko|ise|isey|usko|usey|inko|inhe|inhen|unko|unhe|unhen|इसे|इसको|उसे|उसको|इन्हें|उन्हें)(?![\p{L}\p{N}])",
        Options);

    public ContextReference Analyze(string? input, Guid sessionId, IEntityContextTracker tracker)
    {
        if (string.IsNullOrWhiteSpace(input) || InputCommandParser.NamedShortcut(input) is not null)
            return ContextReference.None;

        var masked = Quoted.Replace(input, match => new string('"', match.Length));

        string? noun = null;
        var plural = false;
        var ordinal = false;
        var other = false;
        string? referent = null;

        if (EnDemonstrative.Match(masked) is { Success: true } demo)
        {
            var det = demo.Groups["det"].Value.ToLowerInvariant();
            noun = demo.Groups["noun"].Value.ToLowerInvariant();
            // "this window/tab/app" is the window on screen now, not a back-reference.
            if (det == "this" && IsCurrentThing(noun)) return ContextReference.None;
            plural = IsPluralNoun(noun);
            referent = demo.Value;
            noun = SingularNoun(noun);
        }
        else if (EnOrdinal.Match(masked) is { Success: true } enOrd)
        {
            ordinal = true;
            noun = enOrd.Groups["noun"].Success ? SingularNoun(enOrd.Groups["noun"].Value.ToLowerInvariant()) : null;
            referent = enOrd.Value;
        }
        else if (EnPrevious.Match(masked) is { Success: true } enPrev)
        {
            ordinal = true;
            noun = enPrev.Groups["noun"].Success ? SingularNoun(enPrev.Groups["noun"].Value.ToLowerInvariant()) : null;
            referent = enPrev.Value;
        }
        else if (EnOther.Match(masked) is { Success: true } enOther)
        {
            other = true;
            noun = enOther.Groups["noun"].Success ? SingularNoun(enOther.Groups["noun"].Value.ToLowerInvariant()) : null;
            referent = enOther.Value;
        }
        else if (EnPluralCue.Match(masked) is { Success: true } enPlural)
        {
            plural = true;
            noun = SingularNoun(enPlural.Groups["noun"].Value.ToLowerInvariant());
            referent = enPlural.Value;
        }
        else if (HiOrdinalWala.Match(masked) is { Success: true } hiOrdWala)
        {
            ordinal = true;
            referent = hiOrdWala.Value;
        }
        else if (HiOrdinal.Match(masked) is { Success: true } hiOrd &&
                 (hiOrd.Groups["w"].Success || hiOrd.Groups["noun"].Success))
        {
            ordinal = true;
            noun = hiOrd.Groups["noun"].Success ? SingularNoun(hiOrd.Groups["noun"].Value.ToLowerInvariant()) : null;
            referent = hiOrd.Value;
        }
        else if (HiDemonstrative.Match(masked) is { Success: true } hiDemo)
        {
            noun = SingularNoun(hiDemo.Groups["noun"].Value.ToLowerInvariant());
            plural = IsPluralNoun(hiDemo.Groups["noun"].Value.ToLowerInvariant());
            referent = hiDemo.Value;
        }
        else if (HiWala.Match(masked) is { Success: true } hiWala)
        {
            noun = hiWala.Groups["noun"].Success ? SingularNoun(hiWala.Groups["noun"].Value.ToLowerInvariant()) : null;
            referent = hiWala.Value;
        }
        else if (HiPronoun.Match(masked) is { Success: true } hiPronoun)
        {
            referent = hiPronoun.Value;
        }
        else if (PronounResolver.HasBackReference(masked))
        {
            var pronoun = EnPronoun.Match(masked);
            if (!pronoun.Success) return ContextReference.None;
            var word = pronoun.Groups["p"].Value.ToLowerInvariant();
            plural = word is "them" or "those";
            referent = pronoun.Value;
        }
        else
        {
            return ContextReference.None;
        }

        var compatible = NounTypes(noun) ?? InferTypesFromCommand(masked);
        // A bare pronoun with no action verb ("what is it") is ordinary conversation, not an action target.
        if (noun is null && !ordinal && !other && compatible is null)
            return ContextReference.None;

        return Resolve(sessionId, tracker, compatible, noun, referent ?? string.Empty, plural, ordinal, other);
    }

    private static ContextReference Resolve(
        Guid sessionId, IEntityContextTracker tracker, IReadOnlyList<EntityType>? compatibleTypes,
        string? noun, string referent, bool plural, bool ordinal, bool other)
    {
        var active = tracker.Query(sessionId, typeFilter: null, limit: ScanLimit);
        var compatible = compatibleTypes is { Count: > 0 }
            ? active.Where(entity => compatibleTypes.Contains(entity.Type)).ToList()
            : active.ToList();
        var types = compatibleTypes is { Count: > 0 } ? compatibleTypes : [];

        var distinct = DistinctIdentities(compatible);

        if (distinct.Count == 0)
        {
            var status = ContextReferenceStatus.Unresolved;
            var aging = tracker as IEntityContextAging;
            var expiredMatch = aging is not null && (compatibleTypes is null || compatibleTypes.Count == 0
                ? aging.QueryIncludingStale(sessionId, null, ScanLimit).Any(entity =>
                    !active.Any(current => current.Type == entity.Type &&
                        string.Equals(current.Identifier, entity.Identifier, StringComparison.OrdinalIgnoreCase)))
                : compatibleTypes.Any(type => aging.QueryIncludingStale(sessionId, type, ScanLimit).Any(entity =>
                    !active.Any(current => current.Type == entity.Type &&
                        string.Equals(current.Identifier, entity.Identifier, StringComparison.OrdinalIgnoreCase)))));
            if (expiredMatch)
                status = ContextReferenceStatus.Expired;
            else if (active.Count > 0 && compatibleTypes is { Count: > 0 })
                status = ContextReferenceStatus.Incompatible;
            return new ContextReference(status, types, null, null, BuildCandidates(active, types, max: 0),
                referent, plural, ordinal);
        }

        if (distinct.Count == 1)
        {
            var only = distinct[0];
            return new ContextReference(ContextReferenceStatus.Resolved, types, only.Type, only.Identifier, [],
                referent, plural, ordinal);
        }

        if (other && distinct.Count == 2)
        {
            var alternative = distinct[1];
            return new ContextReference(ContextReferenceStatus.Resolved, types, alternative.Type,
                alternative.Identifier, [], referent, plural, ordinal);
        }

        // Ordinals over more than one candidate have no stable, user-visible ordering here; never guess.
        return new ContextReference(ContextReferenceStatus.Ambiguous, types, null, null,
            BuildCandidates(compatible, types, ContextualClarification.MaxCandidateLabels), referent, plural, ordinal);
    }

    private static List<EntityReference> DistinctIdentities(IReadOnlyList<EntityReference> entities)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<EntityReference>();
        foreach (var entity in entities)
            if (seen.Add(entity.Identifier))
                result.Add(entity);
        return result;
    }

    private static List<ContextCandidate> BuildCandidates(
        IReadOnlyList<EntityReference> entities, IReadOnlyList<EntityType> types, int max)
    {
        if (max <= 0) return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<ContextCandidate>();
        foreach (var entity in entities)
        {
            if (types.Count > 0 && !types.Contains(entity.Type)) continue;
            var label = Label(entity);
            if (!seen.Add(label)) continue;
            candidates.Add(new ContextCandidate(entity.Type, label));
            if (candidates.Count >= max) break;
        }
        return candidates;
    }

    /// <summary>A short label the user already knows the entity by; never full private paths or ids.</summary>
    private static string Label(EntityReference entity)
    {
        var identifier = entity.Identifier?.Trim() ?? string.Empty;
        switch (entity.Type)
        {
            case EntityType.File:
            case EntityType.Folder:
                var trimmed = identifier.TrimEnd('\\', '/');
                var name = Path.GetFileName(trimmed);
                return string.IsNullOrWhiteSpace(name) ? ContextualClarification.What([entity.Type]) : name;
            case EntityType.Reminder:
                return "reminder";
            case EntityType.Browser:
                return Uri.TryCreate(identifier, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)
                    ? uri.Host : "browser";
            case EntityType.Application:
            case EntityType.Window:
            case EntityType.Process:
                return Path.IsPathRooted(identifier) ? Path.GetFileName(identifier) : identifier;
            default:
                return identifier;
        }
    }

    private static bool IsCurrentThing(string noun) =>
        noun is "window" or "windows" or "tab" or "tabs" or "app" or "apps" or "application"
            or "applications" or "program" or "programs";

    private static bool IsPluralNoun(string noun) =>
        noun.EndsWith("s", StringComparison.OrdinalIgnoreCase) && !noun.EndsWith("ss", StringComparison.OrdinalIgnoreCase);

    private static string SingularNoun(string noun) =>
        noun switch
        {
            "files" => "file",
            "folders" => "folder",
            "directories" => "directory",
            "documents" => "document",
            "windows" => "window",
            "apps" => "app",
            "applications" => "application",
            "programs" => "program",
            "reminders" => "reminder",
            "tabs" => "tab",
            "items" => "item",
            "results" => "result",
            _ => noun
        };

    private static IReadOnlyList<EntityType>? NounTypes(string? noun) =>
        noun switch
        {
            "file" or "document" => [EntityType.File],
            "folder" or "directory" => [EntityType.Folder],
            "window" or "app" or "application" or "program" => [EntityType.Window, EntityType.Application],
            "tab" => [EntityType.Window, EntityType.Application, EntityType.Browser],
            "reminder" => [EntityType.Reminder],
            "process" => [EntityType.Process, EntityType.Application],
            _ => null
        };

    /// <summary>The entity types the command's own verb expects, so a file request never takes an app.</summary>
    private static IReadOnlyList<EntityType>? InferTypesFromCommand(string input)
    {
        var lower = input.ToLowerInvariant();
        if (HasWord(lower, "close") || HasWord(lower, "minimize") || HasWord(lower, "minimise") ||
            HasWord(lower, "maximize") || HasWord(lower, "maximise") || HasWord(lower, "focus") ||
            HasWord(lower, "restore") || HasWord(lower, "bring") || HasWord(lower, "switch") ||
            HasWord(lower, "band") || HasWord(lower, "bandh") || HasWord(lower, "बंद"))
            return [EntityType.Window, EntityType.Application];
        if (HasWord(lower, "kill") || HasWord(lower, "terminate"))
            return [EntityType.Process, EntityType.Application];
        if (HasWord(lower, "cancel") || HasWord(lower, "snooze") || HasWord(lower, "reschedule") ||
            HasWord(lower, "postpone") || HasWord(lower, "remind"))
            return [EntityType.Reminder];
        if (HasWord(lower, "open") || HasWord(lower, "kholo") || HasWord(lower, "khol") || HasWord(lower, "खोलो"))
            return [EntityType.File, EntityType.Folder, EntityType.Window, EntityType.Application];
        if (HasWord(lower, "delete") || HasWord(lower, "read") || HasWord(lower, "rename") ||
            HasWord(lower, "move") || HasWord(lower, "copy") || HasWord(lower, "size") ||
            HasWord(lower, "contents") || HasWord(lower, "padho") || HasWord(lower, "hatao"))
            return [EntityType.File, EntityType.Folder];
        return null;
    }

    private static bool HasWord(string text, string word)
    {
        var index = 0;
        while ((index = text.IndexOf(word, index, StringComparison.Ordinal)) >= 0)
        {
            var leftOk = index == 0 || !char.IsLetter(text[index - 1]);
            var after = index + word.Length;
            var rightOk = after >= text.Length || !char.IsLetter(text[after]);
            if (leftOk && rightOk) return true;
            index += word.Length;
        }
        return false;
    }
}
