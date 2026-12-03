using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ComfySearch.Core;

internal sealed record SearchRequest(int Id, string? Query, string? Model = null);

internal sealed record SearchResponse(int Id, int Total = 0, SearchResultItem[]? Hits = null,
    int? DocumentsCompared = null, string? Error = null);

internal sealed record SearchResultItem(string Path, string Name, string Folder, DateTime ModifiedUtc,
    long Size, string[] Sources, string? Via, string? ContentStatus = null, DateTime? Captured = null,
    DateTime? CreatedUtc = null, string? Kind = null);

internal sealed class SearchSession : IAsyncDisposable
{
    private const int ResultLimit = 30;
    private static readonly MatchSource[] MatchSources = Enum.GetValues<MatchSource>()
        .Where(source => source != MatchSource.None).ToArray();

    private readonly string[] _roots;
    private readonly string _bodyCache;
    private readonly MeaningSearch _meaning;
    private readonly CancellationTokenSource _lifetime;
    private readonly SemaphoreSlim _scanSlots = new(2);
    private readonly RootIndex[] _indexes;
    private readonly FileSnapshot[] _snapshots;
    private FileSnapshot? _combined;
    private FileSnapshot? _indexedBodies;
    private NoteIndex? _notes;

    public SearchSession(string[] roots, string cache, CancellationToken ct)
    {
        _roots = roots;
        string scope = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(roots.Order(StringComparer.Ordinal))));
        _bodyCache = Path.Combine(cache, scope, "body.dat");
        _meaning = new MeaningSearch(Path.Combine(cache, scope, "meaning.bin"));
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _indexes = roots.Select(root => new RootIndex(root, cache, _scanSlots, _lifetime.Token)).ToArray();
        _snapshots = new FileSnapshot[roots.Length];
    }

    public async Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken ct)
    {
        var question = SearchQuestion.Parse(request.Query!, DateTimeOffset.Now);
        var files = await SnapshotAsync(ct);
        string? modelName = request.Model?.Trim();
        bool semantic = !string.IsNullOrEmpty(modelName);
        bool extended = question.Terms.Length > 0;
        var notes = extended ? GetNotes(files, ct) : NoteIndex.Empty;

        SearchResult result;
        int? compared = null;
        if (semantic)
        {
            var models = await _meaning.GetLocalModelsAsync(ct);
            var model = models.FirstOrDefault(model => model.Name.Equals(modelName, StringComparison.OrdinalIgnoreCase)
                || model.Name.Equals(modelName + ":latest", StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"로컬 Ollama에서 모델을 찾을 수 없습니다. ({modelName})");
            var meaning = await _meaning.FindAsync(model, files, notes, question, (_, _) => { }, ct);
            result = meaning.Result;
            compared = meaning.DocumentsCompared;
        }
        else
            result = FileSearch.Find(files, question, SearchView.Default, ResultLimit, ct, notes, extended);

        return ToResponse(request.Id, result, compared);
    }

    internal static SearchResponse ToResponse(int id, SearchResult result, int? compared) =>
        new(id, result.Total, result.Hits.Select(hit => new SearchResultItem(
            hit.File.Path, hit.File.Name, hit.File.Folder, hit.File.Entry.ModifiedUtc, hit.File.Entry.Size,
            MatchSources.Where(source => hit.Source.HasFlag(source)).Select(source => source.ToString()).ToArray(),
            hit.Via, hit.File.ContentStatus, hit.File.Captured, hit.File.Entry.CreatedUtc,
            hit.File.Kind.ToString().ToLowerInvariant())).ToArray(), compared);

    private async Task<FileSnapshot> SnapshotAsync(CancellationToken ct)
    {
        bool changed = _combined == null;
        for (int i = 0; i < _indexes.Length; i++)
        {
            var latest = await _indexes[i].GetSnapshotAsync(ct);
            changed |= !ReferenceEquals(_snapshots[i], latest);
            _snapshots[i] = latest;
        }
        if (changed)
            _combined = FileSnapshot.Combine(_snapshots);
        return _combined!;
    }

    private NoteIndex GetNotes(FileSnapshot files, CancellationToken ct)
    {
        if (ReferenceEquals(_indexedBodies, files))
            return _notes!;
        if (_indexedBodies != null && files.SharesBodyCandidatesWith(_indexedBodies))
        {
            _indexedBodies = files;
            return _notes = _notes!.WithFileCount(files.Files.Count);
        }
        var previous = _notes ?? NoteIndex.LoadCache(_bodyCache, ct);
        var updated = NoteIndex.Update(files, previous, ct, _roots, formats: BodyFileFormats.Standard);
        if (!updated.SharesDocumentsWith(previous))
            updated.SaveCache(_bodyCache, ct);
        _notes = updated;
        _indexedBodies = files;
        return updated;
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync();
        await Task.WhenAll(_indexes.Select(index => index.Worker));
        _scanSlots.Dispose();
        _lifetime.Dispose();
    }

    private sealed class RootIndex
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private FileSnapshot _snapshot = FileSnapshot.Empty;
        private Exception? _failure;

        public RootIndex(string root, string cache, SemaphoreSlim slots, CancellationToken ct)
        {
            Worker = Task.Run(async () =>
            {
                try
                {
                    await new FolderIndex().RunAsync(root, cache, snapshot => Volatile.Write(ref _snapshot, snapshot),
                        _ => { }, ct, slots, () => _ready.TrySetResult());
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    _ready.TrySetCanceled(ct);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    Volatile.Write(ref _failure, error);
                    _ready.TrySetResult();
                }
            });
        }

        public Task Worker { get; }

        public async Task<FileSnapshot> GetSnapshotAsync(CancellationToken ct)
        {
            await Task.WhenAny(_ready.Task, Worker).WaitAsync(ct);
            if (Worker.IsCompleted)
                await Worker;
            await _ready.Task.WaitAsync(ct);
            if (Volatile.Read(ref _failure) is { } error)
                throw new IOException($"검색 폴더를 색인할 수 없습니다. ({error.Message})", error);
            return Volatile.Read(ref _snapshot);
        }
    }
}
