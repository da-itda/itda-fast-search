using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ComfySearch.Core;

// Meaning search over the whole index. Each indexed body is embedded once, in pieces, after content indexing;
// a search embeds only the query and compares it with every stored piece.
public sealed partial class ContentCatalog
{
    // Pieces keep a match deep inside a long document visible. Long documents contribute their first pieces only.
    private const int PieceChars = 800, MaxPieces = 30, PiecesPerRequest = 16, FilesPerWrite = 8, PendingPage = 512;
    // Files found only by meaning: a few, and only those close to the best one. Tuned with bge-m3.
    // This finds files, so a wanted file in the list matters more than a few unrelated ones below the word matches.
    // Measured on 587 documents with 22 paraphrased queries: 5 results within 0.08 of the best found 16 (bge-m3);
    // 8 within 0.15 found 18 (embeddinggemma with task prefixes: 19); more than 8 added almost nothing.
    private const int MaxMeaningHits = 8, MeaningCandidates = 200;
    private const float MeaningMargin = 0.15f, MeaningFloor = 0.35f;
    private static readonly TimeSpan QueryBudget = TimeSpan.FromSeconds(1.5);
    // Once word matches are on screen, meaning matches may arrive later: a CPU-only Ollama took about 4 s per batch
    // while preparing documents and 1.3 s to load the model (measured on Windows, 2026-12-14).
    private static readonly TimeSpan StreamedBudget = TimeSpan.FromSeconds(8), WordsGrace = TimeSpan.FromMilliseconds(250);
    private const string OllamaUnavailable = "Ollama에 연결할 수 없습니다. Ollama를 실행하면 AI 색인을 이어서 만듭니다.";
    private const string ModelMissing = "로컬 Ollama에서 모델을 찾을 수 없습니다.";
    private const string BuiltInMissing = "앱 안 AI 모델을 아직 받지 않았습니다. 설정에서 받을 수 있습니다.";
    private const string BuiltInUnsupported = "이 컴퓨터에서는 앱 안 AI 모델을 쓸 수 없습니다.";

    private const string VectorSchema = """
        CREATE TABLE IF NOT EXISTS vectors(
            id INTEGER PRIMARY KEY, file_id INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
            piece INTEGER NOT NULL, data BLOB NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS vectors_file ON vectors(file_id, piece);
        CREATE TRIGGER IF NOT EXISTS chunks_vectors_remove AFTER DELETE ON chunks BEGIN
            DELETE FROM vectors WHERE file_id = old.file_id;
        END;
        """;

    /// <summary>
    /// Embeds indexed text that has no vectors yet, newest files first, with the built-in model or a local Ollama model.
    /// Content indexing may run at the same time. Returns false when another process is already embedding.
    /// </summary>
    public async Task<bool> EmbedAsync(CatalogScope scope, string model, CancellationToken ct)
    {
        scope = scope.Normalize();
        if (!File.Exists(_path) || string.IsNullOrWhiteSpace(model))
            return true;
        FileStream lease;
        try
        {
            lease = new FileStream(_path + ".vectors.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 33 or 35)
        {
            return false;
        }

        using (lease)
        using (var db = Open(writer: true)!)
        {
            var meaning = new MeaningSearch(_path + ".meaning");
            try
            {
                LocalEmbeddingModel? selected;
                if (BuiltInModel.Is(model))
                {
                    if (!BuiltInModel.IsSupported || !BuiltInModel.IsInstalled)
                    {
                        Set(db, "vector_problem", BuiltInModel.IsSupported ? BuiltInMissing : BuiltInUnsupported);
                        return true;
                    }
                    selected = new LocalEmbeddingModel(BuiltInModel.Name, BuiltInModel.Digest);
                }
                else if ((selected = (await meaning.GetLocalModelsAsync(ct).ConfigureAwait(false)).FirstOrDefault(item =>
                    SameModel(item.Name, model))) == null)
                {
                    Set(db, "vector_problem", $"{ModelMissing} ({model.Trim()})");
                    return true;
                }
                string key = selected.Name + "@" + selected.Digest + EmbeddingPrompts.Tag(selected.Name);
                using (var tx = db.BeginTransaction())
                {
                    if (Get(db, "vector_model", tx) != key)
                    {
                        Execute(db, "DELETE FROM vectors", tx);
                        Set(db, "vector_model", key, tx);
                    }
                    Set(db, "vector_problem", "", tx);
                    tx.Commit();
                }

                while (true)
                {
                    var pending = PendingVectors(db, scope, ct);
                    if (pending.Count == 0)
                        return true;
                    foreach (var batch in pending.Chunk(FilesPerWrite))
                        await EmbedFilesAsync(db, meaning, selected.Name, batch, ct).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (!ct.IsCancellationRequested &&
                error is HttpRequestException or JsonException or TaskCanceledException)
            {
                Set(db, "vector_problem", OllamaUnavailable);
                return true;
            }
            catch (BuiltInModelException error) when (!ct.IsCancellationRequested)
            {
                Set(db, "vector_problem", error.Message);
                return true;
            }
            catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
            {
                // Content indexing kept the database busy; the next refresh continues.
                return false;
            }
        }
    }

    private static List<(long Id, string Path)> PendingVectors(SqliteConnection db, CatalogScope scope, CancellationToken ct)
    {
        using var command = Command(db, """
            SELECT f.id, f.path FROM files f
            WHERE f.state IN (1,2,6) AND EXISTS (SELECT 1 FROM chunks c WHERE c.file_id = f.id)
            AND NOT EXISTS (SELECT 1 FROM vectors v WHERE v.file_id = f.id) AND
            """ + ScopeFilter(scope, "f.") + " ORDER BY f.modified DESC LIMIT $page", null, ("$page", PendingPage));
        BindScope(command, scope);
        var files = new List<(long, string)>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            files.Add((rows.GetInt64(0), rows.GetString(1)));
        }
        return files;
    }

    private static async Task EmbedFilesAsync(SqliteConnection db, MeaningSearch meaning, string model,
        (long Id, string Path)[] files, CancellationToken ct)
    {
        var bodies = files.Select(file => ReadBody(db, file.Id)).ToArray();
        var pieces = new List<(int File, string Text)>();
        for (int i = 0; i < files.Length; i++)
            pieces.AddRange(Pieces(files[i].Path, bodies[i]).Select(text => (i, text)));

        var vectors = new float[pieces.Count][];
        var failed = new bool[files.Length];
        // The built-in model groups pieces of similar length itself; given all of them it pads far less.
        int perRequest = BuiltInModel.Is(model) ? Math.Max(1, pieces.Count) : PiecesPerRequest;
        for (int start = 0; start < pieces.Count; start += perRequest)
        {
            var part = pieces.Skip(start).Take(perRequest).ToArray();
            try
            {
                var result = await meaning.EmbedAsync(model, part.Select(item => item.Text).ToArray(), EmbedRole.Document, ct).ConfigureAwait(false);
                for (int i = 0; i < part.Length; i++)
                    vectors[start + i] = result[i];
            }
            catch (InvalidDataException)
            {
                foreach (var item in part)
                    failed[item.File] = true;
            }
        }

        // Content indexing in another process may hold the write lock while it reads a large file.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Write();
                return;
            }
            catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6 && attempt < 120)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }

        void Write()
        {
            using var tx = db.BeginTransaction();
            using var add = Command(db, "INSERT OR REPLACE INTO vectors(file_id, piece, data) VALUES($file, $piece, $data)", tx,
                ("$file", 0L), ("$piece", 0), ("$data", Array.Empty<byte>()));
            for (int i = 0; i < files.Length; i++)
            {
                // Indexing may have replaced the text while it was being embedded; keep only vectors for the current text.
                if (ReadBody(db, files[i].Id, tx) != bodies[i])
                    continue;
                add.Parameters["$file"].Value = files[i].Id;
                if (failed[i])
                {
                    // An empty row marks the file as tried, so it is not sent again until its text changes.
                    add.Parameters["$piece"].Value = -1;
                    add.Parameters["$data"].Value = Array.Empty<byte>();
                    add.ExecuteNonQuery();
                    continue;
                }
                int piece = 0;
                for (int j = 0; j < pieces.Count; j++)
                {
                    if (pieces[j].File != i) continue;
                    add.Parameters["$piece"].Value = piece++;
                    add.Parameters["$data"].Value = Quantize(vectors[j]);
                    add.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }
    }

    private static string ReadBody(SqliteConnection db, long file, SqliteTransaction? tx = null)
    {
        using var command = Command(db, "SELECT text FROM chunks WHERE file_id = $file ORDER BY position", tx,
            ("$file", file));
        var body = new StringBuilder();
        bool space = false;
        using var rows = command.ExecuteReader();
        while (rows.Read() && body.Length < PieceChars * MaxPieces)
        {
            foreach (char c in rows.GetString(0))
            {
                if (char.IsWhiteSpace(c)) { space = body.Length > 0; continue; }
                if (space) { body.Append(' '); space = false; }
                body.Append(c);
                if (body.Length >= PieceChars * MaxPieces) break;
            }
            space = body.Length > 0;
        }
        return body.ToString();
    }

    internal static IEnumerable<string> Pieces(string path, string body)
    {
        string head = $"{Path.GetFileName(path)}\n{Path.GetFileName(Path.GetDirectoryName(path))}\n";
        if (body.Length == 0)
        {
            yield return head;
            yield break;
        }
        for (int start = 0; start < body.Length && start < PieceChars * MaxPieces;)
        {
            int end = Math.Min(body.Length, start + PieceChars);
            if (end < body.Length && char.IsHighSurrogate(body[end - 1]))
                end--;
            yield return head + body[start..end];
            start = end;
        }
    }

    private static byte[] Quantize(float[] vector)
    {
        var data = new byte[vector.Length];
        for (int i = 0; i < vector.Length; i++)
            data[i] = unchecked((byte)(sbyte)Math.Clamp((int)MathF.Round(vector[i] * 127f), -127, 127));
        return data;
    }

    private static bool SameModel(string installed, string wanted)
    {
        wanted = wanted.Trim();
        return installed.Equals(wanted, StringComparison.OrdinalIgnoreCase) ||
            installed.Equals(wanted + ":latest", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasVectors(SqliteConnection db, SqliteTransaction? tx = null) =>
        Scalar(db, "SELECT 1 FROM sqlite_master WHERE name = 'vectors'", tx) != null;

    /// <summary>The query text for meaning search, or null when the words are too short or only initials.</summary>
    private static string? MeaningQuery(SearchQuestion question)
    {
        var words = question.Terms.Select(group => group[0]).ToArray();
        if (words.Length == 0 || words.All(SearchText.IsInitials))
            return null;
        string query = string.Join(' ', words);
        return query.Count(c => !char.IsWhiteSpace(c)) >= 2 ? query : null;
    }

    /// <summary>Starts embedding the query. It keeps running after a search gives up, so the model is ready next time.</summary>
    private Task<float[]>? StartQueryVector(SqliteConnection db, SqliteTransaction tx, string? model, SearchQuestion question)
    {
        if (string.IsNullOrWhiteSpace(model) || MeaningQuery(question) is not string query || !HasVectors(db, tx))
            return null;
        // Vectors from another model, or made with other task prefixes, would compare meaninglessly.
        if (Get(db, "vector_model", tx) is not string built || !SameModel(built[..Math.Max(0, built.LastIndexOf('@'))], model) ||
            built[(built.LastIndexOf('@') + 1)..] is var version && EmbeddingPrompts.Tag(model) is var tag &&
            (tag.Length > 0 ? !version.EndsWith(tag, StringComparison.Ordinal) : version.Contains('#')))
            return null;
        var meaning = new MeaningSearch(_path + ".meaning");
        var task = Task.Run(async () => (await meaning.EmbedAsync(model.Trim(), [query], EmbedRole.Query, CancellationToken.None))[0]);
        // A search that falls back to keywords never reads the failure.
        _ = task.ContinueWith(done => _ = done.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return task;
    }

    private static async Task<float[]?> AwaitQueryVector(Task<float[]>? pending, DateTime started, TimeSpan budget,
        CancellationToken ct)
    {
        if (pending == null)
            return null;
        var remaining = budget - (DateTime.UtcNow - started);
        if (remaining > TimeSpan.Zero)
            await Task.WhenAny(pending, Task.Delay(remaining, ct)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return pending.IsCompletedSuccessfully ? pending.Result : null;
    }

    /// <summary>Best similarity per file, highest first, over every stored piece in scope.</summary>
    private static List<(string Path, float Score)> ScoreVectors(SqliteConnection db, SqliteTransaction tx,
        CatalogScope scope, float[] query, CancellationToken ct)
    {
        var target = MemoryMarshal.Cast<byte, sbyte>(Quantize(query)).ToArray();
        using var command = Command(db, """
            SELECT f.path, v.data FROM vectors v JOIN files f ON f.id = v.file_id
            WHERE length(v.data) = $dims AND f.state IN (1,2,6) AND
            """ + ScopeFilter(scope, "f."), tx, ("$dims", target.Length));
        BindScope(command, scope);
        var best = new Dictionary<string, float>(StringComparer.Ordinal);
        var buffer = new byte[target.Length];
        int read = 0;
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            if ((++read & 1023) == 0)
                ct.ThrowIfCancellationRequested();
            rows.GetBytes(1, 0, buffer, 0, buffer.Length);
            var piece = MemoryMarshal.Cast<byte, sbyte>(buffer);
            int sum = 0;
            for (int i = 0; i < piece.Length; i++)
                sum += piece[i] * target[i];
            float score = sum / (127f * 127f);
            string path = rows.GetString(0);
            if (!best.TryGetValue(path, out float previous) || score > previous)
                best[path] = score;
        }
        return best.Select(pair => (pair.Key, pair.Value)).OrderByDescending(pair => pair.Value).ToList();
    }

    /// <summary>Files close in meaning that the keyword search did not list, within the question's filters.</summary>
    private static List<SearchHit> MeaningHits(List<(string Path, float Score)> scored, SearchResult keywords,
        SearchQuestion question, Func<string, IndexedFile?> find)
    {
        var listed = keywords.Hits.Select(hit => hit.File.Path).ToHashSet(StringComparer.Ordinal);
        var hits = new List<SearchHit>();
        float? top = null;
        foreach (var (path, score) in scored.Take(MeaningCandidates))
        {
            if (score < MeaningFloor || top is float first && score < first - MeaningMargin || hits.Count >= MaxMeaningHits)
                break;
            if (find(path) is not IndexedFile file || !FileSearch.InScope(file, question, question.Folder))
                continue;
            top ??= score;
            if (!listed.Contains(path))
                hits.Add(new SearchHit(file, (int)(score * 1000), MatchSource.Semantic));
        }
        return hits;
    }
}
