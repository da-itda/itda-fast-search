namespace ComfySearch.Core;

public sealed record FullContentRule(string Folder, string[] Extensions);

public sealed record CatalogOptions(
    bool SkipGenerated = true, string[]? RestoredRoots = null, FullContentRule[]? Full = null,
    int PreviewBytes = 65536, int PdfPages = 5, long CsvMaxBytes = 10 * 1024 * 1024,
    bool PhotoDates = false, ExclusionGroup[]? NameExclusions = null, bool Pause = false)
{
    public static string[] DefaultPreviewExtensions => [".pdf", ".docx", ".md", ".markdown", ".txt"];
    public static bool IsPreviewFormat(string extension) => BodyFileFormats.Standard.Includes(extension);
    public static bool IsFullFormat(string extension) => IsPreviewFormat(extension) ||
        extension is ".log" or ".jsonl" or ".json" or ".yaml" or ".yml" or ".org" or ".rst";

    internal CatalogOptions Normalize() => this with
    {
        RestoredRoots = SearchFolders.Normalize(RestoredRoots ?? []).Order(StringComparer.Ordinal).ToArray(),
        Full = (Full ?? []).Where(rule => Path.IsPathFullyQualified(rule.Folder))
            .Select(rule => new FullContentRule(Path.TrimEndingDirectorySeparator(Path.GetFullPath(rule.Folder)),
                NormalizeExtensions(rule.Extensions).Where(IsFullFormat).ToArray()))
            .Where(rule => rule.Extensions.Length > 0).OrderBy(rule => rule.Folder, StringComparer.Ordinal).ToArray(),
        PreviewBytes = Math.Clamp(PreviewBytes, 1, 65536), PdfPages = Math.Clamp(PdfPages, 1, 5),
        CsvMaxBytes = Math.Max(0, CsvMaxBytes)
    };

    internal static IEnumerable<string> NormalizeExtensions(IEnumerable<string> values) => values
        .Select(value => "." + value.Trim().TrimStart('.').ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal);

    internal int Mode(string path, string extension, long bytes, string[] preview)
    {
        if (Full?.Any(rule => SearchFolders.Contains(rule.Folder, path) && rule.Extensions.Contains(extension)) == true)
            return 2;
        if (PhotoDates && extension is ".jpg" or ".jpeg" or ".heic" or ".heif")
            return 3;
        return preview.Contains(extension) && (extension is not (".csv" or ".tsv") || bytes <= CsvMaxBytes) ? 1 : 0;
    }
}

public sealed class GeneratedFolderPolicy(bool enabled, IEnumerable<string> included)
{
    private readonly HashSet<string> _included = new(included, SearchFolders.PathComparer);
    private static readonly HashSet<string> Exact = new(["node_modules", ".git", "__pycache__"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> VirtualEnv = new([".venv", "venv", "env"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Build = new(["build", "dist", "out", "target"], StringComparer.OrdinalIgnoreCase);
    private static readonly string[] Markers = ["package.json", "pyproject.toml", "Cargo.toml", "CMakeLists.txt"];
    // .NET writes bin and obj next to the project file, which may sit below the solution.
    private static readonly HashSet<string> DotNetOutput = new(["bin", "obj"], StringComparer.OrdinalIgnoreCase);

    private static bool HasProjectFile(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, "*.*proj").Any(file =>
                Path.GetExtension(file).ToLowerInvariant() is ".csproj" or ".fsproj" or ".vbproj");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public bool Excludes(string path)
    {
        if (!enabled || _included.Contains(path))
            return false;
        string name = Path.GetFileName(path);
        if (Exact.Contains(name))
            return true;
        if (VirtualEnv.Contains(name))
            return File.Exists(Path.Combine(path, "pyvenv.cfg"));
        if (Path.GetDirectoryName(path) is not string parent)
            return false;
        if (DotNetOutput.Contains(name))
            return HasProjectFile(parent);
        if (!Build.Contains(name))
            return false;
        if (Markers.Any(marker => File.Exists(Path.Combine(parent, marker))))
            return true;
        try
        {
            return Directory.EnumerateFiles(parent, "*.sln").Any() || Directory.EnumerateFiles(parent, "*.slnx").Any();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
