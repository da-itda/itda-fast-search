using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ComfySearch.Core;

const string usage = """
    comfy-search search --root <folder> [--root <folder> ...] [--cache <folder>] [--model <name>] [--open-first] -- <query>
    comfy-search serve  --root <folder> [--root <folder> ...] [--cache <folder>]
    comfy-search catalog-index <database> <scope.json> [--report] [--model <name>]
    comfy-search catalog-embed <database> <scope.json> <model>
    comfy-search meaning-warm <model>
    comfy-search model-status | model-download | model-remove
      The built-in model (name: builtin:embeddinggemma-300m), under the Gemma Terms of Use.
      Its folder is COMFY_SEARCH_MODEL_DIR when set. model-download prints bytes done to standard error.
    comfy-search catalog-adopt <database> <legacy-database>
    comfy-search catalog-status <database> <scope.json> [--details]
    comfy-search catalog-search <database> <scope.json> <query> [model [--stream]]
    comfy-search catalog-estimate <database> <scope.json>
    comfy-search catalog-open <database> <file>
    comfy-search catalog-related <database> <scope.json> <file>
    comfy-search catalog-spotlight <database> <scope.json> <folders-json> <after-id> [generation]
    comfy-search catalog-spotlight-contains <database> <scope.json> <folders-json> <file>
    """;

Console.InputEncoding = Encoding.UTF8;
Console.OutputEncoding = new UTF8Encoding(false);
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
};

if (args is [] or ["--help"])
{
    Console.WriteLine(usage);
    return 0;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancellation.Cancel();
};
var ct = cancellation.Token;

try
{
    switch (args)
    {
        case ["model-status"]:
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Name = BuiltInModel.Name, Supported = BuiltInModel.IsSupported, Installed = BuiltInModel.IsInstalled, BuiltInModel.Folder, BuiltInModel.DownloadSize,
                Terms = BuiltInModel.TermsPage, ProhibitedUse = BuiltInModel.ProhibitedUsePage
            }, json));
            return 0;
        case ["model-download"]:
            await BuiltInModel.DownloadAsync(new Progress<long>(done => Console.Error.WriteLine(done)), ct);
            Console.WriteLine(JsonSerializer.Serialize(BuiltInModel.IsInstalled, json));
            return 0;
        case ["model-remove"]:
            Console.WriteLine(JsonSerializer.Serialize(BuiltInModel.Remove(), json));
            return 0;
    }
    if (args is ["meaning-warm", var warmModel])
    {
        await MeaningSearch.WarmAsync(warmModel, ct);
        return 0;
    }
    if (args.Length >= 3 && args[0].StartsWith("catalog-", StringComparison.Ordinal))
    {
        var catalog = new ContentCatalog(AbsolutePath(args[1]));
        string configuration = AbsolutePath(args[2]);
        switch (args[0])
        {
            case "catalog-estimate" when args.Length == 3:
                var estimate = catalog.Estimate(ContentCatalog.ReadScope(configuration), ct);
                Console.WriteLine(JsonSerializer.Serialize(CatalogLanguage.Translate(estimate), json));
                return 0;
            case "catalog-open" when args.Length == 3:
                catalog.RecordOpen(configuration);
                return 0;
            case "catalog-adopt" when args.Length == 3:
                Console.WriteLine(JsonSerializer.Serialize(catalog.AdoptLegacyCatalog(configuration), json));
                return 0;
            case "catalog-index" when args.Length == 3 || args is [_, _, _, "--report"] or [_, _, _, "--model", _] or
                [_, _, _, "--report", "--model", _]:
                bool scanned = catalog.Run(configuration, ct);
                if (args.Contains("--report")) Console.WriteLine(JsonSerializer.Serialize(scanned, json));
                // Meaning vectors follow the content, after the index lock is released.
                if (scanned && args[^2] == "--model")
                    await catalog.EmbedAsync(ContentCatalog.ReadScope(configuration), args[^1], ct);
                return 0;
            case "catalog-embed" when args.Length == 4:
                bool embedded = await catalog.EmbedAsync(ContentCatalog.ReadScope(configuration), args[3], ct);
                Console.WriteLine(JsonSerializer.Serialize(embedded, json));
                return 0;
            case "catalog-status" when args.Length == 3 || args is [_, _, _, "--details"]:
                var status = catalog.Status(ContentCatalog.ReadScope(configuration), args.Length == 4);
                Console.WriteLine(JsonSerializer.Serialize(CatalogLanguage.Translate(status), json));
                return 0;
            case "catalog-search" when args.Length is 4 or 5 || args is [_, _, _, _, _, "--stream"]:
                // With --stream, word matches may come first on their own line; the last line is always the full answer.
                string? selectedModel = args.Length >= 5 ? args[4] : null;
                void Write(MeaningResult found) => Console.WriteLine(JsonSerializer.Serialize(CatalogLanguage.Translate(
                    SearchSession.ToResponse(1, found.Result, selectedModel == null ? null : found.DocumentsCompared)), json));
                Write(await catalog.SearchAsync(ContentCatalog.ReadScope(configuration), args[3], selectedModel, ct,
                    args.Length == 6 ? Write : null));
                return 0;
            case "catalog-related" when args.Length == 4:
                var related = catalog.Related(ContentCatalog.ReadScope(configuration), AbsolutePath(args[3]), ct);
                Console.WriteLine(JsonSerializer.Serialize(related, json));
                return 0;
            case "catalog-spotlight" when args.Length is 5 or 6 && long.TryParse(args[4], out long after) && after >= 0:
                var documents = catalog.ExportSpotlight(ContentCatalog.ReadScope(configuration),
                    JsonSerializer.Deserialize<string[]>(args[3], json) ?? [], args.Length == 6 ? args[5] : null, after, ct);
                Console.WriteLine(JsonSerializer.Serialize(documents, json));
                return 0;
            case "catalog-spotlight-contains" when args.Length == 5:
                bool contains = catalog.ContainsSpotlightDocument(ContentCatalog.ReadScope(configuration),
                    JsonSerializer.Deserialize<string[]>(args[3], json) ?? [], AbsolutePath(args[4]));
                Console.WriteLine(JsonSerializer.Serialize(contains, json));
                return 0;
            default:
                throw new ArgumentException(usage);
        }
    }

    if (args[0] is not ("search" or "serve"))
        throw new ArgumentException(usage);

    bool serve = args[0] == "serve";
    var roots = new List<string>();
    string? cache = null;
    string? model = null;
    string? query = null;
    bool openFirst = false;
    for (int i = 1; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--root" when i + 1 < args.Length:
                roots.Add(AbsolutePath(args[++i]));
                break;
            case "--cache" when cache == null && i + 1 < args.Length:
                cache = AbsolutePath(args[++i]);
                break;
            case "--model" when !serve && model == null && i + 1 < args.Length:
                model = args[++i];
                break;
            case "--open-first" when !serve && !openFirst:
                openFirst = true;
                break;
            case "--" when !serve && i + 2 == args.Length:
                query = args[++i];
                break;
            default:
                throw new ArgumentException(usage);
        }
    }

    if (roots.Count == 0)
        throw new ArgumentException("검색할 폴더를 --root로 지정하세요.");
    if (!serve && string.IsNullOrWhiteSpace(query))
        throw new ArgumentException("검색어를 입력하세요.");

    cache ??= DefaultCache();
    string[] normalizedRoots = SearchFolders.Normalize(roots);
    foreach (string root in normalizedRoots)
    {
        if (SearchFolders.Contains(cache, root))
            throw new ArgumentException("검색 폴더를 색인 저장 폴더 안에 둘 수 없습니다.");
        try
        {
            // Verify that the entry point can be listed before the recursive scan skips inaccessible children.
            using var entries = Directory.EnumerateFileSystemEntries(root).GetEnumerator();
            entries.MoveNext();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"검색 폴더를 열 수 없습니다. 폴더 경로와 접근 권한을 확인하세요. ({root})", error);
        }
    }

    await using var session = new SearchSession(SearchFolders.IndexRoots(normalizedRoots), cache, ct);
    if (serve)
    {
        CancellationTokenSource? active = null;
        Task response = Task.CompletedTask;
        try
        {
            while (await Console.In.ReadLineAsync(ct) is { } line)
            {
                // Keep reading while a search runs, so newer input can supersede expensive work.
                active?.Cancel();
                await response;
                active?.Dispose();
                active = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var searchToken = active.Token;
                string requestLine = line;
                response = Task.Run(() => RespondAsync(session, requestLine, searchToken));
            }
            await response;
        }
        finally
        {
            if (active != null)
            {
                active.Cancel();
                try { await response; }
                finally { active.Dispose(); }
            }
        }
        return 0;
    }

    SearchResponse result = await session.SearchAsync(new SearchRequest(1, query, model), ct);
    if (!openFirst)
    {
        Console.WriteLine(JsonSerializer.Serialize(result, json));
        return 0;
    }
    if (result.Hits is not [{ } first, ..])
    {
        Console.Error.WriteLine("검색 결과가 없습니다.");
        return 3;
    }

    var open = new ProcessStartInfo(first.Path) { UseShellExecute = true };
    if (OperatingSystem.IsMacOS())
    {
        open = new ProcessStartInfo("/usr/bin/open");
        open.ArgumentList.Add(first.Path);
    }
    using var opener = Process.Start(open);
    if (OperatingSystem.IsMacOS() && opener != null)
    {
        await opener.WaitForExitAsync(ct);
        return opener.ExitCode;
    }
    return 0;
}
catch (OperationCanceledException) when (ct.IsCancellationRequested)
{
    return 130;
}
catch (Exception error) when (IsUserError(error) || error is Win32Exception)
{
    Console.Error.WriteLine(CatalogLanguage.Translate(error.Message));
    return 2;
}

static string DefaultCache() => OperatingSystem.IsMacOS()
    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", "ComfySearch")
    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ComfySearch.Cli");

static string AbsolutePath(string path) => Path.IsPathFullyQualified(path)
    ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))
    : throw new ArgumentException($"절대 경로를 지정하세요. ({path})");

static bool IsUserError(Exception error) => error is
    IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException or
    HttpRequestException or Microsoft.Data.Sqlite.SqliteException or BuiltInModelException;

async Task RespondAsync(SearchSession session, string line, CancellationToken ct)
{
    SearchRequest? request = null;
    SearchResponse response;
    try
    {
        request = JsonSerializer.Deserialize<SearchRequest>(line, json);
        if (string.IsNullOrWhiteSpace(request?.Query))
            throw new ArgumentException("검색어를 입력하세요.");
        response = await session.SearchAsync(request, ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
        response = new SearchResponse(request?.Id ?? 0, Error: "이전 검색을 취소했습니다.");
    }
    catch (Exception error) when (IsUserError(error))
    {
        response = new SearchResponse(request?.Id ?? 0, Error: error.Message);
    }
    Console.WriteLine(JsonSerializer.Serialize(response, json));
}
