using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace ComfySearch.Core;

public sealed record LocalEmbeddingModel(string Name, string Digest)
{
    public string Label => BuiltInModel.Is(Name) ? BuiltInModel.DisplayName : Name;
}

public sealed record MeaningResult(SearchResult Result, int DocumentsCompared);

/// <summary>What a text is, for models that embed queries and documents with different task prefixes.</summary>
public enum EmbedRole { Query, Document }

public sealed class MeaningSearch
{
    public const int MaxDocuments = 400;
    private const int MaxCachedDocuments = 1200;
    private const int MaxDimensions = 4096;
    private const int CacheVersion = 2;
    private static readonly HttpClient LocalClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false
    })
    {
        // Always loopback; checks may move it to another port so a real Ollama is left alone.
        BaseAddress = new Uri($"http://127.0.0.1:{(int.TryParse(Environment.GetEnvironmentVariable(
            "COMFY_SEARCH_OLLAMA_PORT"), out int port) && port is > 0 and < 65536 ? port : 11434)}/"),
        Timeout = TimeSpan.FromMinutes(2),
        MaxResponseContentBufferSize = 8 * 1024 * 1024
    };

    private readonly HttpClient _client;
    private readonly string _cacheFile;
    private readonly SemaphoreSlim _cacheGate = new(1, 1);
    private Dictionary<VectorKey, float[]>? _vectors;
    private string? _modelKey;

    public MeaningSearch(string cacheFile, HttpClient? client = null)
    {
        _cacheFile = cacheFile;
        _client = client ?? LocalClient;
    }

    /// <summary>The built-in model when it was downloaded, then the embedding models in the local Ollama.</summary>
    public async Task<LocalEmbeddingModel[]> GetLocalModelsAsync(CancellationToken ct)
    {
        LocalEmbeddingModel[] builtIn = BuiltInModel.IsSupported && BuiltInModel.IsInstalled
            ? [new(BuiltInModel.Name, BuiltInModel.Digest)] : [];
        try
        {
            return [.. builtIn, .. await GetOllamaModelsAsync(ct).ConfigureAwait(false)];
        }
        catch (Exception error) when (builtIn.Length > 0 && !ct.IsCancellationRequested &&
            error is HttpRequestException or System.Text.Json.JsonException)
        {
            return builtIn;
        }
    }

    /// <summary>The embedding models in the local Ollama; throws when Ollama does not answer.</summary>
    public async Task<LocalEmbeddingModel[]> GetOllamaModelsAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var response = await _client.GetFromJsonAsync<ModelList>("api/tags", timeout.Token).ConfigureAwait(false);
            return (response?.Models ?? []).Where(model =>
                    model.Name is { Length: > 0 } name && model.Digest is { Length: > 0 } &&
                    model.Size > 0 && string.IsNullOrEmpty(model.RemoteHost) && string.IsNullOrEmpty(model.RemoteModel) &&
                    !name.EndsWith("-cloud", StringComparison.OrdinalIgnoreCase) &&
                    !name.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(model => LooksLikeEmbedding(model.Name!))
                .ThenBy(model => model.Name, StringComparer.OrdinalIgnoreCase)
                .Select(model => new LocalEmbeddingModel(model.Name!, model.Digest!)).ToArray();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException("Ollama 연결 시간이 초과되었습니다.");
        }
    }

    public async Task<MeaningResult> FindAsync(LocalEmbeddingModel model, FileSnapshot files, NoteIndex notes,
        SearchQuestion question, Action<int, int> report, CancellationToken ct)
    {
        string query = string.Join(' ', question.Terms.Select(terms => terms[0]));
        if (query.Length == 0)
            return new MeaningResult(new SearchResult([], 0), 0);

        var candidates = files.Files.Where(file =>
            {
                ct.ThrowIfCancellationRequested();
                return FileSearch.InScope(file, question, question.Folder);
            }).Select(file => new Candidate(file, notes.Find(file)))
            .OrderByDescending(item => item.Note != null)
            .ThenByDescending(item => item.File.Entry.ModifiedUtc).Take(MaxDocuments).ToArray();
        if (candidates.Length == 0)
            return new MeaningResult(new SearchResult([], 0), 0);

        await _cacheGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string key = model.Name + "/" + model.Digest + EmbeddingPrompts.Tag(model.Name);
            if (_modelKey != key || _vectors == null)
            {
                _vectors = Load(key);
                _modelKey = key;
            }
            float[] queryVector = (await EmbedAsync(model.Name, [query], EmbedRole.Query, ct).ConfigureAwait(false))[0];
            var pending = candidates.Where(item =>
                !_vectors.TryGetValue(item.Key, out var vector) || vector.Length != queryVector.Length).ToArray();

            int paired = candidates.Length - pending.Length;
            report(paired, candidates.Length);
            foreach (Candidate[] batch in pending.Chunk(8))
            {
                string[] texts = batch.Select(item => Describe(item.File, item.Note)).ToArray();
                float[][] vectors = await EmbedAsync(model.Name, texts, EmbedRole.Document, ct).ConfigureAwait(false);
                for (int i = 0; i < batch.Length; i++)
                {
                    if (vectors[i].Length != queryVector.Length)
                        throw new InvalidDataException("임베딩 모델의 벡터 길이가 일치하지 않습니다.");
                    _vectors[batch[i].Key] = vectors[i];
                }
                report(paired += batch.Length, candidates.Length);
            }
            var ranked = candidates.Select(item => (item.File, Score: Dot(queryVector, _vectors[item.Key])))
                .Where(hit => hit.Score > 0)
                .OrderByDescending(hit => hit.Score)
                .ThenByDescending(hit => hit.File.Entry.ModifiedUtc).Take(30)
                .Select(hit => new SearchHit(hit.File, (int)(hit.Score * 1000), MatchSource.Semantic)).ToArray();
            if (pending.Length > 0)
            {
                if (_vectors.Count > MaxCachedDocuments)
                    _vectors = _vectors.OrderByDescending(pair => pair.Key.File.ModifiedUtc)
                        .Take(MaxCachedDocuments).ToDictionary();
                Save(key, _vectors, ct);
            }
            return new MeaningResult(new SearchResult(ranked, ranked.Length), candidates.Length);
        }
        finally
        {
            _cacheGate.Release();
        }
    }

    /// <summary>
    /// Loads the model (in Ollama, or the built-in one) ahead of a search, for example when a search window opens, so the first query
    /// after the model was unloaded still gets meaning results within the search's short wait.
    /// </summary>
    public static async Task WarmAsync(string model, CancellationToken ct)
    {
        try { await new MeaningSearch("").EmbedAsync(model.Trim(), ["warm"], EmbedRole.Query, ct).ConfigureAwait(false); }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InvalidDataException
            or System.Text.Json.JsonException or OperationCanceledException or BuiltInModelException) { }
    }

    /// <summary>Returns one unit-length vector per input from the built-in model or the local Ollama model.</summary>
    public async Task<float[][]> EmbedAsync(string model, string[] input, EmbedRole role, CancellationToken ct)
    {
        input = input.Select(text => role == EmbedRole.Query
            ? EmbeddingPrompts.Query(model, text) : EmbeddingPrompts.Document(model, text)).ToArray();
        float[][]? vectors;
        if (BuiltInModel.Is(model))
            vectors = await Task.Run(() => BuiltInModel.Embed(input, ct), ct).ConfigureAwait(false);
        else
            vectors = await EmbedWithOllamaAsync(model, input, ct).ConfigureAwait(false);
        if (vectors == null || vectors.Length != input.Length || vectors.Any(vector =>
                vector is not { Length: > 0 and <= MaxDimensions } || !Normalize(vector)))
            throw new InvalidDataException("임베딩 모델이 유효한 벡터를 반환하지 않았습니다.");
        return vectors;
    }

    private async Task<float[][]?> EmbedWithOllamaAsync(string model, string[] input, CancellationToken ct)
    {
        // Keep the model loaded between searches so typing does not wait for it to load again.
        using var response = await _client.PostAsJsonAsync("api/embed",
            new { model, input, truncate = true, keep_alive = "30m" }, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<EmbeddingResponse>(cancellationToken: ct).ConfigureAwait(false);
        return body?.Embeddings;
    }

    private static bool Normalize(float[] vector)
    {
        float length = MathF.Sqrt(Dot(vector, vector));
        if (!float.IsFinite(length) || length <= 0)
            return false;
        for (int i = 0; i < vector.Length; i++)
            vector[i] /= length;
        return true;
    }

    private static float Dot(float[] left, float[] right)
    {
        float result = 0;
        for (int i = 0; i < left.Length; i++)
            result += left[i] * right[i];
        return result;
    }

    private static string Describe(IndexedFile file, NoteDocument? note)
    {
        string folder = Path.GetFileName(file.Folder);
        return note == null ? $"{file.Name}\n{folder}" :
            $"{file.Name}\n{folder}\n{string.Join(' ', note.Aliases.Take(8))}\n{Prefix(note.Text, 2400)}";
    }

    private static string Prefix(string text, int max) =>
        text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];

    private Dictionary<VectorKey, float[]> Load(string key)
    {
        try
        {
            using var reader = new BinaryReader(File.OpenRead(_cacheFile));
            if (reader.ReadInt32() != CacheVersion || reader.ReadString() != key)
                return [];
            int count = reader.ReadInt32();
            if (count is < 0 or > MaxCachedDocuments)
                return [];
            var result = new Dictionary<VectorKey, float[]>(count);
            for (int i = 0; i < count; i++)
            {
                var entry = new FileEntry(reader.ReadString(), new DateTime(reader.ReadInt64(), DateTimeKind.Utc),
                    new DateTime(reader.ReadInt64(), DateTimeKind.Utc), reader.ReadInt64());
                bool includesBody = reader.ReadBoolean();
                int length = reader.ReadInt32();
                if (length is <= 0 or > MaxDimensions)
                    return [];
                var values = new float[length];
                for (int j = 0; j < length; j++)
                    values[j] = reader.ReadSingle();
                if (!Normalize(values))
                    return [];
                result[new VectorKey(entry, includesBody)] = values;
            }
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    private void Save(string key, Dictionary<VectorKey, float[]> vectors, CancellationToken ct)
    {
        string temporary = _cacheFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cacheFile)!);
            using (var writer = new BinaryWriter(new FileStream(temporary, FileMode.CreateNew)))
            {
                writer.Write(CacheVersion);
                writer.Write(key);
                writer.Write(vectors.Count);
                foreach (var (entry, values) in vectors)
                {
                    ct.ThrowIfCancellationRequested();
                    writer.Write(entry.File.Path);
                    writer.Write(entry.File.ModifiedUtc.Ticks);
                    writer.Write(entry.File.CreatedUtc.Ticks);
                    writer.Write(entry.File.Size);
                    writer.Write(entry.IncludesBody);
                    writer.Write(values.Length);
                    foreach (float value in values)
                        writer.Write(value);
                }
            }
            File.Move(temporary, _cacheFile, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool LooksLikeEmbedding(string name) =>
        new[] { "embed", "bge", "e5", "snowflake", "minilm" }.Any(
            hint => name.Contains(hint, StringComparison.OrdinalIgnoreCase));

    private readonly record struct Candidate(IndexedFile File, NoteDocument? Note)
    {
        public VectorKey Key => new(File.Entry, Note != null);
    }
    private readonly record struct VectorKey(FileEntry File, bool IncludesBody);
    private sealed record ModelList(ModelInfo[]? Models);
    private sealed record ModelInfo(string? Name, string? Digest, long Size,
        [property: JsonPropertyName("remote_host")] string? RemoteHost,
        [property: JsonPropertyName("remote_model")] string? RemoteModel);
    private sealed record EmbeddingResponse(float[][]? Embeddings);
}
