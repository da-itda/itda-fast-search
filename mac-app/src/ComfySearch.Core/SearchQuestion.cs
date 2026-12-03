using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ComfySearch.Core;

public enum FileField { Name, Folder, Type, Modified, Created, Size }

public sealed record SortRule(FileField Field, bool Descending);

public sealed record SearchView(string Name, string Query, FileField[] Groups, SortRule[] Sort)
{
    public static SearchView Default { get; } = new("", "", [], []);
}

public sealed record SearchQuestion(
    string[][] Terms, string[] Excluded, string[] Extensions, string? Folder,
    DateTime? FromUtc, DateTime? BeforeUtc, bool UseCreated, string? Period)
{
    private static readonly Regex Explicit = new(
        """(?<!\S)(?<key>ext|in):(?:"(?<value>[^"]+)"|(?<value>\S+))""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RelativeDate = new(
        @"(?<![\p{L}\p{N}])(?:최근\s*(?<days>[0-9]{1,4})\s*일(?:\s*(?:이내|내|동안|간))?|(?:in\s+the\s+|the\s+)?(?:last|past)\s+(?<days>[0-9]{1,4})\s+days?|(?<week>지난\s*주|이번\s*주)(?:에)?|(?<week>last\s+week|this\s+week)|(?<day>오늘|어제)(?:에)?|(?<day>today|yesterday))(?![\p{L}\p{N}])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex DateVerb = new(
        @"(?<!\S)(수정\s*한|수정된|수정|고친|편집\s*한|편집한|생성\s*한|생성된|만든|modified|updated|edited|created)(?!\S)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex Tokens = new(
        """(?<exclude>-)?(?:"(?<term>[^"]+)"|(?<term>[^\s"]+))""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex RequestTail = new(
        @"(?:\s|^)(?:좀\s+)?(?:찾아\s*줘(?:요)?|찾아\s*주세요|보여\s*줘(?:요)?|보여\s*주세요|찾기|파일들?)\s*[?.!]?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly (string[] Words, string[] Extensions)[] FileTypes =
    [
        (["pdf"], [".pdf"]), (["ppt", "pptx", "파워포인트"], [".ppt", ".pptx"]),
        (["docx", "워드"], [".docx"]),
        (["엑셀", "excel"], [".xlsx", ".xls", ".xlsm", ".csv"]),
        (["마크다운", "markdown"], [".md", ".markdown"])
    ];
    private const string MeetingFollowUp = "회의 후 할 일";
    private const string MeetingParaphrase = "회의에서 다음에 하기로 한 일";
    private static readonly string[][] Aliases =
    [
        [MeetingParaphrase, MeetingFollowUp, "후속 조치", "액션 아이템", "action items", "할 일", "todo"],
        ["발표 자료", "발표", "프레젠테이션", "presentation", "슬라이드", "ppt", "pptx"],
        ["회의록", "회의 메모", "회의 내용", "meeting minutes", "meeting notes"],
        ["과제", "숙제", "assignment", "리포트", "보고서"],
        ["이력서", "resume", "résumé", "cv"],
        ["견적서", "견적", "견적표", "quotation"],
        ["계약서", "계약", "contract", "agreement"]
    ];
    private static readonly (string Text, string[] Words, string[] Terms)[] Phrases =
        Aliases.SelectMany(group => group.Select(text =>
                (Text: text, Words: text.Split(' '), Terms: new[] { text }.Concat(group.Where(alias => alias != text)).ToArray())))
            .OrderByDescending(item => item.Text.Length).ToArray();

    public bool HasText => Terms.Length != 0 || Excluded.Length != 0;

    internal static bool NeedsMeetingContext(string phrase, string synonym) =>
        phrase is (MeetingFollowUp or MeetingParaphrase) && synonym is ("할 일" or "todo");

    public static SearchQuestion Parse(string input, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        string text = SearchText.Key(input);
        var extensions = new HashSet<string>(StringComparer.Ordinal);
        string? folder = null;
        text = Explicit.Replace(text, match =>
        {
            string value = match.Groups["value"].Value;
            if (match.Groups["key"].Value == "in")
                folder = value.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)
                    .TrimEnd(Path.DirectorySeparatorChar);
            else
                foreach (string ext in value.Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    extensions.Add("." + ext.TrimStart('.'));
            return " ";
        });

        DateTime? from = null;
        DateTime? before = null;
        string? period = null;
        bool created = false;
        Match? date = FindUnquoted(RelativeDate, text);
        if (date != null)
        {
            DateTime today = TimeZoneInfo.ConvertTime(now, zone).Date;
            bool english = char.IsAsciiLetter(date.Value[0]);
            if (date.Groups["days"].Success &&
                int.TryParse(date.Groups["days"].Value, CultureInfo.InvariantCulture, out int days))
            {
                from = now.UtcDateTime.AddDays(-days);
                before = now.UtcDateTime.AddTicks(1);
                period = english ? $"Last {days} {(days == 1 ? "day" : "days")}" : $"최근 {days}일";
            }
            else if (date.Groups["week"].Success)
            {
                string week = date.Groups["week"].Value;
                bool previous = week.StartsWith("지난", StringComparison.Ordinal) ||
                    week.StartsWith("last", StringComparison.OrdinalIgnoreCase);
                DateTime monday = today.AddDays(-((7 + (int)today.DayOfWeek - (int)DayOfWeek.Monday) % 7));
                DateTime start = previous ? monday.AddDays(-7) : monday;
                from = TimeZoneInfo.ConvertTimeToUtc(start, zone);
                before = TimeZoneInfo.ConvertTimeToUtc(start.AddDays(7), zone);
                period = english ? (previous ? "Last week" : "This week") : (previous ? "지난주" : "이번 주");
            }
            else
            {
                string day = date.Groups["day"].Value;
                bool yesterday = day == "어제" || day.Equals("yesterday", StringComparison.OrdinalIgnoreCase);
                DateTime start = yesterday ? today.AddDays(-1) : today;
                from = TimeZoneInfo.ConvertTimeToUtc(start, zone);
                before = TimeZoneInfo.ConvertTimeToUtc(start.AddDays(1), zone);
                period = english ? (yesterday ? "Yesterday" : "Today") : (yesterday ? "어제" : "오늘");
            }
            text = text.Remove(date.Index, date.Length).Insert(date.Index, " ");
            Match? verb = FindUnquoted(DateVerb, text);
            if (verb != null)
            {
                string word = verb.Value;
                created = word.StartsWith("생성", StringComparison.Ordinal) || word == "만든" ||
                    word.Equals("created", StringComparison.OrdinalIgnoreCase);
                text = text.Remove(verb.Index, verb.Length).Insert(verb.Index, " ");
            }
        }

        string previousText;
        do
        {
            previousText = text;
            text = RequestTail.Replace(text, "").Trim();
        }
        while (previousText != text);

        // Match longer phrases before single words so a paraphrase maps to one concept.
        var groups = new List<string[]>();
        var excluded = new List<string>();
        var words = Tokens.Matches(text).Select(match =>
            (Text: match.Groups["term"].Value.TrimEnd('?', '!'), Exclude: match.Groups["exclude"].Success)).ToArray();
        for (int i = 0; i < words.Length; i++)
        {
            var word = words[i];
            if (word.Text.Length == 0)
                continue;
            if (word.Exclude)
            {
                excluded.Add(word.Text);
                continue;
            }
            if (word.Text.StartsWith("*.", StringComparison.Ordinal) && word.Text.Length > 2)
            {
                extensions.Add(word.Text[1..]);
                continue;
            }
            bool fileType = false;
            foreach (var type in FileTypes)
            {
                if (!type.Words.Contains(word.Text, StringComparer.Ordinal))
                    continue;
                foreach (string ext in type.Extensions)
                    extensions.Add(ext);
                fileType = true;
                break;
            }
            if (fileType)
                continue;
            string[]? expansion = null;
            foreach ((string phrase, string[] parts, string[] alternatives) in Phrases)
            {
                bool wholePhrase = phrase == word.Text;
                if (!wholePhrase && !MatchesPhrase(words, i, parts))
                    continue;
                expansion = alternatives;
                if (!wholePhrase)
                    i += parts.Length - 1;
                break;
            }
            groups.Add(expansion ?? [word.Text]);
        }

        return new SearchQuestion([.. groups], [.. excluded], [.. extensions], folder, from, before, created, period);
    }

    private static Match? FindUnquoted(Regex expression, string text)
    {
        int position = 0;
        bool quoted = false;
        foreach (Match match in expression.Matches(text))
        {
            for (; position < match.Index; position++)
                if (text[position] == '"') quoted = !quoted;
            if (!quoted) return match;
        }
        return null;
    }

    private static bool MatchesPhrase((string Text, bool Exclude)[] words, int start, string[] phrase)
    {
        if (start + phrase.Length > words.Length)
            return false;
        for (int i = 0; i < phrase.Length; i++)
        {
            var word = words[start + i];
            if (word.Exclude || word.Text != phrase[i])
                return false;
        }
        return true;
    }
}

internal static class SearchText
{
    private const string InitialLetters = "ㄱㄲㄴㄷㄸㄹㅁㅂㅃㅅㅆㅇㅈㅉㅊㅋㅌㅍㅎ";

    public static string Key(string text) => Display(text).ToLowerInvariant();

    public static string Display(string text)
    {
        try
        {
            return text.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // Keep unusual UTF-16 file names searchable with the code units returned by the file system.
            return text;
        }
    }

    public static string Compact(string text) =>
        text.IndexOfAny([' ', '_', '-']) < 0 ? text : text.Replace(" ", "").Replace("_", "").Replace("-", "");

    public static string? Initials(string text)
    {
        if (!text.Any(c => c is >= '가' and <= '힣'))
            return null;
        return string.Create(text.Length, text, (destination, source) =>
        {
            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];
                destination[i] = c is >= '가' and <= '힣' ? InitialLetters[(c - '가') / (21 * 28)] : c;
            }
        });
    }

    public static bool Matches(string text, string term, string compact, bool initials) =>
        term.Length > 0 && (text.Contains(term, StringComparison.Ordinal) ||
            compact.Length > 0 && Compact(text).Contains(compact, StringComparison.Ordinal) ||
            initials && Initials(Compact(text))?.Contains(term, StringComparison.Ordinal) == true);

    public static bool IsInitials(string text) =>
        text.Length >= 2 && text.All(c => InitialLetters.Contains(c));

    public static bool NearWord(string name, string query)
    {
        var source = name.AsSpan();
        for (int start = 0; start < source.Length;)
        {
            if (!char.IsLetterOrDigit(source[start]))
            {
                start++;
                continue;
            }
            int end = start + 1;
            while (end < source.Length && char.IsLetterOrDigit(source[end]))
                end++;
            if (OneEdit(source[start..end], query))
                return true;
            start = end;
        }
        return false;
    }

    private static bool OneEdit(ReadOnlySpan<char> left, ReadOnlySpan<char> right)
    {
        if (Math.Abs(left.Length - right.Length) > 1)
            return false;
        if (left.Length > right.Length)
            return OneEdit(right, left);
        int i = 0;
        while (i < left.Length && left[i] == right[i])
            i++;
        if (i == left.Length)
            return true;
        if (left.Length < right.Length)
            return left[i..].SequenceEqual(right[(i + 1)..]);
        return left[(i + 1)..].SequenceEqual(right[(i + 1)..]) ||
               (i + 1 < left.Length && left[i] == right[i + 1] && left[i + 1] == right[i] &&
                left[(i + 2)..].SequenceEqual(right[(i + 2)..]));
    }
}
