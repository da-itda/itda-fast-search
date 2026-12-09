using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace ComfySearch.Core;

/// <summary>
/// Why a file is related to the one being looked at. Clients turn these codes into their own words.
/// </summary>
public static class RelatedReason
{
    public const string SameName = "sameName";            // same name, another format, same folder
    public const string LinksTo = "linksTo";              // the note links to this one
    public const string LinkedFrom = "linkedFrom";        // this note links to the one being looked at
    public const string Version = "version";              // same name apart from v2, final, (1), a date
    public const string OpenedTogether = "openedTogether";
    public const string SameDay = "sameDay";              // same folder, changed within half a day
    public const string CreatedTogether = "createdTogether";
}

public sealed record RelatedFile(string Path, string Name, string Folder, string Kind, DateTime ModifiedUtc,
    string[] Reasons, int OpenedTogether);

public sealed partial class ContentCatalog
{
    private const int RelatedLimit = 15;
    private static readonly TimeSpan SameDayWindow = TimeSpan.FromHours(12);
    private static readonly TimeSpan CreatedWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan OpenWindow = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Files connected to <paramref name="file"/> by the traces people leave without meaning to: names,
    /// folders, times, what they open together, and wiki links in notes. Nothing is read from disk.
    /// </summary>
    public RelatedFile[] Related(CatalogScope scope, string file, CancellationToken ct)
    {
        scope = scope.Normalize();
        using var db = Open(writer: false);
        if (db == null)
            return [];
        using var tx = db.BeginTransaction(deferred: true);
        if (Get(db, "scope", tx) != scope.Key)
            return [];
        bool hasKind = HasEntryKind(db, tx);

        var files = new List<(FileEntry Entry, SearchItemKind Kind)>();
        (FileEntry Entry, SearchItemKind Kind)? target = null;
        using (var command = Command(db, "SELECT path, modified, created, bytes, " +
            (hasKind ? "kind" : $"{(int)SearchItemKind.Other}") + " FROM files WHERE " + ScopeFilter(scope), tx))
        {
            BindScope(command, scope);
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                if ((files.Count & 1023) == 0)
                    ct.ThrowIfCancellationRequested();
                var row = (ReadFile(rows, 0), (SearchItemKind)rows.GetInt32(4));
                if (row.Item1.Path == file)
                    target = row;
                else if (row.Item2 is SearchItemKind.Document or SearchItemKind.Other &&
                    !Path.GetFileName(row.Item1.Path).StartsWith('.'))
                    files.Add(row);
            }
        }
        if (target is not { } self)
            return [];

        var found = new Dictionary<string, (FileEntry Entry, SearchItemKind Kind, HashSet<string> Reasons, int Score, int Opened)>(
            StringComparer.Ordinal);
        void Add(FileEntry entry, SearchItemKind kind, string reason, int score, int opened = 0)
        {
            if (!found.TryGetValue(entry.Path, out var item))
                item = (entry, kind, new HashSet<string>(StringComparer.Ordinal), 0, 0);
            if (item.Reasons.Add(reason))
                item.Score += score;
            item.Opened = Math.Max(item.Opened, opened);
            found[entry.Path] = item;
        }

        string folder = Path.GetDirectoryName(file) ?? "";
        string baseName = SearchText.Key(Path.GetFileNameWithoutExtension(file));
        string? stem = VersionStem(Path.GetFileName(file));
        var siblings = files.Where(item => Path.GetDirectoryName(item.Entry.Path) == folder).ToArray();

        foreach (var item in siblings)
            if (SearchText.Key(Path.GetFileNameWithoutExtension(item.Entry.Path)) == baseName)
                Add(item.Entry, item.Kind, RelatedReason.SameName, 60);

        if (stem != null)
        {
            var versions = files.Where(item => VersionStem(Path.GetFileName(item.Entry.Path)) == stem &&
                    !(found.TryGetValue(item.Entry.Path, out var known) && known.Reasons.Contains(RelatedReason.SameName)))
                .OrderBy(item => Path.GetDirectoryName(item.Entry.Path) == folder ? 0 : 1)
                .ThenByDescending(item => item.Entry.ModifiedUtc).Take(8);
            foreach (var item in versions)
                Add(item.Entry, item.Kind, RelatedReason.Version, 45);
        }

        foreach (var item in siblings
            .Where(item => (item.Entry.ModifiedUtc - self.Entry.ModifiedUtc).Duration() <= SameDayWindow)
            .OrderBy(item => (item.Entry.ModifiedUtc - self.Entry.ModifiedUtc).Duration()).Take(8))
            Add(item.Entry, item.Kind, RelatedReason.SameDay, 25);

        // A handful of files made at once is one piece of work; hundreds are a copied or unpacked folder.
        var createdNear = self.Entry.CreatedUtc.Year > 1980
            ? files.Where(item => (item.Entry.CreatedUtc - self.Entry.CreatedUtc).Duration() <= CreatedWindow).ToArray()
            : [];
        if (createdNear.Length <= 20)
            foreach (var item in createdNear.OrderBy(item => (item.Entry.CreatedUtc - self.Entry.CreatedUtc).Duration()).Take(5))
                Add(item.Entry, item.Kind, RelatedReason.CreatedTogether, 20);

        var byPath = files.ToDictionary(item => item.Entry.Path, StringComparer.Ordinal);
        foreach (var (path, count) in OpenedWith(db, tx, file))
            if (byPath.TryGetValue(path, out var item))
                Add(item.Entry, item.Kind, RelatedReason.OpenedTogether, Math.Min(30 + 10 * count, 70), count);

        if (Path.GetExtension(file).ToLowerInvariant() is ".md" or ".markdown")
            foreach (var (path, reason) in NoteLinks(db, tx, scope, self.Entry, ct))
                if (byPath.TryGetValue(path, out var item))
                    Add(item.Entry, item.Kind, reason, 55);

        tx.Commit();
        return found.Values.OrderByDescending(item => item.Score)
            .ThenByDescending(item => item.Entry.ModifiedUtc).Take(RelatedLimit)
            .Select(item => new RelatedFile(item.Entry.Path, SearchText.Display(Path.GetFileName(item.Entry.Path)),
                Path.GetDirectoryName(item.Entry.Path) ?? "", item.Kind.ToString().ToLowerInvariant(),
                item.Entry.ModifiedUtc, [.. item.Reasons.OrderBy(ReasonOrder)], item.Opened))
            .ToArray();
    }

    private static int ReasonOrder(string reason) => reason switch
    {
        RelatedReason.SameName => 0, RelatedReason.LinksTo => 1, RelatedReason.LinkedFrom => 2,
        RelatedReason.Version => 3, RelatedReason.OpenedTogether => 4, RelatedReason.SameDay => 5, _ => 6
    };

    /// <summary>How many separate times each other file was opened within a few minutes of this one.</summary>
    private static Dictionary<string, int> OpenedWith(SqliteConnection db, SqliteTransaction tx, string file)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (Scalar(db, "SELECT 1 FROM sqlite_master WHERE name = 'open_events'", tx) == null)
            return counts;
        var times = new List<long>();
        using (var command = Command(db, "SELECT at FROM open_events WHERE path = $path ORDER BY at DESC LIMIT 50",
            tx, ("$path", file)))
        using (var rows = command.ExecuteReader())
            while (rows.Read())
                times.Add(rows.GetInt64(0));
        long window = OpenWindow.Ticks;
        foreach (long at in times)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            using var command = Command(db, """
                SELECT path FROM open_events WHERE at BETWEEN $from AND $to AND path <> $path
                """, tx, ("$from", at - window), ("$to", at + window), ("$path", file));
            using var rows = command.ExecuteReader();
            while (rows.Read())
                if (seen.Add(rows.GetString(0)))
                    counts[rows.GetString(0)] = counts.GetValueOrDefault(rows.GetString(0)) + 1;
        }
        return counts;
    }

    private IEnumerable<(string Path, string Reason)> NoteLinks(SqliteConnection db, SqliteTransaction tx,
        CatalogScope scope, FileEntry self, CancellationToken ct)
    {
        var notes = new List<NoteDocument>();
        string[] ownLinks = [];
        using (var command = Command(db, """
            SELECT path, modified, created, bytes, aliases, links FROM files WHERE
            state IN (1,2,6) AND extension IN ('.md','.markdown') AND
            """ + ScopeFilter(scope), tx))
        {
            BindScope(command, scope);
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                string[] links = JsonSerializer.Deserialize<string[]>(rows.GetString(5)) ?? [];
                var entry = ReadFile(rows, 0);
                if (entry.Path == self.Path)
                    ownLinks = links;
                notes.Add(new NoteDocument(entry, "", JsonSerializer.Deserialize<string[]>(rows.GetString(4)) ?? [], links));
            }
        }
        var index = NoteIndex.FromCatalog(notes, scope.Roots, ct);
        foreach (string path in index.LinkedTo(new IndexedFile(self)))
        {
            string name = SearchText.Key(Path.GetFileNameWithoutExtension(path));
            bool outgoing = ownLinks.Any(link => link == name || link.EndsWith("/" + name, StringComparison.Ordinal));
            yield return (path, outgoing ? RelatedReason.LinksTo : RelatedReason.LinkedFrom);
        }
    }

    private static readonly Regex VersionSuffix = new(
        @"(\s*[\(\[]\d{1,3}[\)\]]" +                                       // (1) [2]
        @"|[\s_\-.]*(v|ver|rev)\.?\s*\d+(\.\d+)*" +                        // v2, ver 1.3
        @"|[\s_\-]*(final|최종본?|수정본?|복사본|사본|copy|draft|초안|완성본?|old|new|backup|백업)\d*" +
        @"|[\s_\-]*\d{4}[\-.]?\d{2}[\-.]?\d{2}" +                          // 20261203, 2026-12-03
        @"|[\s_\-]*\d{6}" +                                                // 261203
        @"|[\s_\-]+\d{1,3})$",                                             // _2, " 3"
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[] GenericStems =
    [
        "image", "img", "screenshot", "screen shot", "스크린샷", "화면 기록", "화면", "untitled", "무제", "document",
        "문서", "새 문서", "photo", "사진", "scan", "스캔", "file", "파일", "download", "readme", "index", "kakaotalk",
        "제목 없음", "제목없음", "새로운", "noname", "dsc", "dcim", "pxl", "mov", "video", "audio", "recording"
    ];

    /// <summary>The name without version marks, or null when what is left is too common to connect files.</summary>
    internal static string? VersionStem(string fileName)
    {
        string stem = SearchText.Key(Path.GetFileNameWithoutExtension(fileName)).Trim();
        for (string previous = ""; previous != stem;)
        {
            previous = stem;
            stem = VersionSuffix.Replace(stem, "").TrimEnd(' ', '_', '-', '.');
        }
        string compact = SearchText.Compact(stem);
        if (compact.Length < 3 || compact.All(character => char.IsDigit(character) || char.IsPunctuation(character)) ||
            GenericStems.Any(word => stem.StartsWith(word, StringComparison.Ordinal)))
            return null;
        return compact;
    }
}
