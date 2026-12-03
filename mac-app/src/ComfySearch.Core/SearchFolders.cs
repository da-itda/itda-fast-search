namespace ComfySearch.Core;

public static class SearchFolders
{
    internal static StringComparison PathComparison { get; } =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    internal static StringComparer PathComparer { get; } = StringComparer.FromComparison(PathComparison);

    public static string[] Normalize(IEnumerable<string> folders) =>
        folders.Where(folder => !string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder))
            .Select(folder => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)))
            .Distinct(PathComparer).ToArray();

    public static string[] IndexRoots(IEnumerable<string> folders)
    {
        var roots = new List<string>();
        foreach (string folder in folders.OrderBy(folder => folder.Length))
        {
            if (!roots.Any(root => Contains(root, folder)))
                roots.Add(folder);
        }
        return [.. roots];
    }

    public static bool Contains(string folder, string path)
    {
        if (!path.StartsWith(folder, PathComparison))
            return false;
        return path.Length == folder.Length || Path.EndsInDirectorySeparator(folder) ||
               path[folder.Length] == Path.DirectorySeparatorChar;
    }

    public static string? Nearest(string path, IReadOnlyList<string> folders)
    {
        string? nearest = null;
        foreach (string folder in folders)
        {
            if ((nearest == null || nearest.Length < folder.Length) && Contains(folder, path))
                nearest = folder;
        }
        return nearest;
    }
}
