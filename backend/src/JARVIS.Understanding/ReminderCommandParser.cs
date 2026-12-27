using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using JARVIS.Contracts.Capabilities;

namespace JARVIS.Understanding;

/// <summary>
/// Whole-sentence reminder commands, without AI:
///   create  — "remind me to call mom at 7 pm", "remind me tomorrow morning to pay rent",
///             "remind me every weekday at 9:30 to stand up", "remind me every 2 hours to stretch",
///             "remind me on december 25 at 10 am …", "remind me 15 minutes before my 3 pm meeting",
///             "set an alarm for 6 am", "wake me up at 6:30", "don't let me forget to …";
///   manage  — "cancel my gym reminder", "cancel all reminders", "stop reminding me to drink water",
///             "move my gym reminder to 7 pm", "postpone the meeting reminder by 30 minutes",
///             "rename the gym reminder to yoga", "pause / resume my water reminder",
///             "snooze", "snooze for 5 minutes", "remind me again in 10 minutes",
///             "what reminders do I have tomorrow", "when is my next reminder".
/// A reminder without a time is not set for an invented time: JARVIS asks when ("clarify").
/// Times are local; one-off times are sent as ISO-8601 with the local offset, repeating ones as cron.
/// </summary>
public static class ReminderCommandParser
{
    public sealed record Result(string IntentName, CapabilityId CapabilityId, Dictionary<string, object> Entities);

    private const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    public static Result? TryParse(string text) => TryParse(text, DateTimeOffset.Now);

    public static Result? TryParse(string text, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = Clean(text);
        if (t.Length == 0) return null;
        var quoted = new QuotedSpans();
        t = quoted.Mask(t);
        t = FromHindi(t);
        t = Multilingual(t);
        // A follow-up whose "it" was resolved to an id ("move <id> to 6 pm"): read it as "move reminder <id> …".
        t = GuidRef.Replace(t, "${verb} reminder ${g}");
        t = FrontTime(t, now);
        var result = Dismiss(t) ?? Timer(t, now) ?? Snooze(t) ?? Get(t) ?? List(t) ?? Create(t, now) ?? Cancel(t) ?? Pause(t) ?? Modify(t, now);
        return result is null ? null : quoted.Restore(result);
    }

    private static readonly Regex QuotedSpan = new("\"[^\"]*\"|“[^”]*”", RegexOptions.CultureInvariant);

    /// <summary>Quoted words are the reminder's own text: mask them while time and lead words are read.</summary>
    private sealed class QuotedSpans
    {
        private const char First = '\uE000';
        private readonly List<string> _spans = [];

        public string Mask(string s) => QuotedSpan.Replace(s, m =>
        {
            _spans.Add(m.Value);
            return ((char)(First + _spans.Count - 1)).ToString();
        });

        public Result Restore(Result r)
        {
            if (_spans.Count == 0) return r;
            var entities = new Dictionary<string, object>(r.Entities.Count);
            foreach (var (key, value) in r.Entities)
                entities[key] = value is string text ? Unmask(text) : value;
            return r with { Entities = entities };
        }

        private string Unmask(string s)
        {
            var last = (char)(First + _spans.Count - 1);
            StringBuilder? sb = null;
            for (var i = 0; i < s.Length; i++)
            {
                var c = s[i];
                if (c >= First && c <= last)
                {
                    sb ??= new StringBuilder(s[..i]);
                    sb.Append(_spans[c - First]);
                }
                else sb?.Append(c);
            }
            return sb?.ToString() ?? s;
        }
    }

    private static readonly Regex GuidRef = new(
        @"^(?<verb>move|change|reschedule|postpone|push(?:\s+back)?|delay|shift|snooze|pause|resume|rename)\s+(?:the\s+)?(?<g>[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\b", O);

    private static readonly Regex InnerLead = new(
        @"\b(?:remind\s+me|set\s+(?:me\s+)?(?:a\s+)?reminder|wake\s+me(?:\s+up)?|set\s+(?:an\s+)?alarm)\b", O);

    /// <summary>"tomorrow at 9 remind me to pay rent" → "remind me tomorrow at 9 to pay rent" (only when the front is just a time).</summary>
    private static string FrontTime(string t, DateTimeOffset now)
    {
        var m = InnerLead.Match(t);
        if (!m.Success || m.Index == 0) return t;
        var front = t[..m.Index].Trim().TrimEnd(',');
        var (w, left) = Extract(front, now);
        // "also, tomorrow at 9 remind me …": filler words around the time do not matter.
        var rest = Regex.Replace(left, @"\b(?:also|and|oh|hey|ok(?:ay)?|so|then|jarvis|please)\b|[,.;:]", " ", O);
        if (!w.HasTime || CleanMessage(rest).Length > 0) return t;
        return m.Value + " " + front + " " + t[(m.Index + m.Length)..].Trim();
    }

    private const string Approx = @"(?:just\s+)?(?:about|around|approximately|approx\.?|roughly|nearly|lagbhag|karee?b(?:\s+karee?b)?|karib(?:\s+karib)?|takreeban|लगभग|करीब(?:\s+करीब)?|क़रीब|तकरीबन)";
    private const string Amount = $@"(?:(?:half\s+an?|a\s+half)\s+hour|(?:{Num})(?:\s+and\s+a\s+half)?\s+(?:seconds?|secs?|minutes?|mins?|hours?|hrs?|days?|weeks?|months?)(?:\s+and\s+a\s+half)?)";
    // An approximate word counts only where it touches the duration: "in about 30 minutes",
    // "in an hour or so", "approximately one hour from now". "a dozen or so eggs" is left alone.
    private static readonly Regex ApproxBefore = R($@"\b(?:(?<lead>in|after)\s+{Approx}\s+(?<d>{Amount})|{Approx}\s+(?<lead>in|after)\s+(?<d>{Amount}))\b");
    private static readonly Regex ApproxFromNow = R($@"\b{Approx}\s+(?=(?:{Amount})(?:\s+or\s+so)?\s+from\s+now\b)");
    private static readonly Regex OrSo = R($@"\b(?<d>(?:in|after)\s+{Amount})\s+or\s+so\b|\b(?<d>{Amount})\s+or\s+so(?=\s+from\s+now\b)");

    private static string PlainDuration(string s)
    {
        s = ApproxBefore.Replace(s, "${lead} ${d}");
        s = ApproxFromNow.Replace(s, "");
        return OrSo.Replace(s, "${d}");
    }

    private const string HindiNumber = @"\d+(?:\.\d+)?|ek|do|teen|char|chaar|paanch|panch|das|pandrah|bees|tees|aadhe|adhe|aadha|एक|दो|तीन|चार|पांच|पाँच|दस|पंद्रह|बीस|तीस|आधे|आधा";
    private const string HindiDelay = $@"(?:{Approx}\s+)?(?<n>{HindiNumber})\s*(?<u>minutes?|minat|mint|ghante?|ghanta|hours?|seconds?|मिनट|मिनिट|घंटे|घंटा|घण्टे|सेकंड)\s+(?:(?:ke\s+|के\s+)?(?:baad|बाद)|mein|me|main|में)(?:\s+(?:mujhe|मुझे))?";
    private static readonly Regex HindiReminder = new(
        $@"^(?:(?:mujhe|mujhko|मुझे|मुझको)\s+)?(?:{HindiDelay}\s+(?<m>\S.*?)|(?<m>\S.*?)\s+{HindiDelay})\s+(?:yaad\s+(?:dila(?:na|o|iye)|dila\s+d(?:ena|o)|kara(?:na|o)|kara\s+d(?:ena|o))|याद\s+(?:दिला(?:ना|ओ|इए)|दिला\s+(?:देना|दो)|करा(?:ना|ओ)|करा\s+(?:देना|दो)))\s*[.!।]*$", O);

    /// <summary>"mujhe lagbhag 10 minute mein paani peene ki yaad dilana" → "remind me in 10 minutes to paani peene".</summary>
    private static string FromHindi(string t)
    {
        var m = HindiReminder.Match(t);
        if (!m.Success) return t;
        var message = Regex.Replace(m.Groups["m"].Value, @"\s+(?:ki|ka|ko|ke\s+liye|की|का|को|के\s+लिए)$", "", O);
        // "5 मिनट बाद मुझे याद दिलाना" (remind me, no task yet): the pronoun is not the task.
        if (Regex.IsMatch(message, @"^(?:mujhe|mujhko|मुझे|मुझको)$", O)) message = "";
        var number = m.Groups["n"].Value.ToLowerInvariant();
        var half = number is "aadhe" or "adhe" or "aadha" or "आधे" or "आधा";
        var count = number switch
        {
            "ek" or "एक" => "1", "do" or "दो" => "2", "teen" or "तीन" => "3", "char" or "chaar" or "चार" => "4",
            "paanch" or "panch" or "पांच" or "पाँच" => "5", "das" or "दस" => "10", "pandrah" or "पंद्रह" => "15",
            "bees" or "बीस" => "20", "tees" or "तीस" => "30", _ => number
        };
        var u = m.Groups["u"].Value.ToLowerInvariant();
        var unit = u[0] is 'g' or 'h' or 'घ' ? "hours" : u[0] is 's' or 'स' ? "seconds" : "minutes";
        if (half && unit != "hours") return t;
        var when = half ? "half an hour" : $"{count} {unit}";
        return message.Length == 0 ? $"remind me in {when}" : $"remind me in {when} to {message}";
    }

    // ── Hindi / Hinglish reminder vocabulary ────────────────────────────────
    // One token pass before the time grammar: Hindi and code-mixed words become the same
    // English tokens the grammar already reads, so time binding, past-time rejection and
    // clarification stay in one place. Quoted text was masked by TryParse and is untouched.

    private const string HindiRemindPhrase =
        @"yaad\s+(?:dilaa?(?:na|o|ne)|dila\s+(?:do|dena|dijiye)|dilaiye|dilaaye?|dilaen?|karana|kara\s+(?:do|dena|dijiye))" +
        @"|याद\s+(?:दिला(?:ना|ओ|ने)|दिला\s+(?:दो|देना|दीजिए)|दिलाइए|दिलाएं?|दिलाएँ|कराना|करा\s+(?:दो|देना|दीजिए))";

    private const string HNum = @"\d{1,2}|ek|do|teen|char|chaar|paanch|panch|chhe|che|chhah|saat|sat|aath|ath|nau|das|gyarah|gyara|barah|barha|एक|दो|तीन|चार|पांच|पाँच|छह|छः|सात|आठ|नौ|दस|ग्यारह|बारह";

    private static readonly Regex HindiRemindTail = new($@"^(?<body>.*?)\s*(?:{HindiRemindPhrase})\s*[।.!?]*$", O);
    private static readonly Regex HindiPronoun = new(@"(?<![\p{L}\p{M}])(?:mujhe|mujhko|मुझे|मुझको|मुझकों)(?![\p{L}\p{M}])", O);
    private static readonly Regex HindiPossessiveTail = new(@"\s+(?:ki|ka|ke|ko|ke\s+liye|की|का|के|को|के\s+लिए)\s*$", O);
    private static readonly Regex CreationCue = new(
        @"\b(?:remind|reminds|reminder|reminders|alarm|alarms|wake\s+me|forget|nag\s+me|keep\s+reminding)\b|" + HindiRemindPhrase, O);
    private static readonly Regex HindiTemporalCue = new(
        @"[\u0900-\u097F]|(?<![\p{L}\p{M}])(?:kal|kaal|aaj|aj|parso|parson|subah|subh|subha|subeh|sobah|savere|sawere|dopahar|dopahr|dopehar|dupehar|shaam|shyaam|syaam|raat|raath|baje|bajey|bje|saadhe|saade|sava|sawa|paune|poune|har)(?![\p{L}\p{M}])", O);

    private static readonly Regex PastKal = new(
        @"(?<![\p{L}\p{M}])(?:beet[ae]?\s+kal|bit[ae]\s+kal|guzr[ae]\s+kal|gujr[ae]\s+kal|बीत[ाी]\s+कल|गुज़र[ाी]\s+कल|गुजर[ाी]\s+कल)(?![\p{L}\p{M}])", O);
    private static readonly Regex Kal = new(@"(?<![\p{L}\p{M}])(?:kal|kaal|कल)(?![\p{L}\p{M}])", O);
    private static readonly Regex Aaj = new(@"(?<![\p{L}\p{M}])(?:aaj|aj|आज)(?![\p{L}\p{M}])", O);
    private static readonly Regex Subah = new(@"(?<![\p{L}\p{M}])(?:subah|subh|subha|subeh|sobah|savere|sawere|सुबह|सुभ|सवेरे)(?![\p{L}\p{M}])", O);
    private static readonly Regex Dopahar = new(@"(?<![\p{L}\p{M}])(?:dopahar|dopahr|dopehar|dupehar|दोपहर)(?![\p{L}\p{M}])", O);
    private static readonly Regex Shaam = new(@"(?<![\p{L}\p{M}])(?:shaam|shyaam|syaam|शाम)(?![\p{L}\p{M}])", O);
    private static readonly Regex Raat = new(@"(?<![\p{L}\p{M}])(?:raat|raath|रात)(?![\p{L}\p{M}])", O);

    private static readonly Regex HindiBaje = new(
        $@"(?<![\p{{L}}\p{{M}}])(?:(?<frac>saadhe|saade|sadhe|sava|sawa|paune|poune|साढ़े|साढे|सवा|पौने)\s+)?(?<h>{HNum})(?![\p{{L}}\p{{M}}])(?:[:.](?<mm>[0-5]\d))?\s*(?:baje|bajey|bje|बजे)(?:\s*(?<ap>a\.?\s?m\.?|p\.?\s?m\.?))?", O);

    private static readonly Regex HindiRepeatDay = new(
        @"(?<![\p{L}\p{M}])(?:har\s+din|har\s+roz|roz(?:ana)?|rozaana|हर\s+दिन|हर\s+रोज़|हर\s+रोज|रोज़|रोज|रोज़ाना|रोजाना)(?![\p{L}\p{M}])", O);
    private static readonly Regex HindiRepeatWeek = new(
        @"(?<![\p{L}\p{M}])(?:har\s+(?:hafte|haftey|hafte\s+mein|saptah)|हर\s+(?:हफ्ते|हफ़्ते|सप्ताह))(?![\p{L}\p{M}])", O);
    private static readonly Regex HindiRepeatMonth = new(
        @"(?<![\p{L}\p{M}])(?:har\s+(?:mahine|mahina|maheene|mahiney)|हर\s+(?:महीने|माह|महीना))(?![\p{L}\p{M}])", O);
    private static readonly Regex HindiRepeatPart = new(
        @"(?<![\p{L}\p{M}])(?:har|हर)\s+(?<p>subah|subh|subha|subeh|सुबह|सुभ|dopahar|dopahr|dopehar|dupehar|दोपहर|shaam|shyaam|syaam|शाम|raat|raath|रात|morning|afternoon|evening|night)(?![\p{L}\p{M}])", O);
    private static readonly Regex HindiRepeatAmount = new(
        $@"(?<![\p{{L}}\p{{M}}])(?:har|हर)\s+(?<n>{HNum})\s+(?<u>ghante|ghanta|ghanton|hours?|hrs?|घंटे|घंटा|minutes?|mins?|minat|mint|मिनट|मिनिट)(?![\p{{L}}\p{{M}}])", O);

    private static readonly Dictionary<string, int> HindiHours = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ek"] = 1, ["do"] = 2, ["teen"] = 3, ["char"] = 4, ["chaar"] = 4,
        ["paanch"] = 5, ["panch"] = 5, ["chhe"] = 6, ["che"] = 6, ["chhah"] = 6, ["chah"] = 6,
        ["saat"] = 7, ["sat"] = 7, ["aath"] = 8, ["ath"] = 8, ["nau"] = 9, ["das"] = 10,
        ["gyarah"] = 11, ["gyara"] = 11, ["barah"] = 12, ["barha"] = 12,
        ["एक"] = 1, ["दो"] = 2, ["तीन"] = 3, ["चार"] = 4, ["पांच"] = 5, ["पाँच"] = 5,
        ["छह"] = 6, ["छः"] = 6, ["सात"] = 7, ["आठ"] = 8, ["नौ"] = 9, ["दस"] = 10,
        ["ग्यारह"] = 11, ["बारह"] = 12
    };

    private static string Multilingual(string t)
    {
        if (!CreationCue.IsMatch(t)) return t;
        var tail = HindiRemindTail.Match(t);
        var lead = InnerLead.Match(t);
        if (tail.Success && !(lead.Success && lead.Index < tail.Groups["body"].Index))
        {
            var body = HindiPronoun.Replace(tail.Groups["body"].Value, " ");
            body = HindiPossessiveTail.Replace(body, "");
            return CollapseSpaces("remind me " + HindiTemporal(body));
        }
        if (!HindiTemporalCue.IsMatch(t)) return t;
        t = HindiPronoun.Replace(t, " ");
        return CollapseSpaces(HindiTemporal(t));
    }

    private static string HindiTemporal(string s)
    {
        s = PastKal.Replace(s, " yesterday ");
        s = HindiRepeatDay.Replace(s, " every day ");
        s = HindiRepeatWeek.Replace(s, " every week ");
        s = HindiRepeatMonth.Replace(s, " every month ");
        s = HindiRepeatPart.Replace(s, m => " every " + PartWord(m.Groups["p"].Value) + " ");
        s = HindiRepeatAmount.Replace(s, m =>
        {
            var n = GroupNumber(m.Groups["n"].Value);
            var u = m.Groups["u"].Value.ToLowerInvariant();
            var hour = u[0] is 'g' or 'h' or 'घ';
            return $" every {n} {(hour ? (n == "1" ? "hour" : "hours") : (n == "1" ? "minute" : "minutes"))} ";
        });
        s = HindiBaje.Replace(s, BajeToEnglish);
        s = Kal.Replace(s, " tomorrow ");
        s = Aaj.Replace(s, " today ");
        s = Subah.Replace(s, " morning ");
        s = Dopahar.Replace(s, " afternoon ");
        s = Shaam.Replace(s, " evening ");
        s = Raat.Replace(s, " night ");
        return s;
    }

    private static string PartWord(string raw)
    {
        var p = raw.ToLowerInvariant();
        return p switch
        {
            "subah" or "subh" or "subha" or "subeh" or "सुबह" or "सुभ" => "morning",
            "dopahar" or "dopahr" or "dopehar" or "dupehar" or "दोपहर" => "afternoon",
            "shaam" or "shyaam" or "syaam" or "शाम" => "evening",
            "raat" or "raath" or "रात" => "night",
            _ => p
        };
    }

    private static string BajeToEnglish(Match m)
    {
        var h = HourNumber(m.Groups["h"].Value);
        if (h is null) return m.Value;
        var hour = h.Value;
        var minute = 0;
        var frac = m.Groups["frac"].Value.ToLowerInvariant();
        if (frac.Length > 0)
        {
            if (frac.StartsWith("saad", StringComparison.Ordinal) || frac.StartsWith("साढ", StringComparison.Ordinal)) minute = 30;
            else if (frac.StartsWith("sav", StringComparison.Ordinal) || frac.StartsWith("सव", StringComparison.Ordinal)) minute = 15;
            else { hour = hour == 1 ? 12 : hour - 1; minute = 45; }   // paune / पौने
        }
        else if (m.Groups["mm"].Success) minute = int.Parse(m.Groups["mm"].Value, CultureInfo.InvariantCulture);
        var ap = "";
        if (m.Groups["ap"].Success)
            ap = m.Groups["ap"].Value.TrimStart().StartsWith("p", StringComparison.OrdinalIgnoreCase) ? " pm" : " am";
        return minute == 0 ? $" at {hour}{ap} " : $" at {hour}:{minute:00}{ap} ";
    }

    private static int? HourNumber(string raw)
    {
        var s = AsciiDigits(raw.Trim().ToLowerInvariant());
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return n;
        return HindiHours.TryGetValue(s, out var h) ? h : null;
    }

    private static string GroupNumber(string raw)
    {
        var s = AsciiDigits(raw.Trim().ToLowerInvariant());
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            return n.ToString(CultureInfo.InvariantCulture);
        return HindiHours.TryGetValue(s, out var h) ? h.ToString(CultureInfo.InvariantCulture) : s;
    }

    private static string AsciiDigits(string s)
    {
        if (s.IndexOfAny(['०', '१', '२', '३', '४', '५', '६', '७', '८', '९']) < 0) return s;
        var chars = s.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (chars[i] >= '०' && chars[i] <= '९') chars[i] = (char)('0' + (chars[i] - '०'));
        return new string(chars);
    }

    private static string CollapseSpaces(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    // ── Timer ─────────────────────────────────────────────────────────────────

    private const string TimerDur = $@"(?<n>\d+(?:\.\d+)?|{Num})(?<half>\s+and\s+a\s+half)?[\s-]*(?<u>seconds?|secs?|minutes?|mins?|hours?|hrs?)";
    private static readonly Regex TimerRx = new(
        $@"^(?:(?:set|start|create|put|run|begin|make)\s+)?(?:(?:me\s+)?(?:a|an|the)\s+)?(?:new\s+)?(?:timer\s+(?:for|of|on)\s+{TimerDur}|{TimerDur}\s+timer)$", O);

    /// <summary>"set a timer for 5 minutes", "start a 30 second timer", "10 minute timer": a one-off that says the time is up.</summary>
    private static Result? Timer(string t, DateTimeOffset now)
    {
        var m = TimerRx.Match(t);
        if (!m.Success) return null;
        var n = ToNumber(m.Groups["n"].Value) + (m.Groups["half"].Success ? 0.5 : 0);
        if (double.IsNaN(n) || n <= 0) return null;
        var unit = m.Groups["u"].Value.ToLowerInvariant();
        var duration = Span(n, unit);
        var label = unit.StartsWith('s') ? "second" : unit.StartsWith('h') ? "hour" : "minute";
        var e = new Dictionary<string, object>
        {
            ["message"] = $"Your {n.ToString("0.#", CultureInfo.InvariantCulture)}-{label} timer is up",
            ["fireAtUtc"] = now.Add(duration).ToString("O", CultureInfo.InvariantCulture)
        };
        if (duration < TimeSpan.FromSeconds(5) || duration > TimeSpan.FromHours(24))
            e["clarify"] = "I can run a timer from 5 seconds up to 24 hours, sir. How long should it be?";
        return new Result("CreateReminder", CapabilityId.CreateReminder, e);
    }

    // ── Get one ("when is my gym reminder") ───────────────────────────────────

    private static readonly Regex GetRx = new(
        @"^(?:when(?:'s|\s+is|s)|what\s+time\s+is|what(?:'s|\s+is)\s+the\s+time\s+(?:of|for)|is|is\s+there)\s+(?:my|the|a)\s+(?:(?:(?<ref>.+?)\s+)?(?<noun>reminder|alarm|timer)|(?<noun>reminder|alarm|timer)\s+(?:about|for|to)\s+(?<ref>.+?))(?:\s+(?:set|on|still\s+on|due|scheduled|going\s+off))?$", O);

    private static Result? Get(string t)
    {
        var m = GetRx.Match(t);
        if (!m.Success) return null;
        var reference = Reference(m.Groups["ref"].Value);
        // "when is my next reminder", "is there a reminder for tomorrow": a list question, not one reminder.
        if (Regex.IsMatch(reference, @"\b(?:next|upcoming|first|last|latest|any|only|today|tonight|tomorrow|week|all)\b", O)) return null;
        var e = new Dictionary<string, object>();
        // "when is my alarm": "alarm" / "timer" narrows the choice when there is no name.
        var noun = m.Groups["noun"].Value.ToLowerInvariant();
        if (reference.Length > 0) e["scheduleId"] = noun == "reminder" ? reference : reference + " " + noun;
        else if (noun != "reminder") e["scheduleId"] = noun;
        return new Result("GetReminder", CapabilityId.GetReminder, e);
    }

    /// <summary>Entities for one intent (the matcher has one rule per intent).</summary>
    internal static Dictionary<string, object>? EntitiesFor(string text, string intentName) =>
        TryParse(text) is { } r && r.IntentName == intentName ? r.Entities : null;

    /// <summary>A sentence that sets a reminder: its message may contain "and", so it is not split into steps.</summary>
    public static bool IsCreate(string text) => TryParse(text)?.IntentName == "CreateReminder";

    // ── Words ─────────────────────────────────────────────────────────────────

    private const string Num = @"\d+(?:\.\d+)?|a\s+couple\s+of|couple\s+of|a\s+few|few|an?|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|fifteen|twenty|thirty|forty[\s-]?five|forty|fifty|sixty|ninety";
    private const string HourWord = "one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve";
    private const string DayFull = "monday|tuesday|wednesday|thursday|friday|saturday|sunday";
    private const string DayAny = DayFull + "|mon|tues?|wed|thur?s?|fri|sat|sun";
    private const string Month = "january|february|march|april|may|june|july|august|september|october|november|december|jan|feb|mar|apr|jun|jul|aug|sept?|oct|nov|dec";
    private const string Ord = @"(?:st|nd|rd|th)?";
    private const string RemWord = @"\b(?:reminders?|alarms?|timers?)\b";

    private static double ToNumber(string s)
    {
        s = Regex.Replace(s.Trim().ToLowerInvariant(), @"[\s-]+", " ");
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return s switch
        {
            "a" or "an" or "one" => 1, "two" or "couple of" or "a couple of" => 2, "three" or "few" or "a few" => 3,
            "four" => 4, "five" => 5, "six" => 6, "seven" => 7, "eight" => 8, "nine" => 9, "ten" => 10,
            "eleven" => 11, "twelve" => 12, "fifteen" => 15, "twenty" => 20, "thirty" => 30, "forty five" => 45,
            "forty" => 40, "fifty" => 50, "sixty" => 60, "ninety" => 90, _ => double.NaN
        };
    }

    private static TimeSpan Span(double n, string unit)
    {
        var u = unit.ToLowerInvariant();
        return u.StartsWith("sec") ? TimeSpan.FromSeconds(n)
             : u.StartsWith("min") ? TimeSpan.FromMinutes(n)
             : u.StartsWith('h') ? TimeSpan.FromHours(n)
             : u.StartsWith('d') ? TimeSpan.FromDays(n)
             : TimeSpan.FromDays(7 * n);   // weeks
    }

    private static DayOfWeek Day(string name)
    {
        var n = name.ToLowerInvariant();
        return n.StartsWith("mon") ? DayOfWeek.Monday : n.StartsWith("tu") ? DayOfWeek.Tuesday
             : n.StartsWith("we") ? DayOfWeek.Wednesday : n.StartsWith("th") ? DayOfWeek.Thursday
             : n.StartsWith("fr") ? DayOfWeek.Friday : n.StartsWith("sa") ? DayOfWeek.Saturday : DayOfWeek.Sunday;
    }

    private static int MonthNumber(string name) =>
        DateTime.ParseExact(name[..3], "MMM", CultureInfo.InvariantCulture).Month;

    // ── Cleaning ──────────────────────────────────────────────────────────────

    private static readonly Regex Politeness = new(
        @"^(?:(?:hey|ok|okay)\s+)?(?:jarvis[,\s]+)?(?:(?:please|kindly|can\s+you|could\s+you|would\s+you|will\s+you|i\s+want\s+you\s+to|i\s+need\s+you\s+to|i'?d\s+like\s+you\s+to)\s+)*", O);

    private static string Clean(string text)
    {
        var s = Regex.Replace(text.Trim(), @"\s+", " ").TrimEnd('.', '!', '?', ' ');
        s = Politeness.Replace(s, "");
        s = Regex.Replace(s, @"[\s,]+(?:please|thanks|thank\s+you)$", "", O);
        return s.Trim();
    }

    private static readonly Regex LeadJunk = new(@"^(?:(?:me|to|about|that|of|for|regarding|on|at|in|and|then|also|by)\b|[,:;\-–])\s*", O);
    private static readonly Regex TailJunk = new(@"\s*(?:\b(?:to|at|on|in|for|about|by|and|then|from|every|each|of|starting)|[,:;\-–])$", O);

    private static string CleanMessage(string s)
    {
        s = Regex.Replace(s, @"\s+", " ").Trim();
        string prev;
        do
        {
            prev = s;
            s = LeadJunk.Replace(s, "").Trim();
            s = TailJunk.Replace(s, "").Trim();
        } while (s != prev);
        // Said to JARVIS, read back to the user: "take my medicine" → "take your medicine".
        s = Regex.Replace(s, @"\bI'?m\b", "you're", O);
        s = Regex.Replace(s, @"\bI\s+am\b", "you are", O);
        s = Regex.Replace(s, @"\bmyself\b", "yourself", O);
        s = Regex.Replace(s, @"\bmy\b", "your", O);
        s = Regex.Replace(s, @"\bmine\b", "yours", O);
        s = Regex.Replace(s, @"\bme\b", "you", O);
        s = Regex.Replace(s, @"\bI\b", "you", O);
        return s.Trim().Trim('"', '\'').Trim();
    }

    /// <summary>Words that point at a reminder without naming it; what is left names it ("my gym reminder" → "gym").</summary>
    private static string Reference(string s)
    {
        s = Regex.Replace(s, @"\b(?:my|the|that|this|those|these|reminders?|about|for|to|called|named|set|of|please|it|one|again|later|me|in|by)\b", " ", O);
        return Regex.Replace(s, @"\s+", " ").Trim(' ', ',', '"', '\'');
    }

    private static void AddReference(Dictionary<string, object> e, string raw)
    {
        // "alarm" stays: the handler uses it to pick alarms over other reminders.
        var r = Reference(raw);
        if (r.Length > 0) e["scheduleId"] = r;
    }

    // ── Create ────────────────────────────────────────────────────────────────

    private static readonly Regex CreateLead = new(
        @"^(?:remind\s+me|(?:set|create|add|make|schedule|put|set\s+up|setup)\s+(?:me\s+)?(?:(?:a|an|the|one)\s+)?(?:new\s+)?reminder|i(?:\s+(?:need|want|would\s+like)|'d\s+like)\s+(?:a\s+)?reminder|reminder|(?:do\s*n[o']?t|do\s+not)\s+let\s+me\s+forget|make\s+sure\s+i\s+(?:do\s*n[o']?t|do\s+not)\s+forget)\b", O);

    private static readonly Regex AlarmLead = new(
        @"^(?:(?:set|create|add|make|put|set\s+up|setup)\s+(?:me\s+)?(?:(?:an|a|the|my)\s+)?(?:new\s+)?alarm|alarm|wake\s+me(?:\s+up)?)\b", O);

    /// <summary>"keep reminding me to …", "nag me to …": repeats every few minutes until dismissed ("done").</summary>
    private static readonly Regex NagLead = new(
        @"^(?:keep\s+(?:on\s+)?(?:reminding|bugging|nagging|telling|pinging)\s+me|nag\s+me|pester\s+me)\b", O);

    // How a repeat ends.
    private static readonly Regex UntilDone = new(
        @"\b(?:until|till|til)\s+(?:i\s+(?:say|tell\s+you)\s+(?:(?:it'?s\s+|i'?m\s+)?done|stop|ok(?:ay)?|so)|i(?:'ve|\s+have)?\s+(?:done|did|do|finish(?:ed)?|complete(?:d)?)\s+(?:it|that|this)|i\s+(?:stop\s+you|confirm|dismiss\s+it|respond|answer))\b", O);
    private static readonly Regex TimesRx = new($@"\b(?<n>\d+|{Num})\s+times\b(?!\s+(?:a|an|per|each|every)\b)", O);
    private static readonly Regex ForSpan = new(
        $@"\bfor\s+(?:the\s+)?(?:next\s+)?(?<n>{Num})\s+(?<u>minutes?|mins?|hours?|hrs?|days?|weeks?|months?)\b", O);
    private static readonly Regex EndOf = new(@"\b(?:until|till|til)\s+(?:the\s+)?end\s+of\s+(?:the\s+|this\s+)?(?<p>day|week|month)\b", O);
    private static readonly Regex UntilLead = new(@"\b(?:until|till|til|up\s+to|through)\s+", O);

    private static Result? Create(string t, DateTimeOffset now)
    {
        if (Regex.IsMatch(t, @"^remind\s+me\s+what\s+i\s+have\b", O)) return null;
        var alarm = false;
        var wake = false;
        var m = NagLead.Match(t);
        var nag = m.Success;
        if (!m.Success) m = CreateLead.Match(t);
        if (!m.Success)
        {
            m = AlarmLead.Match(t);
            alarm = m.Success;
            wake = alarm && m.Value.StartsWith("wake", StringComparison.OrdinalIgnoreCase);
        }
        if (!m.Success) return null;

        var original = t[m.Length..];
        var body = original;
        if (Cut(ref body, UntilDone, out _)) nag = true;
        var ends = ReadEnd(ref body, now);

        var (when, rest) = Extract(body, now);
        if (!when.Recurring && !nag)
        {
            if (ends.Span is { } span && !when.HasTime && ends.Times is null)
            {
                // "set a reminder for 10 minutes" = in 10 minutes.
                if (ends.Months > 0) when.RelativeMonths = ends.Months; else when.Relative = span;
                when.RelativeIsDays = span >= TimeSpan.FromDays(1) || ends.Months > 0;
            }
            else if (ends.Found)
            {
                // A one-off has no end: "until 9 pm" etc. belongs to the message ("… the shop is open until 9 pm").
                (when, rest) = Extract(original, now);
                ends = default;
            }
        }

        if (when.Problem is null && when.HasTime && LeadingTime.IsMatch(rest))
            when.Problem = "I heard more than one time. Which time should I use?";

        var message = CleanMessage(rest);
        if (alarm && message.Length == 0) message = wake ? "Time to wake up" : "Alarm";
        else if (alarm) message = "Alarm: " + message;

        var e = new Dictionary<string, object> { ["message"] = message.Length > 0 ? message : "Reminder" };
        var problem = when.Problem ?? ends.Problem;
        if (problem is null && message.Length == 0)
            problem = "What should I remind you about?";
        if (nag)
        {
            e["nag"] = true;
            if (problem is null && when.HasTime && !when.Recurring)
                problem = $"I can keep reminding you starting now — for example \"keep reminding me every 5 minutes to {message}\". For a later time, set a normal reminder.";
            if (!when.Recurring) when.IntervalCron = "*/5 * * * *";
        }
        if (problem is null && !when.HasTime)
            problem = alarm
                ? "What time should I set the alarm for?"
                : $"When should I remind you {JARVIS.Contracts.Common.ReminderFormat.About(message)}, sir? Say a time, like \"at 6 pm\", \"tomorrow morning\" or \"in 20 minutes\".";
        if (problem is null)
        {
            var (at, cron, p) = Resolve(when, now);
            problem = p;
            if (cron is not null) e["recurrence"] = cron;
            else if (at is not null) e["fireAtUtc"] = at.Value.ToString("O", CultureInfo.InvariantCulture);
        }
        if (problem is null && e.ContainsKey("recurrence"))
        {
            var until = ends.Until ?? (ends.Span is { } s ? (ends.Months > 0 ? now.AddMonths(ends.Months) : now + s) : null);
            if (until is { } u)
            {
                if (u <= now) problem = "That end time has already passed.";
                else e["until"] = u.ToString("O", CultureInfo.InvariantCulture);
            }
            if (ends.Times is { } n) e["times"] = n;
        }
        if (problem == "That time has already passed.")
            problem = $"That time has already passed, sir. When should I remind you {JARVIS.Contracts.Common.ReminderFormat.About(message)}?";
        if (problem is not null) e["clarify"] = Sir(problem);
        return new Result("CreateReminder", CapabilityId.CreateReminder, e);
    }

    /// <summary>"That isn't a valid time." → "That isn't a valid time, sir." (the first sentence, once).</summary>
    private static string Sir(string question)
    {
        if (question.Contains("sir", StringComparison.OrdinalIgnoreCase)) return question;
        var m = Regex.Match(question, @"[.?](?=\s|$)");
        return m.Success ? question[..m.Index] + ", sir" + question[m.Index..] : question;
    }

    private struct End
    {
        public DateTimeOffset? Until;
        public TimeSpan? Span;
        public int Months;
        public int? Times;
        public string? Problem;
        public readonly bool Found => Until.HasValue || Span.HasValue || Times.HasValue || Problem is not null;
    }

    /// <summary>Cuts the end of a repeat from the body: "until 6 pm", "until friday", "until the end of the day", "for a week", "3 times".</summary>
    private static End ReadEnd(ref string body, DateTimeOffset now)
    {
        var end = new End();
        if (Cut(ref body, TimesRx, out var tm))
        {
            var n = ToNumber(tm.Groups["n"].Value);
            if (double.IsNaN(n) || n < 1 || n != Math.Floor(n) || n > 1000) end.Problem = "How many times should I remind you?";
            else end.Times = (int)n;
        }
        if (Cut(ref body, EndOf, out var em))
        {
            var p = em.Groups["p"].Value.ToLowerInvariant();
            var lastDay = p == "day" ? now.Date
                        : p == "week" ? now.Date.AddDays((7 - (int)now.DayOfWeek) % 7)   // through Sunday
                        : new DateTime(now.Year, now.Month, DateTime.DaysInMonth(now.Year, now.Month));
            end.Until = Local(lastDay, 23, 59).AddSeconds(59);
            return end;
        }
        if (Cut(ref body, ForSpan, out var fm))
        {
            var n = ToNumber(fm.Groups["n"].Value);
            var u = fm.Groups["u"].Value.ToLowerInvariant();
            if (double.IsNaN(n) || n <= 0) end.Problem = "For how long?";
            else if (u.StartsWith("mo")) { end.Months = (int)n; end.Span = TimeSpan.FromDays(30 * n); }
            else end.Span = Span(n, u);
            // "every day for a week" (said on Tuesday) = through the end of next Monday, not until this time of day.
            if (end.Span is { } whole && whole >= TimeSpan.FromDays(1) && n == Math.Floor(n))
            {
                var last = (end.Months > 0 ? now.AddMonths(end.Months) : now + whole).Date.AddDays(-1);
                end.Until = Local(last, 23, 59).AddSeconds(59);
            }
            return end;
        }
        // "until 6 pm to drink water": the longest run of words after "until" that is only a time.
        var lead = UntilLead.Match(body);
        if (!lead.Success) return end;
        var tail = body[(lead.Index + lead.Length)..];
        var words = Regex.Matches(tail, @"\S+");
        for (var k = words.Count; k >= 1; k--)
        {
            var endIdx = words[k - 1].Index + words[k - 1].Length;
            var phrase = tail[..endIdx];
            var (w, left) = Extract(phrase, now);
            if (!w.HasTime || w.Recurring || w.Problem is not null || CleanMessage(left).Length > 0) continue;
            var (at, _, problem) = Resolve(w, now);
            if (problem is not null || at is null) { end.Problem = "I didn't understand when it should stop."; }
            else
            {
                // "until friday" (no clock time) = through the end of that day.
                end.Until = w.Hour is null && !w.Midnight && w.Part is null && w.Relative is null
                    ? Local(at.Value.LocalDateTime.Date, 23, 59).AddSeconds(59)
                    : at;
            }
            body = body[..lead.Index] + " " + tail[endIdx..];
            return end;
        }
        return end;
    }

    // ── Dismiss ("done", after a reminder goes off) ───────────────────────────

    private static readonly Regex DismissRx = new(
        @"^(?:(?:ok(?:ay)?|alright|all\s+right|yes|yeah|fine|got\s+it|thanks?|thank\s+you)[,\s]+)*(?:(?:i'?m\s+|it'?s\s+|all\s+)?done(?:\s+(?:with\s+it|now|already))?|i(?:'ve\s+done|\s+have\s+done|\s+did|\s+finished|\s+completed|\s+took|\s+drank)\s+(?:it|that|this)(?:\s+already)?|dismiss(?:\s+(?:it|that|this|the\s+(?:reminder|alarm)|reminder|alarm))?|mark\s+(?:it|that|this|the\s+reminder)\s+(?:as\s+)?(?:done|complete(?:d)?|finished)|stop\s+(?:nagging|bugging|pestering)(?:\s+me)?)$", O);

    private static Result? Dismiss(string t) =>
        DismissRx.IsMatch(t)
            ? new Result("CancelSchedule", CapabilityId.CancelSchedule, new Dictionary<string, object> { ["dismiss"] = true })
            : null;

    // ── Time phrases ──────────────────────────────────────────────────────────

    private sealed class When
    {
        public TimeSpan? Relative;
        public int RelativeMonths;
        public bool RelativeIsDays;
        public int? Hour;
        public int Minute;
        public bool? Pm;
        public bool Midnight;
        public string? Part;
        public int? AddDays;
        public DayOfWeek? Weekday;
        public bool NextWeekday;
        public DateTime? Date;
        public bool DateHasYear;
        public TimeSpan? Before;
        public string? Dow;
        public int? Dom;
        public string? IntervalCron;
        public string? Problem;

        public bool Recurring => Dow is not null || Dom.HasValue || IntervalCron is not null;
        public bool HasTime => Relative.HasValue || RelativeMonths > 0 || Hour.HasValue || Midnight || Part is not null
                               || AddDays.HasValue || Weekday.HasValue || Date.HasValue || Recurring || Problem is not null;
    }

    private static Regex R(string pattern) => new(pattern, O);

    private static readonly Regex Before = R($@"\b(?<n>{Num})\s+(?<u>minutes?|mins?|hours?|hrs?)\s+(?:before|ahead\s+of|prior\s+to)\b|\bhalf\s+an?\s+hour\s+(?:before|ahead\s+of|prior\s+to)\b");

    private static readonly Regex HalfHourly = R(@"\b(?:every|each)\s+half(?:\s+an)?\s+hour\b");
    private static readonly Regex Hourly = R(@"\bhourly\b");
    private static readonly Regex Interval = R($@"\b(?:every|each)\s+(?:(?<n>{Num})\s+)?(?<u>minutes?|mins?|hours?|hrs?)\b");
    private static readonly Regex EveryPart = R(@"\b(?:every|each)\s+(?<p>morning|afternoon|evening|night)\b");
    private static readonly Regex Daily = R(@"\b(?:every\s*day|daily|each\s+day|every\s+single\s+day)\b");
    private static readonly Regex Weekdays = R(@"\b(?:(?:every|each|on)\s+)?(?:week\s*days?|working\s+days?|work\s*days?|business\s+days?)\b");
    private static readonly Regex ThisWeekend = R(@"\b(?:this|next|coming)\s+weekend\b");
    private static readonly Regex Weekends = R(@"\b(?:every|each)\s+weekend\b|\b(?:on\s+)?weekends\b");
    private static readonly Regex EveryDays = R($@"\b(?:every|each)\s+(?:week\s+on\s+)?(?<days>(?:{DayAny})s?(?:\s*(?:,|and|&|or)\s*(?:{DayAny})s?)*)\b");
    private static readonly Regex PluralDays = R($@"\b(?:on\s+)?(?<days>(?:{DayFull})s(?:\s*(?:,|and|&)\s*(?:{DayFull})s?)*)\b");
    private static readonly Regex Weekly = R(@"\b(?:every|each)\s+week\b|\bweekly\b");
    private static readonly Regex Monthly = R($@"\b(?:(?:every|each)\s+month|monthly)(?:\s+on\s+the\s+(?<dom>\d{{1,2}}){Ord})?\b|\bon\s+the\s+(?<dom>\d{{1,2}}){Ord}\s+of\s+(?:every|each)\s+month\b");

    private static readonly Regex RelHourMin = R($@"\b(?:in|after)\s+(?<h>{Num})\s+(?:hours?|hrs?)\s+(?:and\s+)?(?<m>{Num})\s+(?:minutes?|mins?)\b");
    private static readonly Regex RelHourHalf = R(@"\b(?:in|after)\s+(?:an?|one)\s+(?:hour|hr)\s+and\s+a\s+half\b");
    private static readonly Regex RelNHalf = R($@"\b(?:in|after)\s+(?<n>{Num})\s+and\s+a\s+half\s+(?<u>hours?|hrs?|minutes?|mins?|days?)\b");
    private static readonly Regex RelHalfHour = R(@"\b(?:(?:in|after)\s+(?:half\s+an?|a\s+half)\s+hour|half\s+an?\s+hour\s+from\s+now)\b");
    private static readonly Regex RelMoment = R(@"\bin\s+a\s+(?:moment|bit|sec)\b");
    private static readonly Regex Rel = R($@"\b(?:in|after)\s+(?<n>{Num})\s+(?<u>seconds?|secs?|minutes?|mins?|hours?|hrs?|days?|weeks?|months?)\b");
    private static readonly Regex RelFromNow = R($@"\b(?<n>{Num})\s+(?<u>seconds?|secs?|minutes?|mins?|hours?|hrs?|days?|weeks?|months?)\s+from\s+now\b");

    private static readonly Regex DayAfterTomorrow = R(@"\b(?:the\s+)?day\s+after\s+tomorrow\b");
    private static readonly Regex Yesterday = R(@"(?<![\p{L}\p{M}])(?:yesterday|yester\s*day)(?![\p{L}\p{M}])");
    private static readonly Regex AmbiguousDay = R(@"(?<![\p{L}\p{M}])(?:parso|parson|परसों)(?![\p{L}\p{M}])");
    private static readonly Regex UnsupportedRepeat = R(@"(?<![\p{L}\p{M}])(?:har|हर)(?![\p{L}\p{M}])");
    private static readonly Regex Tomorrow = R(@"\b(?:tomorrow|tmrw?|tomorow|tommorr?ow)(?:\s+(?:at\s+)?(?<p>morning|afternoon|evening|night))?\b");
    private static readonly Regex Tonight = R(@"\btonight\b");
    private static readonly Regex ThisPart = R(@"\b(?:this|today)\s+(?<p>morning|afternoon|evening)\b");
    private static readonly Regex Today = R(@"\btoday\b");
    private static readonly Regex NextWeek = R(@"\bnext\s+week\b");
    private static readonly Regex Weekday = R($@"\b(?:(?<next>next|coming|this\s+coming)\s+|(?:on|this)\s+)?(?<d>{DayFull})(?:\s+(?<p>morning|afternoon|evening|night))?\b");
    private static readonly Regex DateDayMonth = R($@"\b(?:on\s+)?(?:the\s+)?(?<dd>\d{{1,2}}){Ord}\s+(?:of\s+)?(?<mon>{Month})\b(?:,?\s+(?<yy>\d{{4}}))?");
    private static readonly Regex DateMonthDay = R($@"\b(?:on\s+)?(?<mon>{Month})\s+(?:the\s+)?(?<dd>\d{{1,2}}){Ord}\b(?:,?\s+(?<yy>\d{{4}}))?");
    private static readonly Regex DateNumeric = R(@"\bon\s+(?<dd>\d{1,2})[/.-](?<mm>\d{1,2})(?:[/.-](?<yy>\d{2,4}))?\b");
    private static readonly Regex DayOfMonth = R(@"\bon\s+(?:the\s+)?(?<dd>\d{1,2})(?:st|nd|rd|th)\b");
    private static readonly Regex PartOnly = R(@"\b(?:in\s+the\s+)?(?<p>morning|afternoon|evening)\b|\b(?:at\s+)?(?<night>night)\b");

    private static readonly Regex Noon = R(@"\b(?:(?:at|by|around|for)\s+)?(?:12\s*)?(?:noon|midday|mid-day)\b");
    private static readonly Regex MidnightRx = R(@"\b(?:(?:at|by|around|for)\s+)?(?:12\s*)?midnight\b");
    private static readonly Regex HalfQuarter = R($@"\b(?:(?:at|by|around|for)\s+)?(?<q>half|quarter)\s+(?<rel>past|to)\s+(?<h>\d{{1,2}}|{HourWord})\b");
    private const string Ap = @"(?<ap>a\.?\s?m\.?|p\.?\s?m\.?)";
    private const string NotUnit = @"(?!\s*(?:minutes?|mins?|hours?|hrs?|seconds?|secs?|days?|weeks?|months?|years?|%|percent|st\b|nd\b|rd\b|th\b))";
    private static readonly Regex AtClock = R($@"\b(?:at|by|around|for|@)\s*(?<h>\d{{1,2}})(?:[:.](?<mm>[0-5]\d))?\s*{Ap}?(?:\s+o'?\s?clock)?(?=$|[\s,;!?]){NotUnit}");
    private static readonly Regex BareAp = R($@"\b(?<h>\d{{1,2}})(?:[:.](?<mm>[0-5]\d))?\s*{Ap}(?=$|[\s,;!?])");
    private static readonly Regex BareColon = R(@"\b(?<h>\d{1,2}):(?<mm>[0-5]\d)\b");
    private static readonly Regex OClock = R($@"\b(?:(?:at|by|around)\s+)?(?<h>\d{{1,2}}|{HourWord})\s+o'?\s?clock\b");
    private const string ApWord = @"(?:a\.?\s?m\.?|p\.?\s?m\.?)";
    // A second time word where the reminder body starts is a conflict, not the message:
    // "remind me at 8 am or at 9 am to x" ("... the shop is open until 9 pm" is a message).
    private static readonly Regex LeadingTime = R($@"^\s*(?:(?:and|or|then|also|plus|,|/)\s*)*(?:at\s+\d{{1,2}}(?:[:.]\d{{2}})?(?:\s*{ApWord})?\b|\d{{1,2}}\s*{ApWord}\b|\d{{1,2}}:\d{{2}}\b|\d{{1,2}}\s*o'?\s?clock\b|(?:tomorrow|today|tonight|yesterday|noon|midnight|morning|afternoon|evening|night)\b|(?:{DayFull})\b)");
    // "at 7 pm or so": the approximation belongs to the clock time, not to the reminder text.
    private static readonly Regex ClockOrSo = R($@"(?<t>\b(?:at|by|around|for)\s+\d{{1,2}}(?:[:.]\d{{2}})?\s*{ApWord}?|\b\d{{1,2}}(?:[:.]\d{{2}})?\s*{ApWord}|\b(?:at|by|around)\s+(?:\d{{1,2}}|{HourWord})\s+o'?\s?clock)\s+or\s+so\b");

    private static bool Cut(ref string s, Regex r, out Match m)
    {
        m = r.Match(s);
        if (!m.Success) return false;
        s = s[..m.Index] + " " + s[(m.Index + m.Length)..];
        return true;
    }

    /// <summary>Reads the time phrases of a reminder body; returns them and the text that is left (the message).</summary>
    private static (When When, string Leftover) Extract(string body, DateTimeOffset now)
    {
        var w = new When();
        var b = Before.Match(body);
        if (b.Success)
        {
            w.Before = b.Groups["n"].Success ? Span(ToNumber(b.Groups["n"].Value), b.Groups["u"].Value) : TimeSpan.FromMinutes(30);
            var tail = body[(b.Index + b.Length)..];
            var prefix = Strip(body[..b.Index], w, now);
            Strip(tail, w, now);
            // "15 minutes before my 3 pm meeting": the message keeps "my 3 pm meeting".
            return (w, prefix + " " + tail);
        }
        return (w, Strip(body, w, now));
    }

    private static string Strip(string s, When w, DateTimeOffset now)
    {
        s = " " + PlainDuration(s) + " ";
        s = ClockOrSo.Replace(s, "${t}");
        Match m;

        // Repeating
        if (Cut(ref s, HalfHourly, out _)) SetInterval(w, 30, now);
        else if (Cut(ref s, Hourly, out _)) SetInterval(w, 60, now);
        else if (Cut(ref s, Interval, out m))
        {
            var n = m.Groups["n"].Success ? ToNumber(m.Groups["n"].Value) : 1;
            SetInterval(w, m.Groups["u"].Value.StartsWith("h", StringComparison.OrdinalIgnoreCase) ? n * 60 : n, now);
        }
        if (Cut(ref s, EveryPart, out m)) { w.Dow = "*"; w.Part ??= m.Groups["p"].Value.ToLowerInvariant(); }
        if (Cut(ref s, Daily, out _)) w.Dow = "*";
        if (Cut(ref s, Weekdays, out _)) w.Dow = "1-5";
        if (Cut(ref s, ThisWeekend, out _)) { w.Weekday = DayOfWeek.Saturday; }
        if (Cut(ref s, Weekends, out _)) w.Dow = "0,6";
        if (Cut(ref s, EveryDays, out m) || Cut(ref s, PluralDays, out m))
        {
            var days = Regex.Matches(m.Groups["days"].Value, $@"\b(?:{DayAny})", O)
                .Select(d => (int)Day(d.Value)).Distinct().OrderBy(d => d);
            w.Dow = string.Join(",", days);
        }
        if (Cut(ref s, Weekly, out _)) w.Dow ??= ((int)now.DayOfWeek).ToString(CultureInfo.InvariantCulture);
        if (Cut(ref s, Monthly, out m)) w.Dom = m.Groups["dom"].Success ? int.Parse(m.Groups["dom"].Value, CultureInfo.InvariantCulture) : now.Day;
        if (Cut(ref s, UnsupportedRepeat, out _))
            w.Problem ??= "I didn't catch how often to repeat that. Say \"every day\", \"every week\" or \"every 2 hours\".";

        // Relative
        if (Cut(ref s, RelHourMin, out m))
            w.Relative = TimeSpan.FromHours(ToNumber(m.Groups["h"].Value)) + TimeSpan.FromMinutes(ToNumber(m.Groups["m"].Value));
        else if (Cut(ref s, RelHourHalf, out _)) w.Relative = TimeSpan.FromMinutes(90);
        else if (Cut(ref s, RelNHalf, out m)) w.Relative = Span(ToNumber(m.Groups["n"].Value) + 0.5, m.Groups["u"].Value);
        else if (Cut(ref s, RelHalfHour, out _)) w.Relative = TimeSpan.FromMinutes(30);
        else if (Cut(ref s, RelMoment, out _)) w.Relative = TimeSpan.FromMinutes(1);
        else if (Cut(ref s, Rel, out m) || Cut(ref s, RelFromNow, out m))
        {
            var n = ToNumber(m.Groups["n"].Value);
            var u = m.Groups["u"].Value.ToLowerInvariant();
            if (double.IsNaN(n)) w.Problem = "I didn't catch how long to wait.";
            else if (u.StartsWith("mo")) w.RelativeMonths = (int)n;
            else w.Relative = Span(n, u);
            w.RelativeIsDays = u.StartsWith('d') || u.StartsWith('w') || u.StartsWith("mo");
        }

        // Day
        if (Cut(ref s, DayAfterTomorrow, out _)) w.AddDays = 2;
        else if (Cut(ref s, Yesterday, out _)) w.AddDays = -1;
        else if (Cut(ref s, Tomorrow, out m)) { w.AddDays = 1; if (m.Groups["p"].Success) w.Part = m.Groups["p"].Value.ToLowerInvariant(); }
        else if (Cut(ref s, Tonight, out _)) { w.AddDays = 0; w.Part = "night"; }
        else if (Cut(ref s, ThisPart, out m)) { w.AddDays = 0; w.Part = m.Groups["p"].Value.ToLowerInvariant(); }
        else if (Cut(ref s, Today, out _)) w.AddDays = 0;
        if (Cut(ref s, AmbiguousDay, out _))
            w.Problem ??= "Did you mean the day after tomorrow or the day before yesterday? Please say the date or \"day after tomorrow\".";
        if (Cut(ref s, NextWeek, out _)) { w.Weekday = DayOfWeek.Monday; w.NextWeekday = true; }
        if (Cut(ref s, Weekday, out m))
        {
            w.Weekday = Day(m.Groups["d"].Value);
            w.NextWeekday = m.Groups["next"].Success;
            if (m.Groups["p"].Success) w.Part = m.Groups["p"].Value.ToLowerInvariant();
        }
        if (Cut(ref s, DateDayMonth, out m) || Cut(ref s, DateMonthDay, out m))
            SetDate(w, int.Parse(m.Groups["dd"].Value, CultureInfo.InvariantCulture), MonthNumber(m.Groups["mon"].Value), m.Groups["yy"], now);
        else if (Cut(ref s, DateNumeric, out m))
            SetDate(w, int.Parse(m.Groups["dd"].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups["mm"].Value, CultureInfo.InvariantCulture), m.Groups["yy"], now);
        else if (Cut(ref s, DayOfMonth, out m))
        {
            var dd = int.Parse(m.Groups["dd"].Value, CultureInfo.InvariantCulture);
            var month = new DateTime(now.Year, now.Month, 1);
            if (dd < now.Day) month = month.AddMonths(1);
            if (dd < 1 || dd > DateTime.DaysInMonth(month.Year, month.Month)) w.Problem = "That day doesn't exist in the month.";
            else { w.Date = new DateTime(month.Year, month.Month, dd); w.DateHasYear = true; }
        }
        if (Cut(ref s, PartOnly, out m)) w.Part ??= m.Groups["night"].Success ? "night" : m.Groups["p"].Value.ToLowerInvariant();

        // Clock
        if (Cut(ref s, Noon, out _)) { w.Hour = 12; w.Minute = 0; w.Pm = true; }
        else if (Cut(ref s, MidnightRx, out _)) { w.Midnight = true; }
        else if (Cut(ref s, HalfQuarter, out m))
        {
            var h = (int)ToNumber(m.Groups["h"].Value);
            var past = m.Groups["rel"].Value.Equals("past", StringComparison.OrdinalIgnoreCase);
            var mins = m.Groups["q"].Value.Equals("half", StringComparison.OrdinalIgnoreCase) ? 30 : 15;
            if (past) { w.Hour = h; w.Minute = mins; }
            else { w.Hour = h == 1 ? 12 : h - 1; w.Minute = 60 - mins; }
        }
        else if (Cut(ref s, AtClock, out m) || Cut(ref s, BareAp, out m) || Cut(ref s, BareColon, out m) || Cut(ref s, OClock, out m))
        {
            var h = (int)ToNumber(m.Groups["h"].Value);
            if (h > 23) w.Problem = "That isn't a valid time.";
            w.Hour = h;
            w.Minute = m.Groups["mm"].Success ? int.Parse(m.Groups["mm"].Value, CultureInfo.InvariantCulture) : 0;
            if (m.Groups["ap"].Success)
            {
                if (h > 12 || h == 0) w.Problem = "That isn't a valid time.";
                w.Pm = m.Groups["ap"].Value.StartsWith("p", StringComparison.OrdinalIgnoreCase);
            }
            else if (h > 12 || h == 0) w.Pm = h >= 12;
        }
        return s;
    }

    private static void SetDate(When w, int dd, int mm, Group yy, DateTimeOffset now)
    {
        var year = now.Year;
        if (yy.Success)
        {
            year = int.Parse(yy.Value, CultureInfo.InvariantCulture);
            if (year < 100) year += 2000;
            w.DateHasYear = true;
        }
        if (mm < 1 || mm > 12 || dd < 1 || dd > DateTime.DaysInMonth(year, mm))
        {
            w.Problem = "That date doesn't exist.";
            return;
        }
        w.Date = new DateTime(year, mm, dd);
    }

    private static void SetInterval(When w, double minutes, DateTimeOffset now)
    {
        const string Supported = "I can repeat a reminder every 1, 2, 3, 4, 5, 6, 10, 12, 15, 20 or 30 minutes, or every 1, 2, 3, 4, 6, 8 or 12 hours.";
        if (double.IsNaN(minutes) || minutes < 1 || minutes != Math.Floor(minutes)) { w.Problem = Supported; return; }
        var mins = (int)minutes;
        if (mins < 60 && 60 % mins == 0)
            w.IntervalCron = mins == 1 ? "* * * * *" : $"*/{mins} * * * *";
        else if (mins % 60 == 0 && 24 % (mins / 60) == 0)
            w.IntervalCron = mins == 60 ? $"{now.Minute} * * * *" : $"{now.Minute} */{mins / 60} * * *";
        else
            w.Problem = Supported;
    }

    private static readonly Dictionary<string, (int H, int M)> PartDefault = new()
    {
        ["morning"] = (9, 0), ["afternoon"] = (14, 0), ["evening"] = (18, 0), ["night"] = (21, 0)
    };

    /// <summary>24-hour clock for a day that was named ("tomorrow at 7" = 7 am, "on friday at 5" = 5 pm).</summary>
    private static (int H, int M) DayClock(When w)
    {
        if (w.Midnight) return (0, 0);
        if (w.Hour is not { } h) return w.Part is { } p ? PartDefault[p] : (9, 0);
        if (w.Pm == true) return (h % 12 + 12, w.Minute);
        if (w.Pm == false) return (h % 12, w.Minute);
        if (w.Part == "morning") return (h == 12 ? 12 : h % 12, w.Minute);
        if (w.Part == "night" && h == 12) return (0, w.Minute);   // raat 12 baje = midnight
        if (w.Part is not null) return (h % 12 + 12, w.Minute);
        return (h >= 7 && h <= 12 ? h : h + 12, w.Minute);   // 7..12 → morning/noon, 1..6 → afternoon/evening
    }

    private static DateTimeOffset Local(DateTime date, int h, int m)
    {
        var dt = date.Date.AddHours(h).AddMinutes(m);
        return new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt));
    }

    private static (DateTimeOffset? At, string? Cron, string? Problem) Resolve(When w, DateTimeOffset now)
    {
        if (w.Problem is not null) return (null, null, w.Problem);
        if (w.IntervalCron is not null) return (null, w.IntervalCron, null);
        if (w.Recurring)
        {
            var (h, mi) = DayClock(w);
            if (w.Before is { } off)
            {
                var t = TimeSpan.FromHours(h) + TimeSpan.FromMinutes(mi) - off;
                t = TimeSpan.FromMinutes(((t.TotalMinutes % 1440) + 1440) % 1440);
                (h, mi) = (t.Hours, t.Minutes);
            }
            return (null, w.Dom is { } dom ? $"{mi} {h} {dom} * *" : $"{mi} {h} * * {w.Dow}", null);
        }

        DateTimeOffset at;
        var explicitDay = false;
        if (w.Relative.HasValue || w.RelativeMonths > 0)
        {
            var b = now.Add(w.Relative ?? TimeSpan.Zero).AddMonths(w.RelativeMonths);
            if (w.RelativeIsDays && (w.Hour.HasValue || w.Part is not null || w.Midnight))
            {
                var (h, mi) = DayClock(w);
                at = Local(b.Date.AddDays(w.Midnight ? 1 : 0), h, mi);
            }
            else at = b;
            explicitDay = true;
        }
        else
        {
            DateTime date;
            var sameWeekday = false;
            if (w.Date is { } d)
            {
                date = d;
                if (!w.DateHasYear && date < now.Date) date = date.AddYears(1);
                explicitDay = true;
            }
            else if (w.AddDays is { } add) { date = now.Date.AddDays(add); explicitDay = true; }
            else if (w.Weekday is { } wd)
            {
                var diff = ((int)wd - (int)now.DayOfWeek + 7) % 7;
                if (diff == 0 && w.NextWeekday) diff = 7;
                sameWeekday = diff == 0;
                date = now.Date.AddDays(diff);
                explicitDay = !sameWeekday;
            }
            else
            {
                if (w.Before is not null && !w.Hour.HasValue && !w.Midnight && w.Part is null)
                    return (null, null, "Before what time? For example: \"15 minutes before 3 pm\".");
                date = now.Date;
            }

            if (w.Midnight)
                at = Local(date.AddDays(1), 0, 0);
            else if (!explicitDay && w.Hour is { } hr && w.Pm is null && w.Part is null && hr >= 1 && hr <= 12)
            {
                // "at 7:45" said at 6:30 → 7:45 am today; said at 9:00 → 7:45 pm today.
                var am = Local(date, hr % 12, w.Minute);
                var pm = Local(date, hr % 12 + 12, w.Minute);
                at = am > now ? am : pm > now ? pm : Local(date.AddDays(sameWeekday ? 7 : 1), DayClock(w).H, w.Minute);
            }
            else
            {
                var (h, mi) = DayClock(w);
                at = Local(date, h, mi);
                if (at <= now && !explicitDay)
                    at = at.AddDays(sameWeekday ? 7 : 1);
            }
        }

        if (w.Before is { } before) at -= before;
        if (at <= now.AddSeconds(2))
            return (null, null, w.Before is not null ? "That would be in the past." : "That time has already passed.");
        return (at, null, null);
    }

    // ── Snooze ────────────────────────────────────────────────────────────────

    private static readonly Regex SnoozeLead = new(@"^(?:snooze|remind\s+me\s+(?:again|later)|ask\s+me\s+again)\b(?<rest>.*)$", O);
    private static readonly Regex SnoozeFor = new(
        $@"\b(?:(?:for|by|in|after)\s+)?(?:(?<h>{Num})\s+(?:hours?|hrs?)\s+(?:and\s+)?(?<m>{Num})\s+(?:minutes?|mins?)|(?<hh>(?:an?|one)\s+(?:hour|hr)\s+and\s+a\s+half)|(?<half>half\s+an?\s+hour)|(?<n>{Num})\s+(?<u>minutes?|mins?|hours?|hrs?)|(?<bare>\d{{1,3}})\s*$)", O);

    private static Result? Snooze(string t)
    {
        var m = SnoozeLead.Match(t);
        if (!m.Success) return null;
        var rest = m.Groups["rest"].Value;
        double minutes = 10;
        var d = SnoozeFor.Match(rest);
        if (d.Success)
        {
            minutes = d.Groups["h"].Success ? ToNumber(d.Groups["h"].Value) * 60 + ToNumber(d.Groups["m"].Value)
                    : d.Groups["hh"].Success ? 90
                    : d.Groups["half"].Success ? 30
                    : d.Groups["n"].Success ? Span(ToNumber(d.Groups["n"].Value), d.Groups["u"].Value).TotalMinutes
                    : ToNumber(d.Groups["bare"].Value);
            rest = rest[..d.Index] + " " + rest[(d.Index + d.Length)..];
        }
        if (double.IsNaN(minutes) || minutes <= 0) return null;
        var e = new Dictionary<string, object> { ["snoozeMinutes"] = minutes };
        var reference = Reference(rest);
        // "remind me later to call mom" sets a new reminder (it asks when), it is not a snooze.
        if (!t.StartsWith("snooze", StringComparison.OrdinalIgnoreCase) && reference.Length > 0) return null;
        if (reference.Length > 0) e["scheduleId"] = reference;
        return new Result("SnoozeReminder", CapabilityId.SnoozeReminder, e);
    }

    // ── List ──────────────────────────────────────────────────────────────────

    private static readonly Regex ListLead = new(
        @"^(?:what|what's|whats|which|show|list|tell\s+me|read|give\s+me|display|check|see|view|any|do\s+i\s+have|have\s+i\s+got|did\s+i\s+set|when|when's|whens|is\s+there|are\s+there|how\s+many|get)\b", O);

    private static readonly Regex RemindWhatIHave = new(
        @"^remind\s+me\s+(?:of\s+)?(?:what\s+i\s+have|what(?:'s|\s+is)\s+(?:on\s+my\s+(?:list|schedule|plate)|coming\s+up)|my\s+(?:reminders|schedule))\b", O);

    private static Result? List(string t)
    {
        var remindWhat = RemindWhatIHave.IsMatch(t);
        if (!remindWhat && (!ListLead.IsMatch(t) || !Regex.IsMatch(t, RemWord, O))) return null;
        if (Regex.IsMatch(t, @"\b(?:cancel|delete|remove|clear|snooze|pause|resume|move|change|reschedule|postpone)\b", O)) return null;
        var e = new Dictionary<string, object>
        {
            ["includeDisabled"] = Regex.IsMatch(t, @"\b(?:all|cancell?ed|disabled|deleted|inactive|old|past|completed|finished|paused)\b", O)
        };
        if (Regex.IsMatch(t, @"\b(?:today|tonight)\b", O)) e["day"] = "today";
        else if (Regex.IsMatch(t, @"\btomorrow\b", O)) e["day"] = "tomorrow";
        else if (Regex.IsMatch(t, @"\b(?:this\s+week|week)\b", O)) e["day"] = "week";
        if (Regex.IsMatch(t, @"\bnext\b", O)) e["next"] = true;
        return new Result("ListReminders", CapabilityId.ListReminders, e);
    }

    // ── Cancel ────────────────────────────────────────────────────────────────

    private static readonly Regex CancelLead = new(
        $@"^(?:cancel|delete|remove|clear|erase|drop|discard|get\s+rid\s+of|stop|forget\s+about|forget)\s+(?<rest>.*{RemWord}.*)$", O);
    private static readonly Regex StopReminding = new(@"^(?:stop|quit|don'?t\s+keep)\s+reminding\s+me(?:\s+(?:to|about|of))?(?<rest>.*)$", O);

    private static Result? Cancel(string t)
    {
        var e = new Dictionary<string, object>();
        var translated = Regex.Match(t,
            @"^(?:mere\s+|meri\s+)?sab(?:hi)?\s+(?<target>.+?)\s+(?:ko\s+)?(?:cancel|delete|remove|band)\s+(?:kar do|karo|kar dijiye)$", O);
        if (translated.Success)
            t = "cancel all " + translated.Groups["target"].Value;
        var m = StopReminding.Match(t);
        if (m.Success)
        {
            var about = m.Groups["rest"].Value;
            if (Regex.IsMatch(about, @"\b(?:all|every|each|both|except|unless)\b", O))
                e["scopeUnclear"] = true;
            else
                AddReference(e, about);
            if (!e.ContainsKey("scheduleId") && !e.ContainsKey("scopeUnclear")) e["recent"] = true;   // bare "stop reminding me": the one that just went off
            return new Result("CancelSchedule", CapabilityId.CancelSchedule, e);
        }
        m = CancelLead.Match(t);
        if (!m.Success) return null;
        var rest = m.Groups["rest"].Value;
        if (Regex.IsMatch(rest, @"\b(?:all|every|each)\b", O))
        {
            var scope = Regex.Match(rest,
                @"^(?:(?:my|the)\s+)?(?:all|every|each)\s+(?:(?:my|the)\s+)?(?:(?<before>.+?)\s+)?(?<kind>reminders?|alarms?|timers?)(?:\s+(?:about|for|titled|named|called)\s+(?<after>.+))?$", O);
            var before = scope.Groups["before"].Value;
            var after = scope.Groups["after"].Value;
            var filter = (before.Length > 0 ? before : after).Trim().Trim('"', '\'').Trim();
            if (!scope.Success || before.Length > 0 && after.Length > 0 ||
                Regex.IsMatch(filter, @"\b(?:and|or|except|but|unless|without|not|only|keep|then|all|every|each)\b|[,;]", O) ||
                (before.Length + after.Length > 0 && filter.Length == 0))
                e["scopeUnclear"] = true;
            else
            {
                var kind = scope.Groups["kind"].Value.ToLowerInvariant();
                e["scheduleId"] = kind.StartsWith("alarm") ? "all alarms" : kind.StartsWith("timer") ? "all timers" : filter.Length > 0 ? "all reminders" : "all";
                if (filter.Length > 0) e["nameFilter"] = filter;
            }
        }
        else if (Regex.IsMatch(rest, @"\b(?:both|except|unless|but|without)\b", O))
            e["scopeUnclear"] = true;
        else
            AddReference(e, rest);
        return new Result("CancelSchedule", CapabilityId.CancelSchedule, e);
    }

    // ── Pause / resume ────────────────────────────────────────────────────────

    public static bool IsCancellationScopePreserved(string original, IReadOnlyDictionary<string, object> arguments)
    {
        static string? Read(IReadOnlyDictionary<string, object> values, string name) =>
            values.FirstOrDefault(item => item.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value?.ToString();

        var proposed = Read(arguments, "scheduleId")?.Trim();
        var parsed = TryParse(original);
        var expected = parsed?.CapabilityId == CapabilityId.CancelSchedule ? parsed.Entities : null;
        var expectedId = expected is null ? null : Read(expected, "scheduleId");
        static bool IsBulk(string? id) => id?.ToLowerInvariant() is "all" or "all reminders" or "all alarms" or "all timers";
        if (expected is not null && string.Equals(Read(expected, "scopeUnclear"), "true", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!IsBulk(proposed) && !IsBulk(expectedId))
            return expected is null || expectedId is null ||
                   string.Equals(proposed, expectedId, StringComparison.OrdinalIgnoreCase);
        return string.Equals(proposed, expectedId, StringComparison.OrdinalIgnoreCase) && expected is not null &&
               string.Equals(Read(arguments, "nameFilter")?.Trim(), Read(expected, "nameFilter"), StringComparison.OrdinalIgnoreCase);
    }

    private static readonly Regex PauseLead = new(
        $@"^(?:pause|disable|turn\s+off|switch\s+off|mute|silence|deactivate|suspend|put\s+on\s+hold|hold)\s+(?<rest>.*{RemWord}.*)$", O);
    private static readonly Regex ResumeLead = new(
        $@"^(?:resume|unpause|un-pause|enable|re-?enable|turn\s+on|switch\s+on|reactivate|re-?activate|restart|continue|unmute|un-mute|turn\s+back\s+on)\s+(?<rest>.*{RemWord}.*)$", O);

    private static Result? Pause(string t)
    {
        var m = PauseLead.Match(t);
        var enabled = false;
        if (!m.Success) { m = ResumeLead.Match(t); enabled = true; }
        if (!m.Success) return null;
        var e = new Dictionary<string, object> { ["enabled"] = enabled };
        AddReference(e, m.Groups["rest"].Value);
        return new Result("ModifyReminder", CapabilityId.ModifyReminder, e);
    }

    // ── Modify ────────────────────────────────────────────────────────────────

    private static readonly Regex Rename = new($@"^rename\s+(?!(?:the\s+)?file\s)(?<ref>.*?{RemWord}.*?)\s+(?:to|as)\s+(?<msg>.+)$", O);
    private static readonly Regex ChangeText = new($@"^(?:change|update|edit)\s+(?:the\s+)?(?:text|message|wording|name|title)\s+of\s+(?<ref>.+?)\s+to\s+(?<msg>.+)$", O);
    private static readonly Regex PushBy = new(
        $@"^(?:push(?:\s+(?:back|out))?|postpone|delay|move|shift|put\s+off)\s+(?<ref>.*?{RemWord}.*?)\s+(?:(?:back|forward)\s+(?:(?:by|for)\s+)?|(?:by|for)\s+)(?<dur>.+)$", O);
    private static readonly Regex MoveTo = new(
        $@"^(?<verb>move|change|reschedule|push(?:\s+back)?|postpone|delay|shift|update|set|edit|make)\s+(?<body>.*{RemWord}.+)$", O);

    private static Result? Modify(string t, DateTimeOffset now)
    {
        var e = new Dictionary<string, object>();
        var m = Rename.Match(t);
        if (!m.Success) m = ChangeText.Match(t);
        if (m.Success)
        {
            AddReference(e, m.Groups["ref"].Value);
            e["message"] = CleanMessage(m.Groups["msg"].Value);
            return new Result("ModifyReminder", CapabilityId.ModifyReminder, e);
        }

        m = PushBy.Match(t);
        if (m.Success)
        {
            var d = SnoozeFor.Match(m.Groups["dur"].Value);
            if (d.Success)
            {
                var minutes = d.Groups["h"].Success ? ToNumber(d.Groups["h"].Value) * 60 + ToNumber(d.Groups["m"].Value)
                            : d.Groups["hh"].Success ? 90
                            : d.Groups["half"].Success ? 30
                            : d.Groups["n"].Success ? Span(ToNumber(d.Groups["n"].Value), d.Groups["u"].Value).TotalMinutes
                            : ToNumber(d.Groups["bare"].Value);
                if (!double.IsNaN(minutes) && minutes > 0)
                {
                    AddReference(e, m.Groups["ref"].Value);
                    e["postponeMinutes"] = minutes;
                    return new Result("ModifyReminder", CapabilityId.ModifyReminder, e);
                }
            }
        }

        m = MoveTo.Match(t);
        if (!m.Success) return null;
        var body = m.Groups["body"].Value;
        // "move my reminder to call mom to 5 pm": try each " to " from the left until the rest is only a time
        // ("change the dentist reminder to tomorrow at 10 am" keeps "tomorrow").
        foreach (Match sep in Regex.Matches(body, @"\s(?:to|for|at|until)\s", O))
        {
            var reference = body[..sep.Index];
            if (!Regex.IsMatch(reference, RemWord, O)) continue;
            var right = body[sep.Index..];
            var (when, leftover) = Extract(right, now);
            if (!when.HasTime || CleanMessage(leftover).Length > 0) continue;
            AddReference(e, reference);
            var (at, cron, problem) = Resolve(when, now);
            if (problem is not null) e["clarify"] = Sir(problem);
            else if (cron is not null) e["recurrence"] = cron;
            else e["fireAtUtc"] = at!.Value.ToString("O", CultureInfo.InvariantCulture);
            return new Result("ModifyReminder", CapabilityId.ModifyReminder, e);
        }
        return null;
    }
}
