namespace ComfySearch.Core;

public sealed record FileEntry(string Path, DateTime ModifiedUtc, DateTime CreatedUtc, long Size);

public enum SearchItemKind { Application, Folder, Document, Other }

public sealed class IndexedFile
{
    public string Path => Entry.Path;
    public string Name { get; }
    public string Folder { get; }
    public string Extension { get; }
    public SearchItemKind Kind { get; }
    public FileEntry Entry { get; }
    public string IndexTitle { get; init; } = "";
    public string? ContentStatus { get; init; }
    public DateTime? Captured { get; init; }
    public int OpenCount { get; init; }

    internal string NameKey { get; }
    internal string NameCompact { get; }
    internal string? NameInitials { get; }
    internal string FolderKey { get; }

    public IndexedFile(FileEntry entry, SearchItemKind kind = SearchItemKind.Other)
    {
        Entry = entry;
        Kind = kind;
        Name = SearchText.Display(System.IO.Path.GetFileName(entry.Path));
        Folder = System.IO.Path.GetDirectoryName(entry.Path) ?? "";
        Extension = kind == SearchItemKind.Folder ? "" : SearchText.Key(System.IO.Path.GetExtension(Name));
        NameKey = Name.ToLowerInvariant();
        NameCompact = SearchText.Compact(NameKey);
        NameInitials = SearchText.Initials(NameCompact);
        FolderKey = SearchText.Key(Folder);
    }
}

public sealed class FileSnapshot
{
    private Dictionary<string, IndexedFile>? _byPath;
    private readonly object[] _bodyRevisions;

    public static FileSnapshot Empty { get; } = new(Array.Empty<IndexedFile>());
    public IReadOnlyList<IndexedFile> Files { get; }
    internal IndexedFile[][] Segments { get; }

    public FileSnapshot(IndexedFile[] files) : this(files, new object()) { }

    internal FileSnapshot(IndexedFile[] files, object bodyRevision)
    {
        Segments = files.Length == 0 ? [] : [files];
        _bodyRevisions = files.Length == 0 ? [] : [bodyRevision];
        Files = files;
    }

    private FileSnapshot(IndexedFile[][] segments, object[] bodyRevisions)
    {
        Segments = segments;
        _bodyRevisions = bodyRevisions;
        Files = new SegmentedFiles(segments);
    }

    public static FileSnapshot Combine(IEnumerable<FileSnapshot> distinctRoots)
    {
        var available = distinctRoots.Where(snapshot => snapshot.Files.Count > 0).ToArray();
        return available.Length switch
        {
            0 => Empty,
            1 => available[0],
            _ => new FileSnapshot(available.SelectMany(snapshot => snapshot.Segments).ToArray(),
                available.SelectMany(snapshot => snapshot._bodyRevisions).ToArray())
        };
    }

    public bool SharesBodyCandidatesWith(FileSnapshot previous) =>
        _bodyRevisions.AsSpan().SequenceEqual(previous._bodyRevisions);

    internal IndexedFile? Find(string path)
    {
        var byPath = LazyInitializer.EnsureInitialized(ref _byPath,
            () => Files.ToDictionary(file => file.Path, StringComparer.Ordinal));
        return byPath.GetValueOrDefault(path);
    }

    private sealed class SegmentedFiles(IndexedFile[][] segments) : IReadOnlyList<IndexedFile>
    {
        public int Count { get; } = segments.Sum(segment => segment.Length);

        public IndexedFile this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfNegative(index);
                foreach (var segment in segments)
                {
                    if (index < segment.Length)
                        return segment[index];
                    index -= segment.Length;
                }
                throw new ArgumentOutOfRangeException(nameof(index));
            }
        }

        public IEnumerator<IndexedFile> GetEnumerator() =>
            segments.SelectMany(segment => segment).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

[Flags]
public enum MatchSource
{
    None = 0, Name = 1, Folder = 2, Alias = 4, Body = 8, Near = 16, Link = 32, Synonym = 64, Semantic = 128, Title = 256
}

public readonly record struct SearchHit(IndexedFile File, int Score, MatchSource Source, string? Via = null)
{
    public bool IsRelated => (Source & (MatchSource.Synonym | MatchSource.Near | MatchSource.Link)) != 0;
}

public sealed record SearchResult(SearchHit[] Hits, int Total);

public static class FileSearch
{
    private sealed record Term(string Text, string Compact, bool Initials, bool NeedsMeetingContext);

    public static SearchResult Find(FileSnapshot snapshot, SearchQuestion question, SearchView view,
        int limit, CancellationToken cancellationToken, NoteIndex? notes = null, bool extended = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return FindCore(snapshot, question, view, limit, cancellationToken, notes, extended);
    }

    public static SearchResult FindAll(FileSnapshot snapshot, SearchQuestion question, SearchView view,
        CancellationToken cancellationToken, NoteIndex? notes = null, bool extended = false) =>
        FindCore(snapshot, question, view, null, cancellationToken, notes, extended);

    internal static SearchResult FindCatalog(IEnumerable<IndexedFile> files, SearchQuestion question, SearchView view,
        int? limit, CancellationToken ct, NoteIndex notes, Func<string, string, bool> bodyContains,
        Func<string, IndexedFile?> find, IReadOnlyList<string>? roots = null) =>
        FindCore(FileSnapshot.Empty, question, view, limit, ct, notes, true, bodyContains, files, find,
            roots == null ? null : new FolderContext(roots));

    private static SearchResult FindCore(FileSnapshot snapshot, SearchQuestion question, SearchView view,
        int? limit, CancellationToken cancellationToken, NoteIndex? notes, bool extended,
        Func<string, string, bool>? bodyContains = null, IEnumerable<IndexedFile>? stream = null,
        Func<string, IndexedFile?>? find = null, FolderContext? folders = null)
    {
        // Evaluate narrow, literal constraints before broader synonym groups.
        var terms = question.Terms.OrderBy(group => group.Length).ThenByDescending(group => group[0].Length)
            .Select(group => group.Select(text => new Term(text, SearchText.Compact(text), SearchText.IsInitials(text),
                SearchQuestion.NeedsMeetingContext(group[0], text))).ToArray()).ToArray();
        var order = new SearchOrder(view, question.UseCreated, stream != null);
        HashSet<string>? matched = extended && notes?.HasLinks == true && terms.Length > 0
            ? new(StringComparer.Ordinal) : null;
        // When keeping all matches, the heap is only needed to choose notes for link expansion.
        int queueLimit = limit ?? (matched == null ? 0 : 24);
        int groups = order.GroupsByKind && limit.HasValue ? Enum.GetValues<SearchItemKind>().Length : 1;
        var queues = Enumerable.Range(0, groups)
            .Select(_ => new PriorityQueue<SearchHit, SearchHit>(queueLimit, order.WorstFirst)).ToArray();
        List<SearchHit>? all = limit == null ? [] : null;
        var scopes = question.Folder;
        int total = 0;
        int examined = 0;
        foreach (IndexedFile file in stream ?? snapshot.Files)
        {
            if ((examined++ & 511) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            if (!InScope(file, question, scopes))
                continue;
            var note = terms.Length > 0 && extended ? notes?.Find(file) : null;
            if (!TryMatch(file, note, terms, extended, bodyContains, folders, out int score, out MatchSource source))
                continue;
            // Programs and folders are found by their own names; a match on a parent folder lists every
            // program below it, such as build output under Documents, ahead of the documents people want.
            if (order.GroupsByKind && terms.Length > 0 && file.Kind is SearchItemKind.Application or SearchItemKind.Folder &&
                (source & (MatchSource.Name | MatchSource.Near)) == 0)
                continue;
            matched?.Add(file.Path);
            Add(new SearchHit(file, score, source));
        }

        if (matched != null && notes != null)
        {
            // Bound link expansion to the strongest direct matches.
            var anchors = queues.SelectMany(queue => queue.UnorderedItems).Select(item => item.Element)
                .Where(hit => (hit.Source & MatchSource.Near) == 0)
                .OrderByDescending(hit => hit.Score).Take(12).ToArray();
            foreach (SearchHit anchor in anchors)
            {
                foreach (string relatedPath in notes.LinkedTo(anchor.File).Take(20))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var related = find != null ? find(relatedPath) : snapshot.Find(relatedPath);
                    if (related != null && InScope(related, question, scopes) && matched.Add(relatedPath))
                        Add(new SearchHit(related, 5, MatchSource.Link, anchor.File.Name));
                }
            }
        }

        if (all != null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The framework wraps exceptions from comparisons, including cancellation.
            int comparisons = 0;
            try
            {
                all.Sort((left, right) =>
                {
                    if ((++comparisons & 1023) == 0)
                        cancellationToken.ThrowIfCancellationRequested();
                    return order.Compare(left, right);
                });
            }
            catch (InvalidOperationException error) when (error.InnerException is OperationCanceledException &&
                cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new SearchResult(all.ToArray(), total);
        }

        var hits = new SearchHit[queues.Sum(queue => queue.Count)];
        int end = hits.Length;
        for (int group = queues.Length - 1; group >= 0; group--)
            while (queues[group].TryDequeue(out var hit, out _))
                hits[--end] = hit;
        return new SearchResult(hits, total);

        void Add(SearchHit hit)
        {
            total++;
            all?.Add(hit);
            if (queueLimit == 0)
                return;
            var queue = queues[groups == 1 ? 0 : (int)hit.File.Kind];
            if (queue.Count < queueLimit)
                queue.Enqueue(hit, hit);
            else if (order.Compare(hit, queue.Peek()) < 0)
                queue.DequeueEnqueue(hit, hit);
        }
    }

    /// <summary>
    /// Adds files found only by meaning after the keyword results. In the default order they come last in
    /// their kind, so a word match is never pushed down by a similar-meaning file.
    /// </summary>
    internal static SearchResult AddMeaning(SearchResult keywords, IReadOnlyList<SearchHit> meaning,
        SearchQuestion question, SearchView view)
    {
        if (meaning.Count == 0)
            return keywords;
        var hits = new SearchHit[keywords.Hits.Length + meaning.Count];
        keywords.Hits.CopyTo(hits, 0);
        for (int i = 0; i < meaning.Count; i++)
            hits[keywords.Hits.Length + i] = meaning[i];
        Array.Sort(hits, new SearchOrder(view, question.UseCreated, catalog: true));
        return new SearchResult(hits, keywords.Total + meaning.Count);
    }

    public static SearchResult Reorder(SearchResult result, SearchQuestion question, SearchView view)
    {
        var hits = (SearchHit[])result.Hits.Clone();
        Array.Sort(hits, new SearchOrder(view, question.UseCreated));
        return result with { Hits = hits };
    }

    internal static bool InScope(IndexedFile file, SearchQuestion question, string? folder)
    {
        if (question.FromUtc.HasValue)
        {
            DateTime stamp = question.UseCreated ? file.Entry.CreatedUtc : file.Entry.ModifiedUtc;
            if (stamp < question.FromUtc.Value || stamp >= question.BeforeUtc!.Value)
                return false;
        }
        if (question.Extensions.Length > 0 && Array.IndexOf(question.Extensions, file.Extension) < 0)
            return false;
        if (!string.IsNullOrEmpty(folder) && !file.FolderKey.Contains(folder, StringComparison.Ordinal))
            return false;
        foreach (string exclude in question.Excluded)
        {
            if (file.NameKey.Contains(exclude, StringComparison.Ordinal) ||
                file.FolderKey.Contains(exclude, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static bool TryMatch(IndexedFile file, NoteDocument? note, Term[][] groups, bool extended,
        Func<string, string, bool>? bodyContains, FolderContext? folders,
        out int score, out MatchSource source)
    {
        score = 0;
        source = MatchSource.None;
        foreach (Term[] group in groups)
        {
            int best = 0;
            MatchSource bestSource = MatchSource.None;
            for (int i = 0; i < group.Length; i++)
            {
                Term term = group[i];
                MatchSource current;
                int value;
                if (Contains(file.NameKey, term.Text) ||
                    ((!ReferenceEquals(file.NameKey, file.NameCompact) || term.Text != term.Compact) &&
                     Contains(file.NameCompact, term.Compact)) ||
                    (term.Initials && file.NameInitials != null && Contains(file.NameInitials, term.Text)))
                {
                    value = bodyContains != null
                        ? Math.Max(Quality(file.NameKey, term), Quality(Path.GetFileNameWithoutExtension(file.NameKey), term))
                        : file.NameKey.StartsWith(term.Text, StringComparison.Ordinal) ? 100 : 88;
                    current = MatchSource.Name;
                }
                else if (bodyContains != null && SearchText.Matches(file.IndexTitle, term.Text, term.Compact, term.Initials))
                {
                    value = Quality(file.IndexTitle, term);
                    current = MatchSource.Title;
                }
                else if (note?.HasAlias(term.Text) == true)
                {
                    value = 80;
                    current = MatchSource.Alias;
                }
                else if (FolderMatch(file, term, bodyContains, folders) is > 0 and var folderValue)
                {
                    value = folderValue;
                    current = MatchSource.Folder;
                }
                else if (bodyContains?.Invoke(file.Path, term.Text) ?? (note != null && Contains(note.Text, term.Text)))
                {
                    value = 46;
                    current = MatchSource.Body;
                }
                else
                    continue;

                if (term.NeedsMeetingContext && !HasMeetingContext(file, note) &&
                    !(bodyContains != null && (bodyContains(file.Path, "회의") ||
                        bodyContains(file.Path, "미팅") || bodyContains(file.Path, "meeting"))))
                    continue;

                if (i > 0)
                {
                    value -= 12;
                    current |= MatchSource.Synonym;
                }
                if (value > best)
                {
                    best = value;
                    bestSource = current;
                }
                if (i == 0 && (current & MatchSource.Name) != 0)
                    break;
            }
            if (best == 0 && extended)
            {
                Term first = group[0];
                if (first.Text.Length is >= 3 and <= 36 && !first.Initials &&
                    SearchText.NearWord(file.NameKey, first.Compact))
                {
                    best = 20;
                    bestSource = MatchSource.Near;
                }
            }
            if (best == 0)
                return false;
            score += best;
            source |= bestSource;
        }
        return true;
    }

    private static int FolderMatch(IndexedFile file, Term term, Func<string, string, bool>? bodyContains,
        FolderContext? folders)
    {
        if (folders != null)
            return folders.Value(file, term.Text, term.Compact, term.Initials);
        if (Contains(file.FolderKey, term.Text) ||
            bodyContains != null && SearchText.Matches(file.FolderKey, term.Text, term.Compact, term.Initials))
            return bodyContains != null ? Quality(file.FolderKey, term) : 62;
        return 0;
    }

    private static int Quality(string value, Term term)
    {
        if (value == term.Text || SearchText.Compact(value) == term.Compact) return 140;
        if (value.StartsWith(term.Text, StringComparison.Ordinal)) return 130;
        if (value.Contains(term.Text, StringComparison.Ordinal) || SearchText.Compact(value).Contains(term.Compact, StringComparison.Ordinal))
            return 120;
        return 110;
    }

    private static bool Contains(string text, string term) =>
        term.Length != 0 && text.Contains(term, StringComparison.Ordinal);

    private static bool HasMeetingContext(IndexedFile file, NoteDocument? note) =>
        MentionsMeeting(file.NameKey) || MentionsMeeting(file.FolderKey) ||
        (note != null && (MentionsMeeting(note.Text) || note.Aliases.Any(MentionsMeeting)));

    private static bool MentionsMeeting(string text) =>
        Contains(text, "회의") || Contains(text, "미팅") || Contains(text, "meeting");

    private sealed class SearchOrder(SearchView view, bool useCreated, bool catalog = false) : IComparer<SearchHit>
    {
        private readonly bool _prioritizeKeywords = view.Groups.Length == 0 && view.Sort.Length == 0;
        public bool GroupsByKind => _prioritizeKeywords && catalog;
        public IComparer<SearchHit> WorstFirst => Comparer<SearchHit>.Create((x, y) => Compare(y, x));

        public int Compare(SearchHit x, SearchHit y)
        {
            if (_prioritizeKeywords && catalog)
            {
                // Files found only by meaning are listed together after every word match, as their own group.
                bool xMeaning = x.Source == MatchSource.Semantic, yMeaning = y.Source == MatchSource.Semantic;
                if (xMeaning != yMeaning)
                    return xMeaning ? 1 : -1;
                if (GroupsByKind)
                {
                    int kind = x.File.Kind.CompareTo(y.File.Kind);
                    if (kind != 0) return kind;
                }
                int tier = Rank(x.Source).CompareTo(Rank(y.Source));
                if (tier != 0) return tier;
            }
            else if (_prioritizeKeywords && x.IsRelated != y.IsRelated)
                return x.IsRelated ? 1 : -1;
            foreach (FileField group in view.Groups)
            {
                int grouped = CompareGroup(group, x.File, y.File);
                if (grouped != 0)
                    return group is FileField.Modified or FileField.Created ? -grouped : grouped;
            }
            foreach (SortRule sort in view.Sort)
            {
                int value = CompareField(sort.Field, x.File, y.File);
                if (value != 0)
                    return sort.Descending ? -value : value;
            }
            int score = y.Score.CompareTo(x.Score);
            if (score != 0)
                return score;
            int recent = CompareField(useCreated ? FileField.Created : FileField.Modified, y.File, x.File);
            if (catalog && x.File.OpenCount != y.File.OpenCount)
                return y.File.OpenCount.CompareTo(x.File.OpenCount);
            return recent != 0 ? recent : StringComparer.Ordinal.Compare(x.File.Path, y.File.Path);
        }

        private static int Rank(MatchSource source)
        {
            if ((source & MatchSource.Name) != 0) return 0;
            if ((source & (MatchSource.Title | MatchSource.Alias)) != 0) return 1;
            if ((source & MatchSource.Folder) != 0) return 2;
            if ((source & MatchSource.Body) != 0) return 3;
            return source == MatchSource.Semantic ? 5 : 4;
        }

        private static int CompareGroup(FileField field, IndexedFile x, IndexedFile y) => field switch
        {
            FileField.Modified => Month(x.Entry.ModifiedUtc).CompareTo(Month(y.Entry.ModifiedUtc)),
            FileField.Created => Month(x.Entry.CreatedUtc).CompareTo(Month(y.Entry.CreatedUtc)),
            _ => CompareField(field, x, y)
        };

        private static int Month(DateTime utc)
        {
            DateTime local = utc.ToLocalTime();
            return local.Year * 12 + local.Month;
        }

        private static int CompareField(FileField field, IndexedFile x, IndexedFile y) => field switch
        {
            FileField.Name => StringComparer.Ordinal.Compare(x.NameKey, y.NameKey),
            FileField.Folder => StringComparer.Ordinal.Compare(x.FolderKey, y.FolderKey),
            FileField.Type => StringComparer.Ordinal.Compare(x.Extension, y.Extension),
            FileField.Size => x.Entry.Size.CompareTo(y.Entry.Size),
            FileField.Created => x.Entry.CreatedUtc.CompareTo(y.Entry.CreatedUtc),
            _ => x.Entry.ModifiedUtc.CompareTo(y.Entry.ModifiedUtc)
        };
    }

    /// <summary>
    /// Treats the folders above a file as its topics. The folder a file sits in counts most, each
    /// level up a little less, generic names like Downloads or New Folder little, and the path above the
    /// search folders (such as /Users/name) not at all.
    /// </summary>
    internal sealed class FolderContext(IReadOnlyList<string> roots)
    {
        private static readonly HashSet<string> Generic = new(StringComparer.Ordinal)
        {
            "documents", "downloads", "desktop", "문서", "다운로드", "데스크탑", "바탕화면", "바탕 화면", "onedrive", "new folder",
            "새 폴더", "untitled folder", "무제 폴더", "자료", "기타", "temp", "tmp", "misc", "files", "파일",
            "data", "backup", "백업", "old", "archive", "users", "library", "icloud drive", "mobile documents"
        };

        private readonly Dictionary<string, string[]> _segments = new(StringComparer.Ordinal);

        /// <summary>Folder names from the file's own folder up to its search folder, nearest first.</summary>
        public string[] Segments(IndexedFile file)
        {
            if (_segments.TryGetValue(file.Folder, out var cached))
                return cached;
            string? root = null;
            foreach (string candidate in roots)
                if ((root == null || candidate.Length < root.Length) && SearchFolders.Contains(candidate, file.Path))
                    root = candidate;
            string[] segments = [];
            if (root != null)
            {
                string start = System.IO.Path.GetDirectoryName(System.IO.Path.TrimEndingDirectorySeparator(root)) ?? "";
                string relative = file.Folder.Length > start.Length ? file.Folder[start.Length..] : "";
                segments = relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
                    .Select(SearchText.Key).Reverse().ToArray();
            }
            _segments[file.Folder] = segments;
            return segments;
        }

        public int Value(IndexedFile file, string term, string compact, bool initials)
        {
            string[] segments = Segments(file);
            for (int depth = 0; depth < segments.Length; depth++)
            {
                string segment = segments[depth];
                string segmentCompact = SearchText.Compact(segment);
                int value = segment == term || segmentCompact == compact ? 118
                    : segment.StartsWith(term, StringComparison.Ordinal) ? 112
                    : segment.Contains(term, StringComparison.Ordinal) ||
                      compact.Length > 0 && segmentCompact.Contains(compact, StringComparison.Ordinal) ? 106
                    : initials && SearchText.Initials(segmentCompact)?.Contains(term, StringComparison.Ordinal) == true ? 100
                    : 0;
                if (value == 0)
                    continue;
                value -= Math.Min(depth, 6) * 6;
                if (Generic.Contains(segment))
                    value -= 25;
                return Math.Max(value, 60);
            }
            // A term that spans folders, such as "client/2026".
            return term.Contains('/') && file.FolderKey.Contains(term, StringComparison.Ordinal) ? 80 : 0;
        }
    }
}
