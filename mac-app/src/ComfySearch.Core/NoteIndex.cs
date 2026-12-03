using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml;

namespace ComfySearch.Core;

internal sealed record NoteDocument(FileEntry Entry, string Text, string[] Aliases, string[] Links, string? Summary = null)
{
    public bool HasAlias(string term) =>
        Aliases.Any(alias => alias.Contains(term, StringComparison.Ordinal));
}

public readonly record struct BodyCoverage(int TotalFiles, int SupportedFiles, int ExaminedFiles, int IndexedFiles,
    int DisabledFormatFiles = 0)
{
    public int EligibleFiles => SupportedFiles - DisabledFormatFiles;
    public int UnsupportedFiles => TotalFiles - SupportedFiles;
    public int UnreadableOrEmpty => ExaminedFiles - IndexedFiles;
    public int SkippedAtLimit => EligibleFiles - ExaminedFiles;
}

public sealed partial class NoteIndex
{
    private const int MaxTotalChars = 16 * 1024 * 1024;
    public const int MaxDocuments = 20_000;
    private static readonly Regex WikiLink = new(
        @"\[\[([^\]\r\n]+)\]\]", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex MarkdownTags = new(
        @"(?<![\p{L}\p{N}_])#([\p{L}\p{N}_][\p{L}\p{N}_/-]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly Dictionary<string, NoteDocument> _docs;
    private readonly Dictionary<string, string[]> _links;
    private readonly IReadOnlyList<string>? _roots;

    public static NoteIndex Empty { get; } = new(new(StringComparer.Ordinal), new(StringComparer.Ordinal), roots: []);
    public int Count => _docs.Count;
    public bool HasLinks => _links.Count != 0;
    public BodyCoverage Coverage { get; }

    public NoteIndex WithFileCount(int totalFiles) => Coverage.TotalFiles == totalFiles ? this :
        new NoteIndex(_docs, _links, Coverage with { TotalFiles = totalFiles }, _roots);

    private NoteIndex(Dictionary<string, NoteDocument> docs, Dictionary<string, string[]> links,
        BodyCoverage coverage = default, IReadOnlyList<string>? roots = null)
    {
        _docs = docs;
        _links = links;
        _roots = roots;
        Coverage = coverage;
    }

    internal NoteDocument? Find(IndexedFile file) =>
        _docs.TryGetValue(file.Path, out var document) && document.Entry == file.Entry ? document : null;

    internal IEnumerable<string> LinkedTo(IndexedFile file) =>
        Find(file) != null && _links.TryGetValue(file.Path, out var paths) ? paths : [];

    public NoteIndex Prune(FileNameExclusions exclusions, CancellationToken ct, BodyFileFormats formats = BodyFileFormats.All)
    {
        if (_docs.Count == 0 || (!exclusions.HasRules && formats == BodyFileFormats.All))
            return this;
        var documents = new Dictionary<string, NoteDocument>(_docs.Count, StringComparer.Ordinal);
        foreach (var (path, document) in _docs)
        {
            ct.ThrowIfCancellationRequested();
            if (formats.Includes(Path.GetExtension(path).ToLowerInvariant()) && !exclusions.Matches(Path.GetFileName(path)))
                documents.Add(path, document);
        }
        if (documents.Count == _docs.Count)
            return this;
        var links = _links.Where(link => documents.ContainsKey(link.Key)).ToDictionary(link => link.Key,
            link => link.Value.Where(documents.ContainsKey).ToArray(), StringComparer.Ordinal);
        return new NoteIndex(documents, links, roots: _roots);
    }

    public static NoteIndex Update(FileSnapshot snapshot, NoteIndex previous, CancellationToken ct,
        IReadOnlyList<string>? roots = null, Action<BodyCoverage>? report = null,
        BodyFileFormats formats = BodyFileFormats.All)
    {
        roots ??= [];
        var documents = new Dictionary<string, NoteDocument>(StringComparer.Ordinal);
        var candidates = new List<IndexedFile>();
        int supported = 0;
        int scanned = 0;
        foreach (IndexedFile file in snapshot.Files)
        {
            if ((scanned++ & 511) == 0)
                ct.ThrowIfCancellationRequested();
            BodyFileFormats format = BodyFormatSelection.ForExtension(file.Extension);
            if (format == BodyFileFormats.None)
                continue;
            supported++;
            if ((format & formats) != 0)
                candidates.Add(file);
        }
        var bytes = candidates.Count == 0 ? [] : new byte[PlainDocument.MaxFileBytes];
        int characters = 0;
        bool readNewDocument = false;
        int examined = 0;
        BodyCoverage CurrentCoverage() => new(snapshot.Files.Count, supported, examined, documents.Count,
            supported - candidates.Count);
        report?.Invoke(CurrentCoverage());
        long lastReport = Stopwatch.GetTimestamp();

        // Preserve time and memory for the file-name search by bounding the text cache.
        foreach (IndexedFile file in candidates
                     .OrderByDescending(file => file.Extension is ".md" or ".markdown")
                     .ThenByDescending(file => file.Entry.ModifiedUtc))
        {
            ct.ThrowIfCancellationRequested();
            if (documents.Count >= MaxDocuments || characters >= MaxTotalChars)
                break;

            NoteDocument? document = previous.Find(file);
            if (document == null)
            {
                document = Read(file, bytes, ct);
                readNewDocument |= document != null;
            }
            if (document != null)
            {
                if (document.Text.Length > MaxTotalChars - characters)
                    break;
                characters += document.Text.Length;
                documents[file.Path] = document;
            }
            examined++;
            if (report != null && (examined & 31) == 0 && Stopwatch.GetElapsedTime(lastReport).TotalMilliseconds >= 180)
            {
                report(CurrentCoverage());
                lastReport = Stopwatch.GetTimestamp();
            }
        }

        BodyCoverage coverage = CurrentCoverage();
        bool sameDocuments = !readNewDocument && documents.Count == previous.Count;
        if (sameDocuments && previous._roots != null && roots.SequenceEqual(previous._roots, SearchFolders.PathComparer))
            return coverage == previous.Coverage ? previous : new NoteIndex(previous._docs, previous._links, coverage, roots);
        if (sameDocuments)
            documents = previous._docs;

        return new NoteIndex(documents, BuildLinks(documents, roots, ct), coverage, roots);
    }

    internal static NoteIndex FromCatalog(IEnumerable<NoteDocument> source, IReadOnlyList<string> roots,
        CancellationToken ct)
    {
        var documents = source.ToDictionary(document => document.Entry.Path, StringComparer.Ordinal);
        return new NoteIndex(documents, BuildLinks(documents, roots, ct), roots: roots);
    }

    private static Dictionary<string, string[]> BuildLinks(Dictionary<string, NoteDocument> documents,
        IReadOnlyList<string> roots, CancellationToken ct)
    {
        var names = new Dictionary<(string Root, string Name), List<string>>();
        var scopeByPath = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (NoteDocument document in documents.Values)
        {
            string path = document.Entry.Path;
            if (!IsMarkdown(path))
                continue;
            string scope = SearchFolders.Nearest(path, roots) ?? "";
            scopeByPath.Add(path, scope);
            AddName(scope, SearchText.Key(Path.GetFileNameWithoutExtension(path)), path);
            foreach (string alias in document.Aliases)
                AddName(scope, alias, path);
        }

        var links = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (NoteDocument document in documents.Values)
        {
            ct.ThrowIfCancellationRequested();
            foreach (string link in document.Links)
            {
                string basename = link[(link.LastIndexOf('/') + 1)..];
                string source = document.Entry.Path;
                if (!names.TryGetValue((scopeByPath[source], basename), out var paths))
                    continue;
                string? target = Resolve(source, link, paths);
                if (target == null || target == source)
                    continue;
                AddLink(source, target);
                AddLink(target, source);
            }
        }

        return links.ToDictionary(pair => pair.Key,
            pair => pair.Value.Order(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);

        void AddName(string root, string name, string path)
        {
            if (!names.TryGetValue((root, name), out var matching))
                names[(root, name)] = matching = [];
            if (!matching.Contains(path))
                matching.Add(path);
        }

        void AddLink(string path, string target)
        {
            if (!links.TryGetValue(path, out var related))
                links[path] = related = new(StringComparer.Ordinal);
            related.Add(target);
        }
    }

    private static string? Resolve(string source, string link, List<string> paths)
    {
        if (link.Contains('/'))
        {
            string suffix = "/" + link;
            return SingleMatch(paths, path =>
                SearchText.Key(Path.ChangeExtension(path, null)!.Replace('\\', '/')).EndsWith(suffix, StringComparison.Ordinal));
        }
        if (paths.Count == 1)
            return paths[0];
        string? folder = Path.GetDirectoryName(source);
        return SingleMatch(paths, path => Path.GetDirectoryName(path) == folder);
    }

    private static string? SingleMatch(IEnumerable<string> paths, Func<string, bool> matches)
    {
        string? result = null;
        foreach (string path in paths)
        {
            if (!matches(path))
                continue;
            if (result != null)
                return null;
            result = path;
        }
        return result;
    }

    private static NoteDocument? Read(IndexedFile file, byte[] bytes, CancellationToken ct)
    {
        try
        {
            string text = DocumentText.Read(file, bytes, ct);
            if (string.IsNullOrWhiteSpace(text))
                return null;
            return CreateDocument(file.Entry, text, DocumentText.Limit(SearchText.Key(text)));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or XmlException)
        {
            return null;
        }
    }

    private static NoteDocument CreateDocument(FileEntry entry, string source, string normalized)
    {
        bool markdown = IsMarkdown(entry.Path);
        string summary = DocumentPreview.Summarize(SearchText.Display(source), markdown);
        if (!markdown)
            return new NoteDocument(entry, normalized, [], [], summary);
        return new NoteDocument(entry, normalized, ReadProperties(source), ReadLinks(source, 256).ToArray(), summary);
    }

    internal static IEnumerable<string> ReadLinks(string source, int limit = int.MaxValue) =>
        WikiLink.Matches(source).Take(limit).Select(match =>
        {
            string value = SearchText.Key(match.Groups[1].Value.Split('#', '|')[0].Trim()).Replace('\\', '/');
            return value.EndsWith(".md", StringComparison.Ordinal) ? value[..^3] : value;
        }).Where(value => value.Length > 0).Distinct(StringComparer.Ordinal);

    private static bool IsMarkdown(string path) =>
        Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(path).Equals(".markdown", StringComparison.OrdinalIgnoreCase);

    internal static string[] ReadProperties(string text)
    {
        var properties = new HashSet<string>(StringComparer.Ordinal);
        using var lines = new StringReader(text);
        if (lines.ReadLine()?.Trim() == "---")
        {
            bool readingList = false;
            for (int i = 0; i < 128 && lines.ReadLine() is { } line; i++)
            {
                string trimmed = line.Trim();
                if (trimmed is "---" or "...")
                    break;
                if (readingList && trimmed.StartsWith("- ", StringComparison.Ordinal))
                {
                    Add(trimmed[2..]);
                    continue;
                }
                readingList = false;
                int colon = trimmed.IndexOf(':');
                if (colon <= 0 || trimmed[..colon].Trim() is not ("aliases" or "alias" or "tags"))
                    continue;
                string value = trimmed[(colon + 1)..].Trim();
                if (value.Length == 0)
                    readingList = true;
                else if (value.StartsWith('[') && value.EndsWith(']'))
                    foreach (string item in value[1..^1].Split(','))
                        Add(item);
                else
                    Add(value);
            }
        }
        foreach (Match match in MarkdownTags.Matches(text).Take(128))
            Add(match.Groups[1].Value);
        return [.. properties];

        void Add(string value)
        {
            value = SearchText.Key(value.Trim().Trim('\'', '"').TrimStart('#'));
            if (value.Length is > 0 and <= 160)
                properties.Add(value);
        }
    }
}
