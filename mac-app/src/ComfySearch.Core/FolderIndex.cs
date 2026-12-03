using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace ComfySearch.Core;

public sealed class FolderIndex(FileNameExclusions? exclusions = null, GeneratedFolderPolicy? policy = null)
{
    private readonly FileNameExclusions _exclusions = exclusions ?? FileNameExclusions.Empty;
    private const int CacheVersion = 1;
    private const int CacheSaveInterval = 30_000;
    private static readonly HashSet<string> SkipFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN", "System Volume Information", ".git", "node_modules", ".venv"
    };
    private static readonly EnumerationOptions ScanOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint
    };

    private readonly ConcurrentQueue<(string Path, WatcherChangeTypes Kind)> _changes = new();
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropOldest
    });
    private int _needsScan;

    public void Refresh()
    {
        Interlocked.Exchange(ref _needsScan, 1);
        _wake.Writer.TryWrite(true);
    }

    public async Task RunAsync(string root, string cacheDirectory, Action<FileSnapshot> publish,
        Action<string> status, CancellationToken ct, SemaphoreSlim? scanSlots = null,
        Action? initialScanCompleted = null)
    {
        string cacheRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheDirectory));
        string cacheFile = Path.Combine(cacheRoot,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root))) + ".bin");
        var files = Load(cacheFile, ct);
        object bodyRevision = new();
        if (files.Count > 0)
            publish(new FileSnapshot([.. files.Values]));

        if (policy != null && FileAvailability.IsOnlineOnly(root, File.GetAttributes(root)))
            throw new IOException("로컬에 없는 폴더입니다.");
        using var watcher = Watch(root);
        bool watchUnavailable = watcher == null;
        status("폴더 색인 중…");
        files = await ScanInSlotAsync(files, publish, status).ConfigureAwait(false);
        ApplyChanges(root, cacheRoot, files, ct, out _);
        Publish();
        Save(cacheFile, files, ct);
        initialScanCompleted?.Invoke();
        long saveAt = 0;

        while (true)
        {
            if (saveAt != 0)
            {
                using var wakeOrSave = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wakeOrSave.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(1, saveAt - Environment.TickCount64)));
                try
                {
                    await _wake.Reader.WaitToReadAsync(wakeOrSave.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    Save(cacheFile, files, ct);
                    saveAt = 0;
                    continue;
                }
            }
            else
                await _wake.Reader.WaitToReadAsync(ct).ConfigureAwait(false);

            // Batch changes from editors, cloud sync, and archive extraction.
            await Task.Delay(250, ct).ConfigureAwait(false);
            while (_wake.Reader.TryRead(out _))
            {
            }
            if (Interlocked.Exchange(ref _needsScan, 0) != 0)
            {
                status("폴더 색인 갱신 중…");
                files = await ScanInSlotAsync(files, null, null).ConfigureAwait(false);
                ApplyChanges(root, cacheRoot, files, ct, out _);
                bodyRevision = new object();
            }
            else
            {
                if (!ApplyChanges(root, cacheRoot, files, ct, out bool bodyChanged))
                    continue;
                if (bodyChanged)
                    bodyRevision = new object();
            }

            Publish();
            if (saveAt != 0 && Environment.TickCount64 >= saveAt)
            {
                Save(cacheFile, files, ct);
                saveAt = 0;
            }
            else if (saveAt == 0)
                saveAt = Environment.TickCount64 + CacheSaveInterval;
        }

        void Publish()
        {
            ct.ThrowIfCancellationRequested();
            publish(new FileSnapshot([.. files.Values], bodyRevision));
            status(watchUnavailable ? "자동 갱신을 사용할 수 없습니다. 새로고침으로 갱신하세요." : "");
        }

        async Task<Dictionary<string, IndexedFile>> ScanInSlotAsync(Dictionary<string, IndexedFile> previous,
            Action<FileSnapshot>? partial, Action<string>? progress)
        {
            if (scanSlots != null)
                await scanSlots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return Scan(root, cacheRoot, previous, partial, progress, ct);
            }
            finally
            {
                scanSlots?.Release();
            }
        }
    }

    private FileSystemWatcher? Watch(string root)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 32 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite |
                               NotifyFilters.CreationTime | NotifyFilters.Size | NotifyFilters.Attributes
            };
            watcher.Created += (_, e) => Enqueue(e.FullPath, e.ChangeType);
            watcher.Changed += (_, e) => Enqueue(e.FullPath, e.ChangeType);
            watcher.Deleted += (_, e) => Enqueue(e.FullPath, e.ChangeType);
            watcher.Renamed += (_, e) =>
            {
                Enqueue(e.OldFullPath, WatcherChangeTypes.Deleted);
                Enqueue(e.FullPath, WatcherChangeTypes.Created);
            };
            watcher.Error += (_, _) => Refresh();
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            watcher?.Dispose();
            return null;
        }
    }

    private void Enqueue(string path, WatcherChangeTypes kind)
    {
        _changes.Enqueue((path, kind));
        _wake.Writer.TryWrite(true);
    }

    private bool ApplyChanges(string root, string cacheRoot, Dictionary<string, IndexedFile> files, CancellationToken ct,
        out bool bodyChanged)
    {
        bodyChanged = false;
        var pending = new Dictionary<string, WatcherChangeTypes>(StringComparer.Ordinal);
        while (_changes.TryDequeue(out var change))
        {
            // Keep a creation/deletion event when a later attribute notification follows it.
            if (change.Kind != WatcherChangeTypes.Changed || !pending.ContainsKey(change.Path))
                pending[change.Path] = change.Kind;
        }
        bool changed = false;
        var removedFolders = new List<string>();
        foreach (var (path, kind) in pending)
        {
            ct.ThrowIfCancellationRequested();
            if (UnderExcludedFolder(root, cacheRoot, path))
                continue;
            try
            {
                var info = new FileInfo(path);
                if (kind != WatcherChangeTypes.Deleted && info.Exists && (info.Attributes & ScanOptions.AttributesToSkip) == 0)
                {
                    if (_exclusions.Matches(info.Name))
                        continue;
                    var entry = new FileEntry(path, info.LastWriteTimeUtc, info.CreationTimeUtc, info.Length);
                    if (files.TryGetValue(path, out var old) && old.Entry == entry)
                        continue;
                    var updated = new IndexedFile(entry);
                    files[path] = updated;
                    bodyChanged |= SupportsBody(updated);
                    changed = true;
                }
                else if (kind != WatcherChangeTypes.Deleted && Directory.Exists(path) &&
                         (File.GetAttributes(path) & ScanOptions.AttributesToSkip) == 0 &&
                         (policy == null || !FileAvailability.IsOnlineOnly(path, File.GetAttributes(path))))
                {
                    if (kind != WatcherChangeTypes.Created)
                        continue;
                    foreach (var entry in Enumerate(path, cacheRoot))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!files.TryGetValue(entry.Path, out var old) || old.Entry != entry)
                        {
                            var updated = new IndexedFile(entry);
                            files[entry.Path] = updated;
                            bodyChanged |= SupportsBody(updated);
                            changed = true;
                        }
                    }
                }
                else if (files.Remove(path, out var removed))
                {
                    changed = true;
                    bodyChanged |= SupportsBody(removed);
                }
                else if (kind == WatcherChangeTypes.Deleted)
                {
                    string prefix = Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar;
                    removedFolders.Add(prefix);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A subsequent change or refresh will reconcile paths that disappear mid-read.
            }
        }

        if (removedFolders.Count != 0)
        {
            string[] children = files.Keys.Where(path => removedFolders.Any(
                prefix => path.StartsWith(prefix, StringComparison.Ordinal))).ToArray();
            foreach (string child in children)
            {
                bodyChanged |= SupportsBody(files[child]);
                files.Remove(child);
            }
            changed |= children.Length > 0;
        }
        return changed;
    }

    private static bool SupportsBody(IndexedFile file) =>
        BodyFormatSelection.ForExtension(file.Extension) != BodyFileFormats.None;

    private bool UnderExcludedFolder(string root, string cacheRoot, string path)
    {
        if (SearchFolders.Contains(cacheRoot, path))
            return true;
        string relative = Path.GetRelativePath(root, path);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return true;
        if (policy == null) return relative.Split(Path.DirectorySeparatorChar).Any(SkipFolders.Contains);
        string current = root;
        foreach (string component in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, component);
            if (policy.Excludes(current)) return true;
        }
        return false;
    }

    private Dictionary<string, IndexedFile> Scan(string root, string cacheRoot, Dictionary<string, IndexedFile> previous,
        Action<FileSnapshot>? publish, Action<string>? status, CancellationToken ct)
    {
        var files = new Dictionary<string, IndexedFile>(previous.Count, StringComparer.Ordinal);
        int lastPublished = 0;
        long lastTime = Environment.TickCount64;
        foreach (FileEntry entry in Enumerate(root, cacheRoot))
        {
            ct.ThrowIfCancellationRequested();
            files[entry.Path] = previous.TryGetValue(entry.Path, out var old) && old.Entry == entry
                ? old : new IndexedFile(entry);
            if (publish != null && previous.Count == 0 && files.Count - lastPublished >= 2000 &&
                Environment.TickCount64 - lastTime >= 800)
            {
                status?.Invoke($"{files.Count:N0}개 파일 확인 중…");
                publish(new FileSnapshot([.. files.Values]));
                lastPublished = files.Count;
                lastTime = Environment.TickCount64;
            }
        }
        return files;
    }

    private IEnumerable<FileEntry> Enumerate(string root, string cacheRoot) =>
        new FileSystemEnumerable<FileEntry>(root, (ref FileSystemEntry e) =>
            new FileEntry(e.ToFullPath(), e.LastWriteTimeUtc.UtcDateTime, e.CreationTimeUtc.UtcDateTime, e.Length),
            ScanOptions)
        {
            ShouldIncludePredicate = _exclusions.HasRules
                ? (ref FileSystemEntry e) => !e.IsDirectory && !_exclusions.Matches(e.FileName.ToString())
                : (ref FileSystemEntry e) => !e.IsDirectory,
            ShouldRecursePredicate = (ref FileSystemEntry e) =>
                (policy == null ? !SkipFolders.Contains(e.FileName.ToString()) :
                    !FileAvailability.IsOnlineOnly(e.ToFullPath(), e.Attributes) && !policy.Excludes(e.ToFullPath())) &&
                !e.ToFullPath().Equals(cacheRoot, SearchFolders.PathComparison)
        };

    private Dictionary<string, IndexedFile> Load(string path, CancellationToken ct)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            if (reader.ReadInt32() != CacheVersion)
                return new(StringComparer.Ordinal);
            int count = reader.ReadInt32();
            if (count < 0 || count > stream.Length / 25)
                return new(StringComparer.Ordinal);
            var files = new Dictionary<string, IndexedFile>(count, StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                if ((i & 511) == 0)
                    ct.ThrowIfCancellationRequested();
                string file = reader.ReadString();
                var entry = new FileEntry(file, new DateTime(reader.ReadInt64(), DateTimeKind.Utc),
                    new DateTime(reader.ReadInt64(), DateTimeKind.Utc), reader.ReadInt64());
                if (!_exclusions.HasRules || !_exclusions.Matches(Path.GetFileName(file)))
                    files.Add(file, new IndexedFile(entry));
            }
            return files;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    private static void Save(string path, Dictionary<string, IndexedFile> files, CancellationToken ct)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(CacheVersion);
                writer.Write(files.Count);
                int index = 0;
                foreach (var file in files.Values)
                {
                    if ((index++ & 511) == 0)
                        ct.ThrowIfCancellationRequested();
                    writer.Write(file.Path);
                    writer.Write(file.Entry.ModifiedUtc.Ticks);
                    writer.Write(file.Entry.CreatedUtc.Ticks);
                    writer.Write(file.Entry.Size);
                }
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The searchable in-memory snapshot remains available.
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
