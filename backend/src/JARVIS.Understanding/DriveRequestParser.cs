using System.Text.RegularExpressions;
using JARVIS.Contracts.Capabilities;

namespace JARVIS.Understanding;

public enum DriveMetric
{
    None,
    Free,
    Used,
    Total,
    Percentage
}

/// <summary>
/// One parsed disk-information request: which drives were explicitly named, which were excluded,
/// whether all drives were requested, and which measure was asked for. Pure text interpretation;
/// no file-system access.
/// </summary>
public sealed record DriveRequest(
    IReadOnlyList<string> Drives,
    IReadOnlyList<string> ExcludeDrives,
    bool AllDrives,
    DriveMetric Metric,
    bool IsAmbiguous = false,
    string? AmbiguityReason = null)
{
    public const string AmbiguousMessage = "Which drive do you mean? Please name a drive letter, such as D:.";

    public bool IsUnscoped => Drives.Count == 0 && ExcludeDrives.Count == 0;

    public Dictionary<string, object> ToArguments()
    {
        var arguments = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        if (IsAmbiguous) return arguments;
        if (Drives.Count == 1) arguments["drive"] = Drives[0];
        else if (Drives.Count > 1) arguments["drives"] = Drives.ToArray();
        if (ExcludeDrives.Count > 0) arguments["excludeDrives"] = ExcludeDrives.ToArray();
        if (Metric != DriveMetric.None) arguments["metric"] = Metric.ToString().ToLowerInvariant();
        return arguments;
    }
}

/// <summary>
/// Recognizes disk-information requests and extracts their drive scope in English, Hindi and
/// Hinglish. This is the single place that knows drive-reference grammar, so the deterministic
/// matcher, request structure and the result-reasoning adapter agree on the same drive identity.
/// </summary>
public static class DriveRequestParser
{
    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    private static readonly Regex NonDiskTopic = new(
        @"\b(?:time|date|cpu|processor|ram|memory|battery|weather|forecast|reminder|reminders|volume|brightness|window|windows|process|processes|application|applications|apps?|files?|folders?)\b|समय|तारीख|बैटरी|मौसम|रिमाइंडर", Opt);

    private static readonly Regex ActionVerb = new(
        @"\b(?:open|launch|start|run|close|quit|exit|minimi[sz]e|maximi[sz]e|restore|focus|switch|play|pause|resume|stop|type|write|create|delete|remove|rename|copy|move|remind|send|email|shutdown|restart|lock|sleep|mute|unmute|increase|decrease|set|toggle|clear|clean|cleanup|empty|format|wipe|erase|eject|mount|unmount)\b|\bfree\s+up\b|\b(?:kholo|kholna|kholiye|chalao|chalana|band\s+karo|likho|likhna|bhejo|bajao|bajana|badlo|badalna)\b|खोलो|खोलना|चलाओ|बंद\s+करो|लिखो|भेजो|बजाओ|बदलो", Opt);

    private static readonly Regex DriveObject = new(
        @"\b(?:disks?|storage|drives?|hdd|ssd)\b|डिस्क|ड्राइव|स्टोरेज", Opt);

    private static readonly Regex StorageCue = new(
        @"\b(?:space|storage|disks?|capacity|usage|used|free|available|total|percentage|percent|left|remaining|info|information|status|details|report|jagah|khali|khaali|upyog|upayog|kitni|kitna)\b|जगह|स्टोरेज|डिस्क|ड्राइव|स्पेस|खाली|ख़ाली|उपलब्ध|उपयोग|कुल|क्षमता|प्रतिशत|परसेंट|कितनी|कितना|जानकारी", Opt);

    private static readonly Regex AllDrivesCue = new(
        @"\b(?:all|every|each)\s+(?:(?:the|my|our)\s+)?(?:(?:available|supported|fixed|local|mounted|present)\s+)*(?:drives?|disks?|storage)\b|\b(?:sabhi|sab|saare|sare)\s+(?:(?:available|maujood)\s+)?(?:drives?|disks?)\b|सभी\s+(?:उपलब्ध\s+)?(?:ड्राइव|डिस्क)|सारी\s+(?:ड्राइव|डिस्क)", Opt);

    private static readonly Regex ListCue = new(
        @"\b(?:list|show|check|display|get|tell\s+me)\s+(?:(?:all|the|my|available|fixed|supported)\s+)*drives?\b|\bhow\s+many\s+drives?\b|\bkitni\s+drives?\b|कितनी\s+ड्राइव|\bdrives?\s+(?:list|info|information|status|details)\b", Opt);

    private static readonly Regex ConceptQuestion = new(
        @"^(?:what(?:\s+is|'s)|define|meaning\s+of)\s+(?:a\s+|the\s+)?(?:disk|storage|drive)\s*\??$", Opt);

    private static readonly Regex OnlyCue = new(@"\b(?:only|just)\b|\b(?:sirf|sifr)\b|केवल|सिर्फ", Opt);

    private static readonly Regex PrefixExclude = new(
        @"\b(?:except(?:\s+for)?|excluding|exclude|other\s+than|apart\s+from|besides|but\s+not|not\s+including|without|leave\s+out|skip)\b", Opt);

    private static readonly Regex PostfixExclude = new(
        @"\b(?:ke\s+alawa|ke\s+alava|ke\s+siwa|ke\s+siva|ke\s+bina|chhod\s+kar|chhod\s+ke|chod\s+kar|chod\s+ke|ko\s+chhod|ko\s+chod|se\s+alawa|se\s+alava|sivay|siva|alawa|alava)\b|के\s+(?:अलावा|सिवा|बिना)|छोड़\s*(?:कर|के|दो)|छोड़कर|को\s+छोड़|से\s+(?:अलावा|सिवा)|सिवाय|अलावा", Opt);

    private static readonly Regex ColonDrive = new(
        @"(?<![\p{L}\p{N}])(?<l>[A-Za-z])\s*:(?![\\/]?[\p{L}\p{N}])", Opt);

    private static readonly Regex DriveBeforeWord = new(
        @"(?<![\p{L}\p{N}])(?<l>[C-HJ-Zc-hj-z])\s*[-–]?\s*(?:drives?|disks?|ड्राइव|डिस्क)(?![\p{L}])", Opt);

    private static readonly Regex DriveAfterWord = new(
        @"\b(?:drives?|disks?|ड्राइव|डिस्क)\s+(?:letter\s+|no\.?\s*|number\s+)?(?<l>[C-HJ-Zc-hj-z])(?![\p{L}\p{N}])", Opt);

    private static readonly Regex DevanagariDrive = new(
        @"(?<![\p{L}\p{M}])(?<l>सी|डी|एफ|जी|एच|बी|ई)(?![\p{L}\p{M}])", Opt);

    private static readonly Regex StandaloneLetter = new(
        @"(?<![\p{L}\p{N}.\\/:])(?<l>[C-HJ-Zc-hj-z])(?![\p{L}\p{N}\\/:]|\.(?=[\p{L}\p{N}]))", Opt);

    private static readonly Regex OrdinalDrive = new(
        @"\b(?:first|second|third|fourth|fifth|last|next|previous|primary|main|other|one|two|three|pehla|pehli|dusra|dusri|teesra|teesri)\s+(?:available\s+)?(?:drives?|disks?)\b|\b(?:drives?|disks?)\s+(?:number\s+|no\.?\s*)?(?:\d+|one|two|three|first|second|third|last)\b|(?:पहली|पहला|दूसरी|दूसरा|तीसरी|तीसरा|आखिरी)\s*(?:ड्राइव|डिस्क)", Opt);

    private static readonly Regex UnknownNamedDrive = new(
        @"\b(?:drive|disk)\s+(?<token>[A-Za-z]{2,})\b", Opt);

    private static readonly Regex DefiniteDrive = new(@"\bthe\s+drive\b", Opt);

    private static readonly Regex CoordinateSplit = new(@"\s+(?:and|aur)\s+|\s*&\s*|\s*,\s*", Opt);

    private static readonly Regex Word = new(@"[\p{L}\p{M}]+", Opt);

    private static readonly Regex PercentageWords = new(@"%|\b(?:percent|percentage)\b|प्रतिशत|परसेंट|\bkitne\s*percent\b", Opt);
    private static readonly Regex UsedWords = new(@"\b(?:used|occupied|gaya)\b|इस्तेमाल|उपयोग", Opt);
    private static readonly Regex TotalWords = new(@"\b(?:total|capacity|maximum)\b|कुल|क्षमता", Opt);
    private static readonly Regex FreeWords = new(@"\b(?:free|available|left|remaining|khali|khaali)\b|खाली|ख़ाली|उपलब्ध|जगह", Opt);

    private static readonly Dictionary<string, string> DevanagariLetters = new(StringComparer.Ordinal)
    {
        ["सी"] = "C", ["डी"] = "D", ["ई"] = "E", ["एफ"] = "F", ["जी"] = "G", ["एच"] = "H", ["बी"] = "B",
    };

    private static readonly HashSet<string> BenignWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "check", "show", "list", "display", "tell", "me", "give", "get", "what", "which", "is", "are", "the", "my", "our",
        "all", "only", "available", "free", "space", "storage", "disk", "disks", "drive", "drives", "total", "used", "usage",
        "capacity", "info", "information", "status", "details", "detail", "report", "on", "in", "at", "for", "of", "to",
        "please", "jarvis", "kitni", "kitna", "kitne", "mein", "me", "kis", "ka", "ki", "ke", "ko", "se", "par", "aur",
        "and", "batao", "dikhao", "kya", "hai", "hain", "kaun", "kaunsi", "konsa", "konsi", "except", "excluding", "other",
        "than", "apart", "from", "besides", "but", "not", "including", "without", "jagah", "khali", "khaali", "upyog",
        "upayog", "supported", "fixed", "local", "mounted", "percentage", "percent", "health", "data", "summary", "type",
        "letter", "letters", "has", "have", "much", "how", "many", "does", "do", "this", "that", "there", "any", "be", "give",
        "sabhi", "sab", "saare", "sare", "sari", "maujood", "hdd", "ssd", "volume", "partition", "partitions"
    };

    /// <summary>Parses a disk-information request; null when the text is not one.</summary>
    public static DriveRequest? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        if (trimmed.Length > 240 || trimmed.IndexOfAny(['\n', '\r']) >= 0) return null;
        if (NonDiskTopic.IsMatch(trimmed) || ActionVerb.IsMatch(trimmed) || ConceptQuestion.IsMatch(trimmed)) return null;

        var hasDriveObject = DriveObject.IsMatch(trimmed);
        var hasStorage = StorageCue.IsMatch(trimmed);
        var hasAll = AllDrivesCue.IsMatch(trimmed);
        var hasList = ListCue.IsMatch(trimmed);
        var hasExcludeCue = PrefixExclude.IsMatch(trimmed) || PostfixExclude.IsMatch(trimmed);
        var hasOnlyCue = OnlyCue.IsMatch(trimmed);
        var driveMatches = ExtractDriveMatches(trimmed);
        var hasDriveRef = driveMatches.Count > 0;

        var looksDisk = (hasDriveObject && (hasStorage || hasAll || hasList || hasExcludeCue))
            || (hasDriveRef && (hasStorage || hasAll || hasList || hasExcludeCue || hasOnlyCue));
        if (!looksDisk) return null;
        if (HasNonDiskCoordinate(trimmed)) return null;

        var lower = trimmed.ToLowerInvariant();
        string? ambiguousReason = null;
        if (OrdinalDrive.IsMatch(trimmed) || HasUnknownNamedDrive(trimmed))
            ambiguousReason = DriveRequest.AmbiguousMessage;
        else if (DefiniteDrive.IsMatch(trimmed) && driveMatches.Count == 0 && !hasAll && !hasList)
            ambiguousReason = DriveRequest.AmbiguousMessage;

        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match cue in PrefixExclude.Matches(trimmed))
            foreach (var drive in driveMatches)
                if (drive.Index >= cue.Index + cue.Length) excluded.Add(drive.Label);
        foreach (Match cue in PostfixExclude.Matches(trimmed))
            foreach (var drive in driveMatches)
                if (drive.Index < cue.Index) excluded.Add(drive.Label);

        var includes = new List<string>();
        foreach (var drive in driveMatches)
            if (!excluded.Contains(drive.Label) && !includes.Contains(drive.Label, StringComparer.OrdinalIgnoreCase))
                includes.Add(drive.Label);
        var excludes = driveMatches.Select(drive => drive.Label).Where(excluded.Contains)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        if (ambiguousReason is not null)
            return new DriveRequest(includes, excludes, hasAll, DriveMetric.None, IsAmbiguous: true, AmbiguityReason: ambiguousReason);

        return new DriveRequest(includes, excludes, hasAll || (includes.Count == 0 && excludes.Count > 0), DetectMetric(lower));
    }

    /// <summary>Drive letters mentioned in a text fragment, normalized and in order of appearance.</summary>
    public static IReadOnlyList<string> ExtractDriveLetters(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var matches = ExtractDriveMatches(text);
        var letters = new List<string>();
        foreach (var match in matches)
            if (!letters.Contains(match.Label, StringComparer.OrdinalIgnoreCase)) letters.Add(match.Label);
        return letters;
    }

    private static bool HasUnknownNamedDrive(string text)
    {
        foreach (Match match in UnknownNamedDrive.Matches(text))
        {
            var token = match.Groups["token"].Value;
            if (BenignWords.Contains(token)) continue;
            return true;
        }
        return false;
    }

    private static DriveMetric DetectMetric(string lower)
    {
        if (PercentageWords.IsMatch(lower)) return DriveMetric.Percentage;
        if (UsedWords.IsMatch(lower)) return DriveMetric.Used;
        if (TotalWords.IsMatch(lower)) return DriveMetric.Total;
        if (FreeWords.IsMatch(lower)) return DriveMetric.Free;
        return DriveMetric.None;
    }

    private static List<(int Index, string Label)> ExtractDriveMatches(string text)
    {
        var matches = new List<(int Index, string Label)>();
        void Add(MatchCollection collection, Func<Match, string?> label)
        {
            foreach (Match match in collection)
                if (label(match) is { } value) matches.Add((match.Index, value));
        }
        Add(ColonDrive.Matches(text), m => NormalizeLetter(m.Groups["l"].Value));
        Add(DriveBeforeWord.Matches(text), m => NormalizeLetter(m.Groups["l"].Value));
        Add(DriveAfterWord.Matches(text), m => NormalizeLetter(m.Groups["l"].Value));
        Add(DevanagariDrive.Matches(text), m =>
            DevanagariLetters.TryGetValue(m.Groups["l"].Value, out var mapped) ? mapped + ":" : null);
        Add(StandaloneLetter.Matches(text), m => NormalizeLetter(m.Groups["l"].Value));
        matches.Sort((left, right) => left.Index.CompareTo(right.Index));
        return matches;
    }

    private static string? NormalizeLetter(string letter)
    {
        if (letter.Length != 1 || !char.IsAsciiLetter(letter[0])) return null;
        return DriveLabel.Normalize(letter);
    }

    private static bool HasNonDiskCoordinate(string text)
    {
        var parts = CoordinateSplit.Split(text).Select(part => part.Trim())
            .Where(part => part.Length > 0).ToArray();
        if (parts.Length <= 1) return false;
        return parts.Any(part => !LooksLikeDiskPart(part));
    }

    private static bool LooksLikeDiskPart(string part)
    {
        if (DriveObject.IsMatch(part) || StorageCue.IsMatch(part)) return true;
        var driveMatches = ExtractDriveMatches(part);
        if (driveMatches.Count == 0) return false;
        foreach (Match word in Word.Matches(part))
        {
            var value = word.Value;
            if (value.Length == 1 && NormalizeLetter(value) is not null) continue;
            if (BenignWords.Contains(value)) continue;
            return false;
        }
        return true;
    }
}
