using System.Text.RegularExpressions;

namespace JARVIS.Understanding;

/// <summary>What a back-reference says it points at ("that file"); Any for a bare "it".</summary>
public enum ReferredEntity { Any, Application, File, Folder }

/// <summary>
/// A clause of a multi-step command that points back at something an earlier step opened, created
/// or found: "bring it into focus", "close that application", "isko minimize karo", "उसे सामने लाओ".
///
/// <see cref="Text"/> is the same clause with the referring words replaced by <see cref="Placeholder"/>.
/// Matching that text with the ordinary command rules shows which argument the reference fills, so the
/// orchestrator can bind that argument to the earlier step's typed output. Nothing here knows about a
/// particular verb or application.
/// </summary>
public sealed record SegmentReference(string Text, ReferredEntity Entity, bool Plural, bool Definite)
{
    public const string Placeholder = "EarlierStepTarget";

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string AppNoun = @"applications?|apps?|programs?|windows?|ऐप|एप|विंडो|विन्डो|खिड़की";
    private const string FileNoun = @"files?|documents?|फ़ाइल|फाइल";
    private const string FolderNoun = @"folders?|directory|फ़ोल्डर|फोल्डर";

    // "that application", "the same file", "its contents". "this window/app" is the one on screen now.
    // "the folder" counts only when nothing after it makes it a name ("the folder Reports").
    private static readonly Regex NounPhrase = new(
        @"\b(?:(?:that|those|the\s+same)\s+(?:(?<app>" + AppNoun + @")|(?<file>" + FileNoun + @")|(?<folder>" + FolderNoun + @"))" +
        @"|(?:this|these)\s+(?:(?<file>" + FileNoun + @")|(?<folder>" + FolderNoun + @"))" +
        @"|(?<definite>the)\s+(?:(?<app>" + AppNoun + @")|(?<file>" + FileNoun + @")|(?<folder>" + FolderNoun + @"))(?=\s*[.!?]?$|\s+(?:(?:in)?to|from)\s)" +
        @"|(?<file>its\s+(?:contents?|text)))(?!\w)", Options);

    private static readonly Regex Pronoun = new(@"\b(?<p>it|that|this|them|those)\b", Options);

    // Hindi and Hinglish put the object first and the verb last, so "use" is a pronoun only
    // when such a verb ends the clause ("use minimize karo", never "use chrome").
    private static readonly Regex HindiObject = new(
        @"^(?:(?:ab|abhi|अब|अभी|kripya|कृपया)\s+)?(?:(?:usi|isi|us|is|उसी|इसी|उस|इस)\s+(?:(?<app>" + AppNoun + @")|(?<file>" + FileNoun + @")|(?<folder>" + FolderNoun + @"))(?:\s+(?:ko|को))?" +
        @"|isko|ise|isey|usko|use|usey|इसको|इसे|उसको|उसे|(?<plural>inko|inhe|inhen|unko|unhe|unhen|इन्हें|उन्हें|इनको|उनको))" +
        @"\s+(?<rest>\S.*?(?:\s|^)?(?:karo|kar\s+do|kar\s+de|kardo|lao|laao|le\s+aao|kholo|khol\s+do|padho|करो|कर\s+दो|कर\s+दे|लाओ|ले\s+आओ|खोलो|खोल\s+दो|पढ़ो))[.!?।]*$", Options);

    private static readonly Regex Quoted = new(@"(?<!\w)(?:""[^""]*""|'[^']*'|‘[^’]*’|“[^”]*”)", RegexOptions.CultureInvariant);

    /// <summary>The reference in a clause, or null when the clause names its own target.</summary>
    public static SegmentReference? Find(string clause)
    {
        // "save it", "copy that" are key presses on the window in front, not references.
        if (string.IsNullOrWhiteSpace(clause) || InputCommandParser.NamedShortcut(clause) is not null)
            return null;

        var hindi = FindHindi(clause);
        if (hindi is not null) return hindi;

        // A quoted name is never a reference; blanking it keeps the positions unchanged.
        var searchable = Quoted.Replace(clause, quoted => new string('"', quoted.Length));
        var noun = NounPhrase.Match(searchable);
        if (noun.Success)
            return new(Replace(clause, noun), EntityOf(noun),
                Regex.IsMatch(noun.Value, @"^th(?:o|e)se\b", Options), noun.Groups["definite"].Success);

        var pronoun = Pronoun.Match(searchable);
        return pronoun.Success && PronounResolver.RefersBack(searchable, pronoun.Value)
            ? new(Replace(clause, pronoun), ReferredEntity.Any,
                pronoun.Value.ToLowerInvariant() is "them" or "those", false)
            : null;
    }

    /// <summary>A Hindi or Hinglish reference ("isko band karo"), or null.</summary>
    internal static SegmentReference? FindHindi(string clause)
    {
        var match = HindiObject.Match(clause.Trim());
        return match.Success
            ? new($"{Placeholder} {match.Groups["rest"].Value}", EntityOf(match), match.Groups["plural"].Success, false)
            : null;
    }

    /// <summary>True when the clause is a known command once its reference is given a value.</summary>
    public static bool IsCommand(string clause) =>
        Find(clause) is { } reference && DeterministicCommandMatcher.TryMatch(reference.Text) is { } match &&
        match.Entities.Values.Any(IsPlaceholder);

    public static bool IsPlaceholder(object? value) =>
        value is string text && text.Trim().Equals(Placeholder, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when an argument is only a referring word. Nothing resolved it, so it must never be used
    /// as a name: "minimize it" would otherwise act on any window with "it" in its title.
    /// </summary>
    public static bool IsUnresolved(object? value) =>
        value is string text && (IsPlaceholder(text) ||
            UnresolvedWords.Contains(Regex.Replace(text.Trim().TrimEnd('.', '!', '?', '।'), @"\s+", " ")));

    private static readonly HashSet<string> UnresolvedWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "it", "that", "them", "those", "on it", "to it",
        "that app", "that application", "that program", "that window", "that file", "that folder", "those windows", "those files",
        "isko", "ise", "usko", "use", "isey", "usey", "inko", "unko", "inhe", "unhe",
        "इसे", "इसको", "उसे", "उसको", "इन्हें", "उन्हें"
    };

    private static ReferredEntity EntityOf(Match match) =>
        match.Groups["app"].Success ? ReferredEntity.Application
        : match.Groups["file"].Success ? ReferredEntity.File
        : match.Groups["folder"].Success ? ReferredEntity.Folder
        : ReferredEntity.Any;

    private static string Replace(string clause, Match match) =>
        clause[..match.Index] + Placeholder + clause[(match.Index + match.Length)..];
}
