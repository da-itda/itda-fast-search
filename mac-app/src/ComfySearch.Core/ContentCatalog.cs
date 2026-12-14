using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using Microsoft.Data.Sqlite;

namespace ComfySearch.Core;

public sealed record CatalogScope(string[] Roots, string[] Extensions, string? Retry = null,
    string[]? ExcludeRoots = null, CatalogOptions? Options = null)
{
    public string[] Exclusions => ExcludeRoots ?? [];
    public CatalogOptions Policy => Options ?? new CatalogOptions();

    public CatalogScope Normalize()
    {
        string[] roots = SearchFolders.Normalize(Roots).Order(StringComparer.Ordinal).ToArray();
        string[] extensions = CatalogOptions.NormalizeExtensions(Extensions)
            .Where(CatalogOptions.IsPreviewFormat).ToArray();
        if (roots.Length == 0)
            throw new ArgumentException("폴더를 하나 이상 선택하세요.");
        string[] exclusions = SearchFolders.IndexRoots(SearchFolders.Normalize(Exclusions))
            .Where(folder => roots.Any(root => !SearchFolders.PathComparer.Equals(root, folder) &&
                SearchFolders.Contains(root, folder))).Order(StringComparer.Ordinal).ToArray();
        return new CatalogScope(roots, extensions, Retry, exclusions, Policy.Normalize());
    }

    public string Key => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new { Roots, Extensions, Exclusions, Policy = Policy with { Pause = false } })));
}

public sealed record CatalogEstimate(long Files, CatalogIssue[] Excluded, CatalogIssue[] Issues);

public sealed record CatalogIssue(string Path, string Reason, bool Folder, string Kind = "problem");
public sealed record CatalogStatus(string Phase, long Total, long Indexed, long Pending, long Failed, long FoldersFailed,
    string Revision, string? Error = null, CatalogIssue[]? Issues = null, string? Current = null, long Cloud = 0, long Empty = 0, long MetadataOnly = 0, long Excluded = 0, long Limited = 0,
    long Embedded = 0, long Embeddable = 0, string? EmbedProblem = null)
{
    public static CatalogStatus Waiting { get; } = new("waiting", 0, 0, 0, 0, 0, "");
}

public sealed record SpotlightDocument(string Path, string Name, string Title, string[] Aliases, string Preview,
    long ModifiedUnixSeconds);
public sealed record SpotlightPage(string Generation, long? Next, SpotlightDocument[] Documents);

public sealed partial class ContentCatalog(string path)
{
    private const int BatchSize = 128;
    private const int Pending = 0, Indexed = 1, Failed = 2, Cloud = 3, Empty = 4, MetadataOnly = 5, Limited = 6;
    private const string UnavailableFolder = "unavailable";
    private sealed record CatalogFile(FileEntry Entry, string Extension, int Mode, bool OnlineOnly, SearchItemKind Kind);
    private sealed record CatalogDirectory(string Path, FileAttributes? Attributes = null,
        FileEntry? Entry = null, bool ApplicationsOnly = false);
    private static readonly HashSet<string> Documents = new([
        ".pdf", ".doc", ".docx", ".rtf", ".odt", ".pages", ".hwp", ".hwpx",
        ".ppt", ".pptx", ".key", ".odp", ".xls", ".xlsx", ".xlsm", ".numbers",
        ".ods", ".csv", ".tsv", ".md", ".markdown", ".txt", ".org", ".rst"
    ], StringComparer.Ordinal);
    private const string CloudReason = "로컬로 다운로드되지 않은 파일입니다.";
    private const string EmptyReason = "색인할 본문이 비어 있습니다.";
    private readonly string _path = Path.GetFullPath(path);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static CatalogScope ReadScope(string config) =>
        (JsonSerializer.Deserialize<CatalogScope>(File.ReadAllText(config), Json)
            ?? throw new ArgumentException("색인 범위를 읽을 수 없습니다.")).Normalize();

    public bool AdoptLegacyCatalog(string legacyDatabase)
    {
        string destination = Path.GetDirectoryName(_path)!;
        string targetScope = Path.Combine(destination, "scope.json");
        string sourceScope = Path.Combine(Path.GetDirectoryName(legacyDatabase)!, "scope.json");
        if (SearchFolders.PathComparer.Equals(sourceScope, targetScope) || File.Exists(targetScope) ||
            !File.Exists(sourceScope)) return true;
        Directory.CreateDirectory(destination);
        string temporary = Path.Combine(destination, Guid.NewGuid().ToString("N"));
        try
        {
            using var newLease = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var oldLease = new FileStream(legacyDatabase + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (File.Exists(targetScope)) return true;
            byte[] settings = File.ReadAllBytes(sourceScope);
            _ = (JsonSerializer.Deserialize<CatalogScope>(settings, Json) ??
                throw new InvalidDataException("The previous search scope could not be read.")).Normalize();
            using var previous = new ContentCatalog(legacyDatabase).Open(writer: false);
            if (previous != null)
            {
                using (var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temporary }.ToString()))
                {
                    copy.Open();
                    previous.BackupDatabase(copy);
                }
                File.Move(temporary, _path, overwrite: true);
            }
            if (!settings.AsSpan().SequenceEqual(File.ReadAllBytes(sourceScope))) return false;
            File.WriteAllBytes(temporary, settings);
            if (OperatingSystem.IsMacOS())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, targetScope);
            return true;
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 11 or 32 or 33 or 35)
        {
            return false;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public bool Run(string config, CancellationToken ct)
    {
        string directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        FileStream lease;
        try
        {
            lease = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 33 or 35)
        {
            return false;
        }

        using (lease)
        using (var db = Open(writer: true)!)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var scope = ReadScope(config);
                try
                {
                    if (!Build(db, scope, () => SameRequest(ReadScope(config), scope), ct))
                        continue;
                    return true;
                }
                catch (SqliteException error) when (error.SqliteErrorCode == 13)
                {
                    const string message = "색인 저장 공간이 부족합니다. 공간을 확보한 뒤 다시 시도하세요.";
                    try { Set(db, "error", message); }
                    catch (SqliteException) { throw new IOException(message, error); }
                    return true;
                }
                catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException)
                {
                    Set(db, "error", error.Message);
                    return true;
                }
            }
        }
    }

    private static bool SameRequest(CatalogScope left, CatalogScope right) =>
        left.Retry == right.Retry && left.Key == right.Key && left.Policy.Pause == right.Policy.Pause;

    public CatalogEstimate Estimate(CatalogScope scope, CancellationToken ct)
    {
        scope = scope.Normalize();
        var issues = new List<CatalogIssue>();
        long count = 0;
        foreach (var item in DiscoverScope(scope, issues, ct))
            if (item.Kind != SearchItemKind.Folder && scope.Roots.Any(root =>
                !SearchFolders.PathComparer.Equals(root, item.Entry.Path) &&
                SearchFolders.Contains(root, item.Entry.Path)))
                count++;
        return new CatalogEstimate(count, issues.Where(issue => issue.Kind == "excluded").ToArray(),
            issues.Where(issue => issue.Kind != "excluded").ToArray());
    }

    public void Run(CatalogScope scope, CancellationToken ct)
    {
        scope = scope.Normalize();
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        using var owner = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var db = Open(writer: true)!;
        Build(db, scope, () => true, ct);
    }

    private bool Build(SqliteConnection db, CatalogScope scope, Func<bool> stillSelected, CancellationToken ct)
    {
        string generation = Guid.NewGuid().ToString("N");
        using (var tx = db.BeginTransaction())
        {
            if (Get(db, "scope", tx) != scope.Key)
                Set(db, "new_scope", "1", tx);
            Set(db, "scope", scope.Key, tx);
            Set(db, "phase", "discovering", tx);
            Set(db, "error", "", tx);
            Set(db, "scan", generation, tx);
            Set(db, "current", "", tx);
            Execute(db, "DELETE FROM folder_issues", tx);
            tx.Commit();
        }

        var batch = new List<CatalogFile>(BatchSize);
        var issues = new List<CatalogIssue>();
        foreach (var entry in DiscoverScope(scope, issues, ct, () => Stage(db, batch, issues, generation, scope.Policy)))
        {
            batch.Add(entry);
            if (batch.Count >= BatchSize)
            {
                Stage(db, batch, issues, generation, scope.Policy);
                if (!stillSelected())
                    return false;
            }
        }
        Stage(db, batch, issues, generation, scope.Policy);
        if (!stillSelected())
            return false;

        using (var tx = db.BeginTransaction())
        {
            // The generation is complete. The same transaction removes stale text and switches to indexing.
            // Keep the last known rows for temporarily unreadable folders when the scope has not changed.
            // Their previous generation prevents exporting their cached text to Spotlight.
            bool unreadable = OperatingSystem.IsMacOS() && Get(db, "new_scope", tx) != "1" &&
                Scalar(db, "SELECT 1 FROM folder_issues WHERE kind = 'unavailable' LIMIT 1", tx) != null;
            string preserve = unreadable ? """
                 AND NOT EXISTS (
                    SELECT 1 FROM folder_issues
                    WHERE kind = 'unavailable' AND files.state <> 0
                    AND substr(files.path, 1, length(folder_issues.path) + 1) = folder_issues.path || '/'
                 )
                """ : "";
            Execute(db, "DELETE FROM files WHERE seen <> $scan" + preserve, tx, ("$scan", generation));
            if (scope.Retry is { } retry && retry != Get(db, "retry", tx))
            {
                Execute(db, "UPDATE files SET state = 0, reason = NULL WHERE state = 2", tx);
                Set(db, "retry", retry, tx);
            }
            Set(db, "new_scope", "", tx);
            Set(db, "phase", scope.Policy.Pause ? "paused" : "indexing", tx);
            tx.Commit();
        }

        if (scope.Policy.Pause) return true;
        while (true)
        {
            if (!stillSelected())
                return false;
            using var command = Command(db, """
                SELECT id, path, modified, created, bytes, extension, mode
                FROM files WHERE seen = $scan AND state = 0 ORDER BY bytes, id LIMIT $batch
                """, null, ("$scan", generation), ("$batch", BatchSize));
            var files = new List<(long Id, FileEntry Entry, string Extension, int Mode)>(BatchSize);
            using (var rows = command.ExecuteReader())
                while (rows.Read())
                    files.Add((rows.GetInt64(0), ReadFile(rows, 1), rows.GetString(5), rows.GetInt32(6)));
            if (files.Count == 0)
                break;
            foreach (var (id, entry, extension, mode) in files)
            {
                ct.ThrowIfCancellationRequested();
                bool large = entry.Size >= 8 * 1024 * 1024;
                if (large)
                    Set(db, "current", entry.Path);
                try { Index(db, id, entry, extension, mode, scope.Policy, ct, CheckScope); }
                catch (ScopeChangedException) { return false; }
                if (large)
                    Set(db, "current", "");
            }
        }

        Set(db, "phase", "ready");
        return true;

        void CheckScope()
        {
            if (!stillSelected())
                throw new ScopeChangedException();
        }
    }

    private sealed class ScopeChangedException : OperationCanceledException;

    private IEnumerable<CatalogFile> DiscoverScope(CatalogScope scope, List<CatalogIssue> issues,
        CancellationToken ct, Action? flushIssues = null)
    {
        var generated = new GeneratedFolderPolicy(scope.Policy.SkipGenerated,
            scope.Roots.Concat(scope.Policy.RestoredRoots ?? []));
        var exclusions = new FileNameExclusions(scope.Policy.NameExclusions ?? []);
        var selectedDirectories = scope.Roots.Concat(scope.Policy.RestoredRoots ?? [])
            .Where(folder => scope.Roots.Any(root => SearchFolders.Contains(root, folder)))
            .Distinct(SearchFolders.PathComparer).Select(folder => new CatalogDirectory(folder));
        var appDirectories = ApplicationFolders()
            .Where(Directory.Exists).Select(folder => new CatalogDirectory(folder, ApplicationsOnly: true));
        var directories = new Stack<CatalogDirectory>(selectedDirectories.Concat(appDirectories).Reverse());
        var seenFolders = new HashSet<string>(SearchFolders.PathComparer);
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        string ownDirectory = Path.GetDirectoryName(_path)!;
        while (directories.TryPop(out var next))
        {
            ct.ThrowIfCancellationRequested();
            string folder = next.Path;
            if (scope.Exclusions.Any(excluded => SearchFolders.Contains(excluded, folder)) ||
                SearchFolders.PathComparer.Equals(folder, ownDirectory))
                continue;
            if (!seenFolders.Add(folder))
                continue;

            IEnumerator<(string Path, bool Directory, FileAttributes Attributes, DateTime Modified,
                DateTime Created, long Size)>? reader = null;
            CatalogFile? directoryEntry = null;
            try
            {
                var attributes = next.Attributes ?? File.GetAttributes(folder);
                bool onlineOnly = FileAvailability.IsOnlineOnly(folder, attributes);
                if (!onlineOnly && generated.Excludes(folder))
                {
                    AddIssue(new(folder, "설치·개발용 폴더 자동 제외", true, "excluded"));
                    continue;
                }
                string extension = Path.GetExtension(folder).ToLowerInvariant();
                bool app = OperatingSystem.IsMacOS() && extension == ".app";
                if ((app || !next.ApplicationsOnly) && Path.GetFileName(folder).Length != 0)
                {
                    var info = new DirectoryInfo(folder);
                    var entry = next.Entry ?? new FileEntry(folder, info.LastWriteTimeUtc, info.CreationTimeUtc, 0);
                    directoryEntry = new CatalogFile(entry, app ? extension : "", 0, onlineOnly,
                        app ? SearchItemKind.Application : SearchItemKind.Folder);
                }
                if (!app)
                {
                    if (onlineOnly)
                        AddIssue(new(folder, "로컬에 없는 폴더입니다. 내용 목록을 열지 않았습니다.", true, "cloudFolder"));
                    else if (next.Attributes.HasValue && (attributes & FileAttributes.ReparsePoint) != 0)
                        AddIssue(new(folder, "폴더 링크입니다. 실제 폴더를 색인 범위에 추가하세요.", true));
                    else
                    {
                        var entries = new FileSystemEnumerable<(string, bool, FileAttributes, DateTime, DateTime, long)>(folder,
                            (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.IsDirectory, entry.Attributes,
                                entry.LastWriteTimeUtc.UtcDateTime, entry.CreationTimeUtc.UtcDateTime,
                                entry.IsDirectory ? 0 : entry.Length), options)
                        {
                            ShouldIncludePredicate = (ref FileSystemEntry entry) => entry.IsDirectory ||
                                (next.ApplicationsOnly
                                    ? IsApplicationEntry(entry.FileName, entry.Attributes)
                                    : !exclusions.Matches(entry.FileName.ToString()))
                        };
                        reader = entries.GetEnumerator();
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (!next.ApplicationsOnly)
                    AddFolderError(folder, error);
            }
            if (directoryEntry != null)
                yield return directoryEntry;
            if (reader == null)
                continue;
            using (reader)
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (!reader.MoveNext()) break;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        if (!next.ApplicationsOnly) AddFolderError(folder, error);
                        break;
                    }

                    var item = reader.Current;
                    var file = new FileEntry(item.Path, item.Modified, item.Created, item.Size);
                    if (item.Directory)
                        directories.Push(new(item.Path, item.Attributes, file, next.ApplicationsOnly));
                    else
                    {
                        string extension = Path.GetExtension(item.Path).ToLowerInvariant();
                        bool onlineOnly = FileAvailability.IsOnlineOnly(item.Path, item.Attributes);
                        bool link = (item.Attributes & FileAttributes.ReparsePoint) != 0;
                        bool app = extension == ".exe" ||
                            next.ApplicationsOnly && OperatingSystem.IsWindows() && WindowsShortcuts.Contains(extension) ||
                            OperatingSystem.IsMacOS() &&
                            (extension == ".app" && link ||
                             !onlineOnly && !link && (extension is "" or ".command") && HasExecutePermission(item.Path));
                        var kind = app ? SearchItemKind.Application :
                            Documents.Contains(extension) ? SearchItemKind.Document : SearchItemKind.Other;
                        int mode = link || app ? 0 :
                            scope.Policy.Mode(item.Path, extension, item.Size, scope.Extensions);
                        yield return new CatalogFile(file, extension, mode, onlineOnly, kind);
                    }
                }
            }
        }

        void AddIssue(CatalogIssue issue)
        {
            issues.Add(issue);
            if (issues.Count >= BatchSize)
                flushIssues?.Invoke();
        }

        void AddFolderError(string folder, Exception error)
        {
            string kind = OperatingSystem.IsMacOS() && error is not (FileNotFoundException or DirectoryNotFoundException)
                ? UnavailableFolder : "problem";
            AddIssue(new(folder, ReadError(error), true, kind));
        }
    }

    private static readonly HashSet<string> WindowsShortcuts = new([".lnk", ".appref-ms"], StringComparer.OrdinalIgnoreCase);

    // Applications are listed apart from the chosen folders: /Applications on macOS, Start menu shortcuts on Windows.
    private static IEnumerable<string> ApplicationFolders()
    {
        if (OperatingSystem.IsMacOS())
            return ["/Applications", "/System/Applications",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications")];
        if (OperatingSystem.IsWindows())
            return new[] { Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs) }.Where(folder => folder.Length > 0);
        return [];
    }

    private static bool IsApplicationEntry(ReadOnlySpan<char> name, FileAttributes attributes)
    {
        if (OperatingSystem.IsMacOS())
            return name.EndsWith(".app", StringComparison.OrdinalIgnoreCase) && (attributes & FileAttributes.ReparsePoint) != 0;
        if (!OperatingSystem.IsWindows() || !WindowsShortcuts.Contains(Path.GetExtension(name).ToString()))
            return false;
        // Uninstallers and help links crowd out the programs people look for.
        string title = Path.GetFileNameWithoutExtension(name).ToString();
        return !title.Contains("uninstall", StringComparison.OrdinalIgnoreCase) && !title.Contains("제거") &&
            !title.Equals("Readme", StringComparison.OrdinalIgnoreCase);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    private static bool HasExecutePermission(string path)
    {
        try
        {
            const UnixFileMode execute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (File.GetUnixFileMode(path) & execute) != 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void Stage(SqliteConnection db, List<CatalogFile> batch, List<CatalogIssue> issues, string generation, CatalogOptions options)
    {
        if (batch.Count == 0 && issues.Count == 0)
            return;
        using var tx = db.BeginTransaction();
        using var entry = Command(db, """
            INSERT INTO files(path, modified, created, bytes, extension, seen, mode, recipe, state, reason, kind)
            VALUES($path, $modified, $created, $bytes, $ext, $seen, $mode, $recipe, $state, $reason, $kind)
            ON CONFLICT(path) DO UPDATE SET seen = excluded.seen,
              state = CASE WHEN excluded.state <> 0 THEN excluded.state
                           WHEN files.modified = excluded.modified AND files.bytes = excluded.bytes
                            AND files.created = excluded.created AND files.recipe = excluded.recipe
                            AND files.state NOT IN (3,5) THEN files.state ELSE 0 END,
              reason = CASE WHEN excluded.state <> 0 THEN excluded.reason
                            WHEN files.modified = excluded.modified AND files.bytes = excluded.bytes
                             AND files.created = excluded.created AND files.recipe = excluded.recipe
                             AND files.state NOT IN (3,5) THEN files.reason ELSE NULL END,
              modified = excluded.modified, created = excluded.created, bytes = excluded.bytes,
              mode = excluded.mode, recipe = excluded.recipe, extension = excluded.extension, kind = excluded.kind
            """, tx, ("$path", ""), ("$modified", 0L), ("$created", 0L), ("$bytes", 0L),
            ("$ext", ""), ("$seen", generation), ("$mode", 0), ("$recipe", ""), ("$state", 0), ("$reason", null),
            ("$kind", 0));
        entry.Prepare();
        string preview = $"1/{options.PreviewBytes}/{options.PdfPages}";
        foreach (var file in batch)
        {
            entry.Parameters["$path"].Value = file.Entry.Path;
            entry.Parameters["$modified"].Value = file.Entry.ModifiedUtc.Ticks;
            entry.Parameters["$created"].Value = file.Entry.CreatedUtc.Ticks;
            entry.Parameters["$bytes"].Value = file.Entry.Size;
            entry.Parameters["$ext"].Value = file.Extension;
            entry.Parameters["$mode"].Value = file.Mode;
            entry.Parameters["$recipe"].Value = file.Mode == 1 ? preview : file.Mode.ToString();
            entry.Parameters["$state"].Value = file.OnlineOnly ? Cloud : file.Mode == 0 ? MetadataOnly : Pending;
            entry.Parameters["$reason"].Value = file.OnlineOnly ? CloudReason : DBNull.Value;
            entry.Parameters["$kind"].Value = (int)file.Kind;
            entry.ExecuteNonQuery();
        }
        foreach (var issue in issues)
            Execute(db, "INSERT OR REPLACE INTO folder_issues VALUES($path, $reason, $kind)", tx,
                ("$path", issue.Path), ("$reason", issue.Reason), ("$kind", issue.Kind));
        tx.Commit();
        batch.Clear();
        issues.Clear();
    }

    private static void Index(SqliteConnection db, long id, FileEntry file, string extension, int mode,
        CatalogOptions options, CancellationToken ct, Action checkScope)
    {
        using var tx = db.BeginTransaction();
        using var add = Command(db, """
            INSERT INTO chunks(file_id, position, text, searchable, folded) VALUES($file, $pos, $text, $searchable, $folded)
            """, tx, ("$file", id), ("$pos", 0), ("$text", ""), ("$searchable", ""), ("$folded", ""));
        add.Prepare();
        int position = 0;
        bool hasText = false;
        bool markdown = extension is ".md" or ".markdown";
        string[] aliases = [];
        var links = new HashSet<string>(StringComparer.Ordinal);
        ClearText();
        string? reason = null;
        int state = Indexed;
        string title = "";
        DateTime? captured = null;
        long checkAt = Environment.TickCount64 + 300;
        try
        {
            var attributes = File.GetAttributes(file.Path);
            if (FileAvailability.IsOnlineOnly(file.Path, attributes))
            {
                state = Cloud;
                reason = CloudReason;
            }
            else
            {
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("파일 링크입니다. 원본 파일이 있는 폴더를 색인 범위에 추가하세요.");
                if (mode == 2)
                {
                    if (extension is ".docx" or ".pdf")
                    {
                        try { title = CatalogPreview.Read(file.Path, extension, options, ct).Title; }
                        catch (IOException) { }
                    }
                    CatalogText.Read(file.Path, extension, Append, ClearText, ct);
                }
                else
                {
                    var preview = CatalogPreview.Read(file.Path, extension, options, ct);
                    title = preview.Title;
                    captured = preview.Captured;
                    if (preview.Text.Length > 0)
                        Append(preview.Text, preview.Text);
                    if (preview.Problem != null)
                    {
                        state = Limited;
                        reason = preview.Problem;
                    }
                }
                if (!hasText && string.IsNullOrWhiteSpace(title) && mode != 3 && state == Indexed)
                {
                    state = extension == ".pdf" ? Failed : Empty;
                    reason = extension == ".pdf" ? "추출 가능한 텍스트가 없습니다. 스캔된 문서는 OCR이 필요합니다." : EmptyReason;
                }
                var current = new FileInfo(file.Path);
                if (current.LastWriteTimeUtc != file.ModifiedUtc || current.Length != file.Size)
                    throw new IOException("읽는 동안 파일이 바뀌었습니다. 다음 색인에서 다시 확인합니다.");
            }
        }
        catch (PartialDocumentException error)
        {
            state = Failed;
            reason = error.Message;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or XmlException or ArgumentException or NotSupportedException)
        {
            ClearText();
            state = Failed;
            reason = ReadError(error);
        }

        Execute(db, """
            UPDATE files SET state = $state, reason = $reason, aliases = $aliases, links = $links,
              title = $title, captured = $captured WHERE id = $file
            """, tx, ("$state", state), ("$reason", reason), ("$title", SearchText.Key(title)),
            ("$captured", captured?.Ticks), ("$aliases", JsonSerializer.Serialize(aliases)),
            ("$links", JsonSerializer.Serialize(links)), ("$file", id));
        tx.Commit();

        void ClearText()
        {
            Execute(db, "DELETE FROM chunks WHERE file_id = $file", tx, ("$file", id));
            position = 0;
            hasText = false;
            aliases = [];
            links.Clear();
        }

        void Append(string text, string searchable)
        {
            if (Environment.TickCount64 >= checkAt)
            {
                checkScope();
                checkAt = Environment.TickCount64 + 300;
            }
            if (markdown)
            {
                if (position == 0)
                    aliases = NoteIndex.ReadProperties(searchable);
                links.UnionWith(NoteIndex.ReadLinks(searchable));
            }
            hasText |= !string.IsNullOrWhiteSpace(text);
            add.Parameters["$pos"].Value = position++;
            add.Parameters["$text"].Value = SearchText.Key(text);
            string key = SearchText.Key(searchable);
            add.Parameters["$searchable"].Value = key;
            add.Parameters["$folded"].Value = SearchText.Compact(key);
            if (mode == 2 && markdown && title.Length < options.PreviewBytes)
            {
                string headings = CatalogPreview.MarkdownTitles(searchable);
                if (headings.Length > 0)
                    title += "\n" + headings[..Math.Min(headings.Length, options.PreviewBytes - title.Length - 1)];
            }
            add.ExecuteNonQuery();
        }
    }

    public CatalogStatus Status(CatalogScope scope, bool details = false)
    {
        using var db = Open(writer: false);
        if (db == null)
            return CatalogStatus.Waiting;
        using var tx = db.BeginTransaction(deferred: true);
        if (Get(db, "scope", tx) != scope.Key)
            return CatalogStatus.Waiting;

        bool hasKind = HasEntryKind(db, tx);
        using var command = Command(db, """
            SELECT count(*), count(CASE WHEN state = 1 THEN 1 END),
                   count(CASE WHEN state = 0 THEN 1 END), count(CASE WHEN state = 2 THEN 1 END),
                   count(CASE WHEN state = 3 THEN 1 END), count(CASE WHEN state = 4 THEN 1 END),
                   count(CASE WHEN state = 5 THEN 1 END), count(CASE WHEN state = 6 THEN 1 END)
            FROM files WHERE
            """ + ScopeFilter(scope) + (hasKind ? $" AND kind <> {(int)SearchItemKind.Folder}" : "") + ";", tx);
        BindScope(command, scope);
        using var row = command.ExecuteReader();
        row.Read();
        long total = row.GetInt64(0), indexed = row.GetInt64(1), pending = row.GetInt64(2), failed = row.GetInt64(3);
        long cloud = row.GetInt64(4), empty = row.GetInt64(5);
        long metadataOnly = row.GetInt64(6), limited = row.GetInt64(7);
        row.Close();
        long folders = Convert.ToInt64(Scalar(db, "SELECT count(*) FROM folder_issues WHERE kind <> 'excluded'", tx));
        long excluded = Convert.ToInt64(Scalar(db, "SELECT count(*) FROM folder_issues WHERE kind = 'excluded'", tx));
        string? error = Get(db, "error", tx);
        string phase = error is { Length: > 0 } ? "error" : Get(db, "phase", tx) ?? "waiting";
        long embedded = 0, embeddable = 0;
        string? embedProblem = null;
        if (HasVectors(db, tx) && Get(db, "vector_model", tx) is { Length: > 0 })
        {
            using var vectors = Command(db, """
                SELECT count(CASE WHEN EXISTS (SELECT 1 FROM vectors v WHERE v.file_id = f.id) THEN 1 END), count(*)
                FROM files f WHERE f.state IN (1,2,6) AND EXISTS (SELECT 1 FROM chunks c WHERE c.file_id = f.id) AND
                """ + ScopeFilter(scope, "f."), tx);
            BindScope(vectors, scope);
            using var counts = vectors.ExecuteReader();
            counts.Read();
            embedded = counts.GetInt64(0);
            embeddable = counts.GetInt64(1);
            embedProblem = Get(db, "vector_problem", tx) is { Length: > 0 } problem ? problem : null;
        }
        return new CatalogStatus(phase, total, indexed, pending, failed, folders,
            $"{Get(db, "scan", tx)}/{phase}/{total}/{indexed}/{failed}/{folders}/{cloud}/{empty}", error,
            details ? Issues(db, scope, tx, hasKind) : null,
            phase == "indexing" ? Get(db, "current", tx) : null, cloud, empty, metadataOnly, excluded, limited,
            embedded, embeddable, embedProblem);
    }

    private static CatalogIssue[] Issues(SqliteConnection db, CatalogScope scope, SqliteTransaction tx, bool hasKind)
    {
        using var command = Command(db, """
            SELECT path, reason, 1 AS folder, CASE kind WHEN 'unavailable' THEN 'problem' ELSE kind END FROM folder_issues UNION ALL
            SELECT path, reason, 0, CASE state WHEN 3 THEN 'cloud' WHEN 4 THEN 'empty' WHEN 6 THEN 'limited' ELSE 'problem' END
            FROM files WHERE state IN (2, 3, 4, 6) AND
            """ + ScopeFilter(scope) + (hasKind ? $" AND kind <> {(int)SearchItemKind.Folder}" : "") +
            " ORDER BY folder DESC, path;", tx);
        BindScope(command, scope);
        var issues = new List<CatalogIssue>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
            issues.Add(new CatalogIssue(rows.GetString(0), rows.GetString(1), rows.GetBoolean(2), rows.GetString(3)));
        return [.. issues];
    }

    public Task<MeaningResult> SearchAsync(CatalogScope scope, string query, string? model, CancellationToken ct,
        Action<MeaningResult>? words = null) =>
        SearchAsync(scope, SearchQuestion.Parse(query, DateTimeOffset.Now), SearchView.Default, 30, model, ct, words);

    /// <param name="words">
    /// When given, word matches are handed over as soon as they are ready if the model is slow to answer (loading,
    /// or busy preparing documents), and the search then waits longer for meaning matches before returning them all.
    /// Without it, a slow model is skipped after a short wait so the caller always gets one prompt answer.
    /// </param>
    public async Task<MeaningResult> SearchAsync(CatalogScope scope, SearchQuestion question, SearchView view,
        int? limit, string? model, CancellationToken ct, Action<MeaningResult>? words = null)
    {
        scope = scope.Normalize();
        using var db = Open(writer: false);
        if (db == null)
            return new MeaningResult(new SearchResult([], 0), 0);

        if (question.Terms.SelectMany(group => group).Any(SearchText.IsInitials))
            db.CreateFunction<string, string, bool>("initials_match",
                (text, query) => SearchText.Initials(text)?.Contains(query, StringComparison.Ordinal) == true,
                isDeterministic: true);
        using var transaction = db.BeginTransaction(deferred: true);
        if (Get(db, "scope", transaction) != scope.Key)
            return new MeaningResult(new SearchResult([], 0), 0);
        bool hasKind = HasEntryKind(db, transaction);
        var metadata = new List<NoteDocument>();
        if (question.Terms.Length > 0)
        {
            using var command = Command(db, """
                SELECT path, modified, created, bytes, aliases, links FROM files WHERE
                state IN (1,2,6) AND extension IN ('.md','.markdown') AND
                """ + ScopeFilter(scope), transaction);
            BindScope(command, scope);
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                string[] aliases = JsonSerializer.Deserialize<string[]>(rows.GetString(4)) ?? [];
                string[] links = JsonSerializer.Deserialize<string[]>(rows.GetString(5)) ?? [];
                metadata.Add(new NoteDocument(ReadFile(rows, 0), "", aliases, links));
            }
        }

        // With a model, the query is embedded while the keyword search runs.
        DateTime started = DateTime.UtcNow;
        var queryVector = StartQueryVector(db, transaction, model, question);

        var matches = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        bool BodyContains(string file, string term)
        {
            if (!matches.TryGetValue(term, out var matchingPaths))
            {
                matchingPaths = MatchBody(db, transaction, scope, term, ct);
                matches.Add(term, matchingPaths);
            }
            return matchingPaths.Contains(file);
        }

        var result = FileSearch.FindCatalog(ReadFiles(), question, view, limit, ct,
            NoteIndex.FromCatalog(metadata, scope.Roots, ct), BodyContains, path => ReadFiles(path).FirstOrDefault(),
            scope.Roots);
        int compared = 0;
        var budget = QueryBudget;
        if (queryVector != null && words != null)
        {
            // A warm model answers within this grace, giving one list instead of two in quick succession.
            await Task.WhenAny(queryVector, Task.Delay(WordsGrace, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!queryVector.IsCompleted)
                words(new MeaningResult(result, 0));
            budget = StreamedBudget;
        }
        if (await AwaitQueryVector(queryVector, started, budget, ct).ConfigureAwait(false) is float[] vector)
        {
            var scored = ScoreVectors(db, transaction, scope, vector, ct);
            compared = scored.Count;
            result = FileSearch.AddMeaning(result, MeaningHits(scored, result, question,
                path => ReadFiles(path).FirstOrDefault()), question, view);
        }
        transaction.Commit();
        return new MeaningResult(result, compared);

        IEnumerable<IndexedFile> ReadFiles(string? exact = null)
        {
            string sql = """
                SELECT f.path, modified, created, bytes, f.state, title, captured, COALESCE(o.count, 0), f.mode,
                """ + (hasKind ? " f.kind" : $" {(int)SearchItemKind.Other}") + """
                 FROM files f LEFT JOIN opens o ON f.path = o.path WHERE
                """ + ScopeFilter(scope, "f.", includeEntries: hasKind);
            if (exact != null)
                sql += " AND f.path = $exact";
            if (question.FromUtc.HasValue)
            {
                string field = question.UseCreated ? "created" : "modified";
                sql += $" AND {field} >= $from AND {field} < $before";
            }
            if (question.Extensions.Length > 0)
                sql += " AND extension IN (" +
                    string.Join(", ", question.Extensions.Select((_, i) => $"$type{i}")) + ")";
            using var command = Command(db, sql, transaction);
            BindScope(command, scope);
            if (exact != null) command.Parameters.AddWithValue("$exact", exact);
            if (question.FromUtc.HasValue)
            {
                command.Parameters.AddWithValue("$from", question.FromUtc.Value.Ticks);
                command.Parameters.AddWithValue("$before", question.BeforeUtc!.Value.Ticks);
            }
            for (int i = 0; i < question.Extensions.Length; i++)
                command.Parameters.AddWithValue($"$type{i}", question.Extensions[i]);
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                int state = rows.GetInt32(4);
                int mode = rows.GetInt32(8);
                var kind = (SearchItemKind)rows.GetInt32(9);
                yield return new IndexedFile(ReadFile(rows, 0), kind)
                {
                    IndexTitle = state is Indexed or Limited or Failed ? rows.GetString(5) : "",
                    Captured = rows.IsDBNull(6) ? null : new DateTime(rows.GetInt64(6)),
                    OpenCount = rows.GetInt32(7),
                    ContentStatus = state switch
                    {
                        Cloud => "다운로드 대기",
                        MetadataOnly when kind is not (SearchItemKind.Application or SearchItemKind.Folder) => "내용 미검색",
                        Pending => "내용 색인 대기",
                        Failed => "내용 확인 필요",
                        Limited => "내용 읽기 한도",
                        Empty => "빈 문서",
                        _ => mode switch { 1 => "제목·앞부분 검색", 3 => "촬영일 읽기", _ => null }
                    }
                };
            }
        }
    }

    public void RecordOpen(string file)
    {
        if (!File.Exists(_path) || !Path.IsPathFullyQualified(file))
            return;
        using var db = Open(writer: true)!;
        using var tx = db.BeginTransaction();
        Execute(db, """
            INSERT INTO opens VALUES($path,1) ON CONFLICT(path) DO UPDATE SET count = MIN(count + 1, 1000000);
            INSERT INTO open_events VALUES($path, $at);
            DELETE FROM open_events WHERE rowid <= (SELECT max(rowid) FROM open_events) - 20000;
            """, tx, ("$path", file), ("$at", DateTime.UtcNow.Ticks));
        tx.Commit();
    }

    public string? IndexedExcerpt(string file)
    {
        using var db = Open(writer: false);
        return db == null ? null : Scalar(db, """
            SELECT substr(c.text, 1, 600) FROM chunks c JOIN files f ON c.file_id = f.id
            WHERE f.path = $path AND f.state IN (1,2,6) ORDER BY c.position LIMIT 1
            """, null, ("$path", file)) as string;
    }

    public SpotlightPage? ExportSpotlight(CatalogScope scope, string[] folders, string? expectedGeneration,
        long after, CancellationToken ct)
    {
        using var db = Open(writer: false);
        if (db == null) return null;
        using var tx = db.BeginTransaction(deferred: true);
        string? generation = Get(db, "scan", tx);
        if (generation == null || (expectedGeneration != null && expectedGeneration != generation) ||
            Get(db, "scope", tx) != scope.Key || Get(db, "error", tx) is { Length: > 0 } ||
            Get(db, "phase", tx) is not ("ready" or "paused"))
            return null;

        var selection = SpotlightScope(scope, folders);
        if (selection.Roots.Length == 0) return new(generation, null, []);
        using var command = Command(db, $"""
            SELECT f.id, f.path, f.modified, substr(f.title, 1, 256), f.aliases,
                COALESCE((
                    SELECT substr(c.text, 1, 2048) FROM chunks c WHERE c.file_id = f.id ORDER BY c.position LIMIT 1
                ), '')
            FROM files f
            WHERE f.id > $after AND f.seen = $generation AND {SpotlightFilter(selection)}
            ORDER BY f.id LIMIT $batch
            """, tx,
            ("$after", after), ("$generation", generation), ("$batch", BatchSize));
        BindScope(command, selection);
        using var rows = command.ExecuteReader();
        var documents = new List<SpotlightDocument>(BatchSize);
        long last = after;
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            last = rows.GetInt64(0);
            string file = rows.GetString(1);
            string[] aliases = JsonSerializer.Deserialize<string[]>(rows.GetString(4)) ?? [];
            var modified = new DateTimeOffset(rows.GetInt64(2), TimeSpan.Zero);
            documents.Add(new(file, SearchText.Display(Path.GetFileName(file)), rows.GetString(3),
                aliases, rows.GetString(5), modified.ToUnixTimeSeconds()));
        }
        return new(generation, documents.Count == BatchSize ? last : null, [.. documents]);
    }

    public bool ContainsSpotlightDocument(CatalogScope scope, string[] folders, string path)
    {
        var selection = SpotlightScope(scope, folders);
        if (selection.Roots.Length == 0) return false;
        using var db = Open(writer: false);
        if (db == null) return false;
        using var tx = db.BeginTransaction(deferred: true);
        if (Get(db, "scope", tx) != scope.Key) return false;
        using var command = Command(db, "SELECT 1 FROM files f WHERE f.path = $path AND " +
            SpotlightFilter(selection), tx, ("$path", path));
        BindScope(command, selection);
        return command.ExecuteScalar() != null;
    }

    private static CatalogScope SpotlightScope(CatalogScope scope, string[] folders) =>
        scope with { Roots = SearchFolders.IndexRoots(SearchFolders.Normalize(folders)
            .Where(folder => scope.Roots.Any(root => SearchFolders.Contains(root, folder)) &&
                !scope.Exclusions.Any(excluded => SearchFolders.Contains(excluded, folder)))) };

    private static string SpotlightFilter(CatalogScope selection) =>
        $"f.state IN ({Indexed},{Limited}) AND f.extension IN ('.md','.markdown','.pdf','.docx','.txt') AND " +
        ScopeFilter(selection, "f.");

    private static HashSet<string> MatchBody(SqliteConnection db, SqliteTransaction tx, CatalogScope scope,
        string term, CancellationToken ct)
    {
        if (term.Length == 0) return [];
        if (term.Length > CatalogText.Overlap)
            return MatchLongTerm(db, tx, scope, term, ct);
        string folded = SearchText.Compact(term);
        if (folded.Length == 0) return [];
        bool trigram = term.EnumerateRunes().Count() >= 3 && folded.EnumerateRunes().Count() >= 3 && !term.Contains('\0');
        bool initials = SearchText.IsInitials(term);
        string sql = initials
            ? """
                SELECT DISTINCT f.path FROM chunks c JOIN files f ON f.id = c.file_id
                WHERE initials_match(c.folded, $term) AND f.state IN (1,2,6) AND
                """
            : trigram
            ? """
                SELECT DISTINCT f.path FROM chunks_fts JOIN chunks c ON c.id = chunks_fts.rowid
                JOIN files f ON f.id = c.file_id
                WHERE (chunks_fts.searchable GLOB $term OR chunks_fts.folded GLOB $folded) AND f.state IN (1,2,6) AND
                """
            : """
                SELECT DISTINCT f.path FROM chunks c JOIN files f ON f.id = c.file_id
                WHERE (instr(c.searchable, $term) > 0 OR instr(c.folded, $folded) > 0) AND f.state IN (1,2,6) AND
                """;
        using var command = Command(db, sql + ScopeFilter(scope, "f."), tx,
            ("$term", initials || !trigram ? term : Pattern(term)));
        if (!initials) command.Parameters.AddWithValue("$folded", trigram ? Pattern(folded) : folded);
        static string Pattern(string value) =>
            "*" + value.Replace("[", "[[]").Replace("*", "[*]").Replace("?", "[?]") + "*";
        BindScope(command, scope);
        using var cancel = ct.Register(command.Cancel);
        using var rows = command.ExecuteReader();
        var matches = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            matches.Add(rows.GetString(0));
        }
        return matches;
    }

    private static HashSet<string> MatchLongTerm(SqliteConnection db, SqliteTransaction tx, CatalogScope scope,
        string term, CancellationToken ct)
    {
        using var command = Command(db, """
            SELECT f.path, c.text FROM chunks c JOIN files f ON f.id = c.file_id WHERE f.state IN (1,2,6) AND
            """ + ScopeFilter(scope, "f.") + " ORDER BY c.file_id, c.position", tx);
        BindScope(command, scope);
        var matches = new HashSet<string>(StringComparer.Ordinal);
        string? previous = null;
        string tail = "";
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            string path = rows.GetString(0);
            if (previous != path)
                tail = "";
            previous = path;
            if (matches.Contains(path))
                continue;
            string combined = tail + rows.GetString(1);
            if (combined.Contains(term, StringComparison.Ordinal))
                matches.Add(path);
            else
                tail = combined[Math.Max(0, combined.Length - term.Length + 1)..];
        }
        return matches;
    }

    private SqliteConnection? Open(bool writer)
    {
        if (!writer && !File.Exists(_path))
            return null;
        SQLitePCL.Batteries_V2.Init();
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Mode = writer ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly,
            Pooling = false, DefaultTimeout = 3, ForeignKeys = true
        }.ToString());
        try
        {
            db.Open();
            if (writer)
            {
                Execute(db, "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;");
                Execute(db, """
                    CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS folder_issues(path TEXT PRIMARY KEY, reason TEXT NOT NULL, kind TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS files(
                        id INTEGER PRIMARY KEY, path TEXT NOT NULL UNIQUE, modified INTEGER NOT NULL,
                        created INTEGER NOT NULL, bytes INTEGER NOT NULL, extension TEXT NOT NULL,
                        seen TEXT NOT NULL, state INTEGER NOT NULL DEFAULT 0, reason TEXT,
                        aliases TEXT NOT NULL DEFAULT '[]', links TEXT NOT NULL DEFAULT '[]',
                        mode INTEGER NOT NULL, recipe TEXT NOT NULL, title TEXT NOT NULL DEFAULT '', captured INTEGER,
                        kind INTEGER NOT NULL DEFAULT 3
                    );
                    CREATE INDEX IF NOT EXISTS files_pending ON files(bytes, id) WHERE state = 0;
                    CREATE INDEX IF NOT EXISTS files_extension ON files(extension);
                    CREATE INDEX IF NOT EXISTS files_modified ON files(modified);
                    CREATE TABLE IF NOT EXISTS opens(path TEXT PRIMARY KEY, count INTEGER NOT NULL);
                    CREATE TABLE IF NOT EXISTS open_events(path TEXT NOT NULL, at INTEGER NOT NULL);
                    CREATE INDEX IF NOT EXISTS open_events_at ON open_events(at);
                    CREATE TABLE IF NOT EXISTS chunks(
                        id INTEGER PRIMARY KEY, file_id INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
                        position INTEGER NOT NULL, text TEXT NOT NULL, searchable TEXT NOT NULL, folded TEXT NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS chunks_file ON chunks(file_id, position);
                    CREATE VIRTUAL TABLE IF NOT EXISTS chunks_fts USING fts5(
                        searchable, folded, content='chunks', content_rowid='id', tokenize='trigram case_sensitive 1',
                        detail='none', columnsize=0
                    );
                    CREATE TRIGGER IF NOT EXISTS file_content_removed AFTER UPDATE OF state ON files
                    WHEN new.state IN (3,5) AND old.state NOT IN (3,5) BEGIN
                        DELETE FROM chunks WHERE file_id = new.id;
                        UPDATE files SET aliases = '[]', links = '[]', title = '', captured = NULL WHERE id = new.id;
                    END;
                    CREATE TRIGGER IF NOT EXISTS chunks_add AFTER INSERT ON chunks BEGIN
                        INSERT INTO chunks_fts(rowid, searchable, folded) VALUES(new.id, new.searchable, new.folded);
                    END;
                    CREATE TRIGGER IF NOT EXISTS chunks_remove AFTER DELETE ON chunks BEGIN
                        INSERT INTO chunks_fts(chunks_fts, rowid, searchable, folded) VALUES('delete', old.id, old.searchable, old.folded);
                    END;
                    """);
                Execute(db, VectorSchema);
                if (!HasEntryKind(db))
                {
                    using var migration = db.BeginTransaction();
                    if (!HasEntryKind(db, migration))
                        Execute(db, $"ALTER TABLE files ADD COLUMN kind INTEGER NOT NULL DEFAULT {(int)SearchItemKind.Other}",
                            migration);
                    migration.Commit();
                }
            }
            else if (Scalar(db, "SELECT 1 FROM sqlite_master WHERE name = 'chunks_fts'") == null)
            {
                db.Dispose();
                return null;
            }
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static bool HasEntryKind(SqliteConnection db, SqliteTransaction? tx = null) =>
        Scalar(db, "SELECT 1 FROM pragma_table_info('files') WHERE name = 'kind'", tx) != null;

    private static string ScopeFilter(CatalogScope scope, string prefix = "", bool includeEntries = false) =>
        "(" + string.Join(" OR ", scope.Roots.Select((_, i) =>
            $"substr({prefix}path, 1, length($root{i})) = $root{i}" +
            (OperatingSystem.IsWindows() ? " COLLATE NOCASE" : "") +
            (includeEntries ? $" OR {prefix}path = rtrim($root{i}, '{Path.DirectorySeparatorChar}')" + NoCase : ""))) +
        (includeEntries ? $" OR {prefix}kind = {(int)SearchItemKind.Application}" : "") + ")" +
        string.Concat(scope.Exclusions.Select((_, i) => $" AND substr({prefix}path, 1, length($skip{i})) <> $skip{i}" +
            (OperatingSystem.IsWindows() ? " COLLATE NOCASE" : "") +
            (includeEntries ? $" AND {prefix}path <> rtrim($skip{i}, '{Path.DirectorySeparatorChar}')" + NoCase : ""))) +
        " AND (COALESCE((SELECT value FROM meta WHERE key = 'new_scope'), '') <> '1' OR " +
        $"{prefix}seen = (SELECT value FROM meta WHERE key = 'scan'))";

    private static string NoCase => OperatingSystem.IsWindows() ? " COLLATE NOCASE" : "";

    private static void BindScope(SqliteCommand command, CatalogScope scope)
    {
        for (int i = 0; i < scope.Roots.Length; i++)
            command.Parameters.AddWithValue($"$root{i}",
                Path.EndsInDirectorySeparator(scope.Roots[i]) ? scope.Roots[i] : scope.Roots[i] + Path.DirectorySeparatorChar);
        for (int i = 0; i < scope.Exclusions.Length; i++)
            command.Parameters.AddWithValue($"$skip{i}", scope.Exclusions[i] + Path.DirectorySeparatorChar);
    }

    private static FileEntry ReadFile(SqliteDataReader reader, int offset) => new(reader.GetString(offset),
        new DateTime(reader.GetInt64(offset + 1), DateTimeKind.Utc),
        new DateTime(reader.GetInt64(offset + 2), DateTimeKind.Utc), reader.GetInt64(offset + 3));

    private static string ReadError(Exception error) => error switch
    {
        UnauthorizedAccessException => "접근 권한이 없습니다.",
        FileNotFoundException or DirectoryNotFoundException => "파일 또는 폴더를 찾을 수 없습니다.",
        _ => error.Message
    };

    private static string? Get(SqliteConnection db, string key, SqliteTransaction? tx = null) =>
        Scalar(db, "SELECT value FROM meta WHERE key = $key", tx, ("$key", key)) as string;

    private static void Set(SqliteConnection db, string key, string value, SqliteTransaction? tx = null) =>
        Execute(db, "INSERT OR REPLACE INTO meta VALUES($key, $value)", tx, ("$key", key), ("$value", value));

    private static object? Scalar(SqliteConnection db, string sql, SqliteTransaction? tx = null,
        params (string Key, object? Value)[] parameters)
    {
        using var command = Command(db, sql, tx, parameters);
        return command.ExecuteScalar();
    }

    private static void Execute(SqliteConnection db, string sql, SqliteTransaction? tx = null,
        params (string Key, object? Value)[] parameters)
    {
        using var command = Command(db, sql, tx, parameters);
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection db, string sql, SqliteTransaction? tx = null,
        params (string Key, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        command.Transaction = tx;
        foreach (var (key, value) in parameters)
            command.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return command;
    }
}
