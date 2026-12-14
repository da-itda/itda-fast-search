using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.Tokenizers;

namespace ComfySearch.Core;

/// <summary>A problem with the built-in model that no retry of the same files would fix.</summary>
public sealed class BuiltInModelException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The embedding model the app downloads on request and runs itself, so meaning search works without Ollama:
/// EmbeddingGemma 300M as 8-bit ONNX from onnx-community/embeddinggemma-300m-ONNX, under the Gemma Terms of Use.
/// Measured on 587 documents with 22 paraphrased queries it found more wanted files than bge-m3 (17 vs 16 of 22)
/// and attached far fewer unrelated ones, with task prefixes (see <see cref="EmbeddingPrompts"/>).
/// </summary>
public static class BuiltInModel
{
    /// <summary>The model name saved in settings and passed where an Ollama model name would go.</summary>
    public const string Name = "builtin:embeddinggemma-300m";
    public const string DisplayName = "EmbeddingGemma (앱 안 모델)";
    public const string TermsPage = "https://ai.google.dev/gemma/terms";
    public const string ProhibitedUsePage = "https://ai.google.dev/gemma/prohibited_use_policy";
    // Pinned: a changed file upstream fails the hash check instead of changing results.
    private const string Revision = "5090578d9565bb06545b4552f76e6bc2c93e4a66";
    private const string Source = "https://huggingface.co/onnx-community/embeddinggemma-300m-ONNX/resolve/" + Revision + "/";
    private const string GraphFile = "model_quantized.onnx", TokenizerFile = "tokenizer.model", Marker = "verified";
    // The graph names its weights file; it must keep this name next to it.
    private static readonly ModelFile[] Files =
    [
        new("onnx/model_quantized.onnx", GraphFile, 567_874,
            "172efde319fe1542dc41f31be6154910b05b78f7a861c265c4600eec906bd6d8"),
        new("onnx/model_quantized.onnx_data", "model_quantized.onnx_data", 308_890_624,
            "705626e28e4c23c82ade34566b4197d97f534c12275fa406dfb71e9937d388c0"),
        new("tokenizer.model", TokenizerFile, 4_689_074,
            "1299c11d7cf632ef3b4e11937501358ada021bbdf7c47638d13c0ee982f2e79c")
    ];
    private const string Notice = """
        EmbeddingGemma (embeddinggemma-300m, 8-bit ONNX from onnx-community/embeddinggemma-300m-ONNX)
        Gemma is provided under and subject to the Gemma Terms of Use found at ai.google.dev/gemma/terms
        Use is also subject to the Gemma Prohibited Use Policy: ai.google.dev/gemma/prohibited_use_policy
        """;

    // Pieces are at most 800 characters plus a short head; 512 tokens covers them and matches the measured setup.
    private const int MaxTokens = 512, Bos = 2, Eos = 1, Pad = 0;
    private static readonly TimeSpan IdleUnload = TimeSpan.FromMinutes(10), StallLimit = TimeSpan.FromSeconds(60);
    private static readonly object Gate = new();
    private static Runner? _runner;
    private static Timer? _sweeper;
    private static readonly HttpClient Download = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true, // the source redirects to its file storage
        AutomaticDecompression = DecompressionMethods.None
    })
    {
        Timeout = Timeout.InfiniteTimeSpan, // each read has its own stall limit
        DefaultRequestHeaders = { { "User-Agent", "ComfySearch" } }
    };

    /// <summary>Where the files live. Apps set this to their data folder; tests use COMFY_SEARCH_MODEL_DIR.</summary>
    public static string Folder { get; set; } = Environment.GetEnvironmentVariable("COMFY_SEARCH_MODEL_DIR") is { Length: > 0 } dir
        ? dir
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ComfySearch", "models",
            "embeddinggemma-300m-q8");

    public static long DownloadSize { get; } = Files.Sum(file => file.Size);

    /// <summary>The version part of vector keys; a different file set builds the vectors again.</summary>
    public static string Digest => Revision[..12];

    /// <summary>
    /// False where ONNX Runtime ships no native library: Intel Macs (osx-x64). Apps hide the download there.
    /// </summary>
    public static bool IsSupported { get; } =
        !(OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.X64) &&
        RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    public static bool Is(string? model) => string.Equals(model?.Trim(), Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when every file was downloaded and checked. Sizes are checked here; hashes when downloading.</summary>
    public static bool IsInstalled
    {
        get
        {
            try
            {
                return File.ReadAllText(Path.Combine(Folder, Marker)).Trim() == Revision && Files.All(file =>
                    new FileInfo(Path.Combine(Folder, file.Local)) is { Exists: true } info && info.Length == file.Size);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Downloads the files that are missing, continuing a partial download, and checks each one's SHA-256.
    /// Reports bytes done of <see cref="DownloadSize"/>. Network failures are HttpRequestException; a stalled
    /// connection is IOException and a file that fails its check InvalidDataException, both with a message to show.
    /// </summary>
    public static async Task DownloadAsync(IProgress<long>? progress, CancellationToken ct)
    {
        string folder = Folder;
        Directory.CreateDirectory(folder);
        File.Delete(Path.Combine(folder, Marker));
        long done = 0;
        foreach (var file in Files)
        {
            string target = Path.Combine(folder, file.Local);
            if (new FileInfo(target) is { Exists: true } existing && existing.Length == file.Size &&
                await HashAsync(target, ct).ConfigureAwait(false) == file.Sha256)
            {
                progress?.Report(done += file.Size);
                continue;
            }
            string part = target + ".part";
            await FetchAsync(file, part, done, progress, ct).ConfigureAwait(false);
            if (new FileInfo(part).Length != file.Size || await HashAsync(part, ct).ConfigureAwait(false) != file.Sha256)
            {
                File.Delete(part);
                throw new InvalidDataException("받은 모델 파일이 원본과 다릅니다. 다시 받아 주세요.");
            }
            File.Move(part, target, overwrite: true);
            progress?.Report(done += file.Size);
        }
        await File.WriteAllTextAsync(Path.Combine(folder, "NOTICE.txt"), Notice + Environment.NewLine, ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(folder, Marker), Revision, ct).ConfigureAwait(false);
    }

    /// <summary>Removes the downloaded files. Returns false when a file is in use or cannot be deleted.</summary>
    public static bool Remove()
    {
        Unload();
        try
        {
            if (Directory.Exists(Folder))
                Directory.Delete(Folder, recursive: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task FetchAsync(ModelFile file, string part, long before, IProgress<long>? progress, CancellationToken ct)
    {
        long have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have >= file.Size)
            have = 0;
        using var request = new HttpRequestMessage(HttpMethod.Get, Source + file.Remote);
        if (have > 0)
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
        using var response = await Download.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("모델을 안전한 연결로 받을 수 없습니다.");
        if (response.StatusCode != HttpStatusCode.PartialContent)
            have = 0;
        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write,
            FileShare.None, 1 << 16, useAsync: true);
        var buffer = new byte[1 << 20];
        long written = have, reported = 0;
        while (true)
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(StallLimit);
            int read;
            try { read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException("모델을 받는 연결이 멈췄습니다. 다시 받으면 이어서 받습니다.");
            }
            if (read == 0)
                break;
            if ((written += read) > file.Size)
                throw new InvalidDataException("받은 모델 파일이 원본과 다릅니다. 다시 받아 주세요.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            if (written - reported >= 1 << 22)
                progress?.Report(before + (reported = written));
        }
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
    }

    /// <summary>Returns one unit-length vector per input. Inputs already carry their task prefix.</summary>
    internal static float[][] Embed(string[] input, CancellationToken ct)
    {
        var runner = Acquire();
        try
        {
            var vectors = new float[input.Length][];
            // Similar lengths together keep padding small.
            var order = Enumerable.Range(0, input.Length).Select(i => (Index: i, Ids: runner.Tokens(input[i])))
                .OrderBy(item => item.Ids.Length).ToArray();
            foreach (var batch in order.Chunk(8))
            {
                ct.ThrowIfCancellationRequested();
                float[][] result = runner.Run(batch.Select(item => item.Ids).ToArray());
                for (int i = 0; i < batch.Length; i++)
                    vectors[batch[i].Index] = result[i];
            }
            return vectors;
        }
        catch (OnnxRuntimeException error)
        {
            throw new BuiltInModelException("앱 안 AI 모델을 실행할 수 없습니다. 모델을 다시 받아 보세요.", error);
        }
        finally
        {
            Release(runner);
        }
    }

    private static Runner Acquire()
    {
        lock (Gate)
        {
            if (_runner == null)
            {
                if (!IsSupported)
                    throw new BuiltInModelException("이 컴퓨터에서는 앱 안 AI 모델을 쓸 수 없습니다.");
                if (!IsInstalled)
                    throw new BuiltInModelException("앱 안 AI 모델을 아직 받지 않았습니다. 설정에서 받을 수 있습니다.");
                try { _runner = new Runner(Folder); }
                // A missing or unloadable native library surfaces as one of the last four.
                catch (Exception error) when (error is OnnxRuntimeException or IOException or InvalidDataException or ArgumentException
                    or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or TypeInitializationException)
                {
                    throw new BuiltInModelException("앱 안 AI 모델을 불러올 수 없습니다. 모델을 다시 받아 보세요.", error);
                }
                _sweeper ??= new Timer(_ => Sweep(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
            }
            _runner.Users++;
            return _runner;
        }
    }

    private static void Release(Runner runner)
    {
        lock (Gate)
        {
            runner.Users--;
            runner.LastUsed = DateTime.UtcNow;
            if (runner.Users == 0 && runner.Retired)
                runner.Dispose();
        }
    }

    // The loaded model holds several hundred MB; an app that idles in the tray gives it back.
    private static void Sweep()
    {
        lock (Gate)
        {
            if (_runner is { Users: 0 } runner && DateTime.UtcNow - runner.LastUsed > IdleUnload)
                Unload();
        }
    }

    private static void Unload()
    {
        lock (Gate)
        {
            if (_runner is { } runner)
            {
                runner.Retired = true;
                if (runner.Users == 0)
                    runner.Dispose();
                _runner = null;
            }
            _sweeper?.Dispose();
            _sweeper = null;
        }
    }

    private sealed class Runner : IDisposable
    {
        private readonly InferenceSession _session;
        private readonly SentencePieceTokenizer _tokenizer;
        public int Users;
        public bool Retired;
        public DateTime LastUsed = DateTime.UtcNow;

        public Runner(string folder)
        {
            using (var model = File.OpenRead(Path.Combine(folder, TokenizerFile)))
                _tokenizer = SentencePieceTokenizer.Create(model, false, false);
            // At most 4 threads: preparing documents runs for minutes in the background while the computer is in use,
            // and more threads were no faster (Windows, 16 logical cores: 4 and 8 alike, 16 slower; Mac M5 Pro: 4 and 7
            // alike, 10 slower). The memory arena peaks alike (about 1.6 GB while the model loads) but keeps 1.6 GB after
            // a run instead of 450 MB on Windows, where the app stays open; on a Mac, where each search starts a new
            // engine, the arena lowered the peak by about 900 MB (measured 2026-12-14).
            using var options = new SessionOptions
            {
                IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                EnableCpuMemArena = OperatingSystem.IsMacOS()
            };
            _session = new InferenceSession(Path.Combine(folder, GraphFile), options);
        }

        /// <summary>Token ids with the begin and end markers, cut to the model input length.</summary>
        public long[] Tokens(string text)
        {
            var body = _tokenizer.EncodeToIds(text, considerPreTokenization: true, considerNormalization: true);
            int count = Math.Min(body.Count, MaxTokens - 2);
            var ids = new long[count + 2];
            ids[0] = Bos;
            for (int i = 0; i < count; i++)
                ids[i + 1] = body[i];
            ids[^1] = Eos;
            return ids;
        }

        public float[][] Run(long[][] batch)
        {
            int width = batch.Max(ids => ids.Length);
            var ids = new long[batch.Length * width];
            var mask = new long[batch.Length * width];
            for (int row = 0; row < batch.Length; row++)
            {
                for (int i = 0; i < batch[row].Length; i++)
                {
                    ids[row * width + i] = batch[row][i];
                    mask[row * width + i] = 1;
                }
                for (int i = batch[row].Length; i < width; i++)
                    ids[row * width + i] = Pad;
            }
            long[] shape = [batch.Length, width];
            using var idsValue = OrtValue.CreateTensorValueFromMemory(ids, shape);
            using var maskValue = OrtValue.CreateTensorValueFromMemory(mask, shape);
            using var run = new RunOptions();
            using var outputs = _session.Run(run, new Dictionary<string, OrtValue>
            {
                ["input_ids"] = idsValue, ["attention_mask"] = maskValue
            }, ["sentence_embedding"]);
            var flat = outputs[0].GetTensorDataAsSpan<float>();
            int dims = flat.Length / batch.Length;
            var vectors = new float[batch.Length][];
            for (int row = 0; row < batch.Length; row++)
                vectors[row] = flat.Slice(row * dims, dims).ToArray();
            return vectors;
        }

        public void Dispose() => _session.Dispose();
    }

    private sealed record ModelFile(string Remote, string Local, long Size, string Sha256);
}

/// <summary>
/// Task prefixes some embedding models need. EmbeddingGemma without them found fewer wanted files than bge-m3
/// (14 vs 16 of 22) and attached unrelated files to most queries; with them it found 17 and rarely did.
/// </summary>
public static class EmbeddingPrompts
{
    /// <summary>Added to the vector key, so a change of prefixes builds the vectors again.</summary>
    public static string Tag(string model) => IsGemma(model) ? "#p1" : "";

    public static string Query(string model, string text) => IsGemma(model) ? "task: search result | query: " + text : text;

    public static string Document(string model, string text) => IsGemma(model) ? "title: none | text: " + text : text;

    private static bool IsGemma(string model) => BuiltInModel.Is(model) ||
        model.Contains("embeddinggemma", StringComparison.OrdinalIgnoreCase);
}
