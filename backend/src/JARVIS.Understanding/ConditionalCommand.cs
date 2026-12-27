using System.Globalization;
using System.Text.RegularExpressions;

namespace JARVIS.Understanding;

/// <summary>What a condition asks about. Anything JARVIS has no reading for is <see cref="Unknown"/>.</summary>
public enum ConditionKind { Unknown, BatteryLevel, BatteryCharging, Raining, PathExists, AppOpen, PreviousStepFailed }

/// <param name="Subject">The path, app or place the condition names.</param>
/// <param name="Negated">True when the action needs the opposite ("is not running", "unless").</param>
public sealed record Condition(
    ConditionKind Kind, string Text, string? Subject = null, bool Negated = false,
    double Level = 0, bool Below = false, bool Folder = false);

/// <summary>
/// "If the battery is below 20%, tell me", "open Calculator only if it is not already running",
/// "agar baarish ho rahi hai to calculator kholo": an action that depends on a check.
/// Parsing only. The orchestrator checks the condition once, through the ordinary capabilities, and
/// runs the action as an ordinary request when the answer is known to be yes.
/// </summary>
public sealed record ConditionalCommand(Condition Condition, string Action, string? Otherwise)
{
    private const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline;

    private const string Courtesy = @"^(?:(?:(?:hey|ok|okay)\s+)?jarvis[,\s]+)?(?:(?:please|can\s+you|could\s+you|would\s+you|zara)\s+)*";

    private static readonly Regex Leading = new(
        Courtesy + @"(?:(?<unless>unless)|if)\s+(?<rest>\S.*)$", O);
    private static readonly Regex LeadingHindi = new(
        Courtesy + @"(?:agar|अगर|यदि)\s+(?<condition>.+?)\s*,?\s+(?:to|toh|tab|तो|तब)\s+(?<action>\S.*)$", O);
    private static readonly Regex Trailing = new(
        Courtesy + @"(?<action>\S.*?)\s*,?\s+(?:(?:but\s+)?only\s+if|(?<unless>unless)|if)\s+(?<condition>\S.*)$", O);
    private static readonly Regex Else = new(
        @"^(?<action>.+?)\s*[,;.]?\s+(?:otherwise|or\s+else|else|if\s+not|nahi\s+to|nahin\s+to|warna|नहीं\s+तो|वरना)\s*,?\s+(?<otherwise>\S.*)$", O);

    private static readonly Regex TellMe = new(
        @"^(?:(?:please\s+)?(?:(?:tell|notify|warn|alert|inform)\s+me|let\s+me\s+know)(?:\s+(?:so|about\s+it|please))?|(?:mujhe\s+)?(?:batao|bata\s+do|bata\s+dena|batana)|(?:मुझे\s+)?(?:बताओ|बता\s+दो|बता\s+देना|बताना))$", O);
    private static readonly Regex Stop = new(@"^(?:stop|abort|cancel|do\s+not\s+continue|don['’]t\s+continue|ruk\s+jao|रुक\s+जाओ)(?:\s+(?:there|here|it|everything))?$", O);

    // After these the rest of the sentence is text, a question or a search, not a condition:
    // "type call me if it is raining", "search what to do if it is raining", "tell me if it is raining".
    private static readonly Regex TakesText = new(
        @"^(?:type|write|say|search|google|look\s+up|find|ask|remember|note|save|jot|make\s+a\s+note|take\s+a\s+note|message|email|send|reply|translate|summari[sz]e|draft|generate|explain|tell|let\s+me\s+know|notify|check|see|show|play|remind|wake|what|who|why|how|when|where|which|is|are|do|does|did|will|would|should|can|could|i|it|there)\b", O);
    private static readonly Regex NotACondition = new(
        @"^(?:you\s+(?:can|could|want|like|don['’]?t\s+mind|please|would)|possible|needed|necessary|available|so|not|any|i\s+(?:say|ask|tell)\b.*|(?:any\s+|a\s+)?(?:step|action)\s+fails.*|(?:opening|the\s+launch)\s+fails.*)\b", O);

    public bool TellsTheReading => TellMe.IsMatch(Action);
    public bool OnlyStops => Stop.IsMatch(Action);
    /// <summary>"Check whether X is running": reports the condition's reading either way, read-only.</summary>
    public bool ReportsCondition { get; init; }

    private static readonly Regex ConditionQuestion = new(
        Courtesy + @"(?:(?:please|just)\s+)*(?:check|see|find\s+out|tell\s+me|let\s+me\s+know|verify|confirm|batao)\s+(?<whether>whether|if)\s+(?<condition>\S.*?)\s*[?.!।]*$", O);

    /// <summary>
    /// "Check whether Notepad is running" / "tell me if it exists": a direct read-only question
    /// about a known condition kind. Returns null for anything outside the condition whitelist.
    /// </summary>
    public static ConditionalCommand? TryParseConditionQuery(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 400) return null;
        var t = Regex.Replace(text.Trim(), @"\s+", " ").TrimEnd('.', '!', '।', ' ');
        if (ReminderCommandParser.IsCreate(t)) return null;
        if (!Regex.IsMatch(CompoundCommandParser.MaskQuotedArguments(t), @"\b(?:whether|if)\b", O)) return null;
        var match = ConditionQuestion.Match(t);
        if (!match.Success) return null;
        var condition = ReadCondition(match.Groups["condition"].Value.Trim(), "");
        if (condition.Kind == ConditionKind.Unknown) return null;
        return new ConditionalCommand(condition, "tell me", null) { ReportsCondition = true };
    }

    public static ConditionalCommand? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 600 ||
            !Regex.IsMatch(text, @"\b(?:if|unless|agar)\b|अगर|यदि", O)) return null;
        var t = Regex.Replace(text.Trim(), @"\s+", " ").TrimEnd('.', '!', '।', ' ');
        // A question mark asks; "could you open it if it is closed?" still requests.
        if (t.EndsWith('?') && !Regex.IsMatch(t, @"^(?:can|could|would)\s+you\b", O)) return null;
        t = t.TrimEnd('?', ' ');
        // A reminder keeps its whole sentence, and "X, and if any step fails stop" is a failure rule.
        if (ReminderCommandParser.IsCreate(t)) return null;
        // The same words inside quotes are text.
        if (!Regex.IsMatch(CompoundCommandParser.MaskQuotedArguments(t), @"\b(?:if|unless|agar)\b|अगर|यदि", O)) return null;

        var hindi = LeadingHindi.Match(t);
        if (hindi.Success)
            return Build(hindi.Groups["condition"].Value, hindi.Groups["action"].Value, unless: false, known: false);

        var leading = Leading.Match(t);
        if (leading.Success)
            return FromLeading(leading.Groups["rest"].Value, leading.Groups["unless"].Success);

        var trailing = Trailing.Match(CompoundCommandParser.ReadFailureInstruction(t)?.Actions ?? t);
        if (!trailing.Success) return null;
        var action = trailing.Groups["action"].Value;
        if (TakesText.IsMatch(action) || !IsAction(action)) return null;
        // "open notepad and if it is raining …" joins another request in front of the condition.
        if (Regex.IsMatch(action, @"(?:\b(?:and|then|but|aur)|[,;.])$", O)) return null;
        return Build(trailing.Groups["condition"].Value, action, trailing.Groups["unless"].Success, known: false);
    }

    private static ConditionalCommand? FromLeading(string rest, bool unless)
    {
        // A comma or "then" ends the condition. Quoted paths may hold commas.
        foreach (Match joint in Regex.Matches(rest, @"""[^""]*""|(?<joint>\s*,\s*(?:then\s+)?|\s+then\s+)", O))
        {
            if (!joint.Groups["joint"].Success) continue;
            var condition = rest[..joint.Index];
            var action = rest[(joint.Index + joint.Length)..];
            if (Build(condition, action, unless, known: true) is { } exact) return exact;
            return IsAction(action) ? Build(condition, action, unless, known: false) : null;
        }
        // "if it is raining open calculator": only a condition that is recognised whole ends here.
        for (var space = rest.IndexOf(' '); space > 0; space = rest.IndexOf(' ', space + 1))
            if (IsAction(rest[(space + 1)..]) && Build(rest[..space], rest[(space + 1)..], unless, known: true) is { } found)
                return found;
        return null;
    }

    private static bool IsAction(string text)
    {
        var action = Regex.Replace(text.Trim(), @"^(?:please|just|then|also)\s+", "", O);
        return TellMe.IsMatch(action) || Stop.IsMatch(action) ||
               CompoundCommandParser.StartsWithActionVerb(action.ToLowerInvariant() + " ") ||
               DeterministicCommandMatcher.TryMatch(action) is not null ||
               CompoundCommandParser.ProhibitedActionText(action) is not null;
    }

    private static ConditionalCommand? Build(string condition, string action, bool unless, bool known)
    {
        condition = condition.Trim(' ', ',');
        action = action.Trim(' ', ',');
        if (condition.Length == 0 || action.Length == 0 || NotACondition.IsMatch(condition)) return null;
        string? otherwise = null;
        var split = Else.Match(action);
        if (split.Success)
            (action, otherwise) = (split.Groups["action"].Value.Trim(' ', ','), split.Groups["otherwise"].Value.Trim());
        action = Regex.Replace(action, @"^(?:please|then|just)\s+", "", O);

        var read = ReadCondition(condition, action);
        if (read.Kind == ConditionKind.Unknown && (known || !IsAction(action))) return null;
        if (unless) read = read with { Negated = !read.Negated };
        return new ConditionalCommand(read, Resolve(action, read), otherwise is null ? null : Resolve(otherwise, read));
    }

    /// <summary>"if X is running, close it", "if C:\a.txt exists, read it": the action means the condition's subject.</summary>
    private static string Resolve(string action, Condition condition)
    {
        if (condition.Subject is not { } subject || condition.Kind is not (ConditionKind.PathExists or ConditionKind.AppOpen))
            return action;
        var name = condition.Kind == ConditionKind.PathExists ? $"\"{subject}\"" : subject;
        return Regex.Replace(action, @"^(?<verb>(?:open|read|close|show|minimi[sz]e|maximi[sz]e|restore|delete|launch|start)\s+)(?:it|that|this|(?:the|that)\s+(?:file|folder|app))$",
            m => m.Groups["verb"].Value + name, O);
    }

    private const string Percent = @"(?<n>\d{1,3})\s*(?:%|percent|per\s+cent|प्रतिशत)?";
    private static readonly Regex Battery = new(
        $@"^(?:the\s+|my\s+)?(?:battery|charge)(?:\s+(?:level|percentage|charge))?\s+(?:is\s+|gets\s+|drops\s+|falls\s+|goes\s+)?(?<not>not\s+)?(?:(?<below>below|under|less\s+than|lower\s+than)|(?<above>above|over|more\s+than|higher\s+than|greater\s+than))\s+{Percent}$", O);
    private static readonly Regex BatteryHindi = new(
        $@"^(?:battery|बैटरी)\s+{Percent}\s+(?:se|से)\s+(?:(?<below>kam|neeche|niche|कम|नीचे)|(?<above>zyada|jyada|upar|ज़्यादा|ज्यादा|ऊपर))(?:\s+(?:hai|ho|है|हो))?$", O);
    private static readonly Regex Charging = new(
        @"^(?:the\s+|my\s+)?(?:battery|laptop|computer|pc)\s+(?:is\s+|is(?<not>n['’]t)\s+)(?<not>not\s+)?(?:charging|plugged\s+in)$", O);
    private static readonly Regex Rain = new(
        @"^(?:it\s+is|it['’]s|it(?<not>\s+isn['’]t))\s+(?<not>not\s+)?(?:currently\s+)?raining(?:\s+(?:now|right\s+now|outside))?(?:\s+in\s+(?<place>[\p{L}\p{M} .'-]+))?$|" +
        @"^(?:(?<place>[\p{L}\p{M}]+)\s+(?:mein|me|में)\s+)?(?:bahar\s+|abhi\s+|बाहर\s+|अभी\s+)*(?:baa?rish|बारिश)\s+(?<not>nahi(?:n)?\s+|नहीं\s+)?(?:ho\s+rahi|हो\s+रही)(?:\s+(?:hai|ho|है|हो))?$", O);
    private const string FullPath = @"(?:""(?<path>[a-z]:[\\/][^""]+)""|(?<path>[a-z]:[\\/][^""]*?))";
    private static readonly Regex Exists = new(
        $@"^(?:(?:there\s+is\s+(?:a\s+)?|the\s+)?(?<kind>file|folder|directory)\s+)?(?:at\s+)?{FullPath}(?:\s+(?:(?<not>does\s+not|doesn['’]t)\s+exist|exists|is\s+there|is(?<not>\s+not|n['’]t)\s+there|(?:maujood\s+)?(?<not>nahi(?:n)?\s+)?hai))?$", O);
    private static readonly Regex ItExists = new(
        @"^(?:it|that\s+file|the\s+file|that\s+folder|the\s+folder)\s+(?:(?:already\s+)?exists|(?<not>does\s+not|doesn['’]t)\s+(?:already\s+)?exist)$", O);
    private static readonly Regex Running = new(
        @"^(?<app>\S.*?)\s*(?:is|are|(?<not>isn['’]t|aren['’]t))\s+(?:(?<not>not)\s+)?(?:(?:already|currently|still)\s+)?(?:running|open|opened|(?<not>closed))$|" +
        @"^(?<app>\S.*?)\s+(?:pehle\s+se\s+|पहले\s+से\s+)?(?:(?<not>nahi(?:n)?|नहीं)\s+)?(?:khula|khuli|chal\s+rah[ai]|(?<not>band)|खुला|चल\s+रहा|(?<not>बंद))(?:\s+(?<not>nahi(?:n)?|नहीं))?(?:\s+(?:hai|ho|है|हो))?$", O);
    private static readonly Regex PreviousFailed = new(
        @"^(?:the\s+)?(?:previous|last)\s+(?:operation|step|action|command|task|request)\s+(?:has\s+)?(?:failed|fails|did\s+not\s+work|didn['’]t\s+work)$", O);
    private static readonly Regex OpensApp = new(
        @"^(?:open|launch|start|run|close|quit|exit|minimi[sz]e|maximi[sz]e|restore)\s+(?:(?:the|my)\s+)?(?<app>[^""\\/:]+?)(?:\s+app)?$|^(?<app>[^""\\/:]+?)\s+(?:kholo|chalao|band\s+karo|खोलो|चलाओ|बंद\s+करो)$", O);
    private static readonly Regex AnyPath = new(
        @"""(?<path>[a-z]:[\\/][^""]+)""|(?<path>[a-z]:[\\/]\S(?:[^""]*\.\w{1,8}\b|\S*))", O);

    private static Condition ReadCondition(string text, string action)
    {
        if (text.Contains('=')) return new(ConditionKind.Unknown, text);

        var battery = Battery.Match(text);
        if (!battery.Success) battery = BatteryHindi.Match(text);
        if (battery.Success && int.Parse(battery.Groups["n"].Value, CultureInfo.InvariantCulture) is >= 0 and <= 100 and var level)
            return new(ConditionKind.BatteryLevel, text, Level: level, Below: battery.Groups["below"].Success,
                Negated: battery.Groups["not"].Success);

        var charging = Charging.Match(text);
        if (charging.Success) return new(ConditionKind.BatteryCharging, text, Negated: charging.Groups["not"].Success);

        var rain = Rain.Match(text);
        if (rain.Success)
            return new(ConditionKind.Raining, text, rain.Groups["place"].Success ? rain.Groups["place"].Value.Trim() : null,
                rain.Groups["not"].Success);

        if (PreviousFailed.IsMatch(text)) return new(ConditionKind.PreviousStepFailed, text);

        var exists = Exists.Match(text);
        if (exists.Success)
            return new(ConditionKind.PathExists, text, exists.Groups["path"].Value.Trim(), exists.Groups["not"].Success,
                Folder: exists.Groups["kind"].Value is { Length: > 0 } kind && !kind.Equals("file", StringComparison.OrdinalIgnoreCase));

        var it = ItExists.Match(text);
        if (it.Success)
            return AnyPath.Match(action) is { Success: true } named
                ? new(ConditionKind.PathExists, text, named.Groups["path"].Value, it.Groups["not"].Success)
                : new(ConditionKind.Unknown, text);

        var running = Running.Match(text);
        if (running.Success)
        {
            var app = Regex.Replace(running.Groups["app"].Value.Trim(), @"^(?:the|my)\s+|\s+app$", "", O);
            if (Regex.IsMatch(app, @"^(?:it|that|this|that\s+app|the\s+app|app|woh|wo|yeh|वह|यह)$", O))
                app = OpensApp.Match(action) is { Success: true } target ? target.Groups["app"].Value.Trim() : "";
            // "the shop is closed", "my new job is open": only something JARVIS can see running.
            if (app.Length > 0 && app.Split(' ').Length <= 3 &&
                !Regex.IsMatch(app, @"\b(?:shop|store|door|window|windows|bank|office|market|file|folder|school|site|website|tab|road|gate)\b", O))
            {
                var not = running.Groups["not"].Captures.Count % 2 == 1;
                return new(ConditionKind.AppOpen, text, app, not);
            }
        }
        return new(ConditionKind.Unknown, text);
    }
}
