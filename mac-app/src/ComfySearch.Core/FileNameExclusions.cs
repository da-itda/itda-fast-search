using System.IO.Enumeration;

namespace ComfySearch.Core;

public sealed record ExclusionGroup(string Name, bool Enabled, string[] Patterns);

public sealed class FileNameExclusions
{
    public static FileNameExclusions Empty { get; } = new([]);

    private readonly HashSet<string> _names;
    private readonly string[] _wildcards;

    public FileNameExclusions(IEnumerable<ExclusionGroup> groups)
    {
        string[] patterns = groups.Where(group => group.Enabled).SelectMany(group => group.Patterns)
            .Where(pattern => !string.IsNullOrWhiteSpace(pattern)).Select(pattern => SearchText.Display(pattern.Trim()))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _names = patterns.Where(pattern => !HasWildcard(pattern)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _wildcards = patterns.Where(HasWildcard).ToArray();
    }

    public bool HasRules => _names.Count != 0 || _wildcards.Length != 0;

    public bool HasSameRules(FileNameExclusions other) => _names.SetEquals(other._names) &&
        _wildcards.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(other._wildcards);

    public bool Matches(string name)
    {
        if (!HasRules)
            return false;
        string normalized = SearchText.Display(name);
        if (_names.Contains(normalized))
            return true;
        foreach (string pattern in _wildcards)
        {
            if (FileSystemName.MatchesSimpleExpression(pattern, normalized, ignoreCase: true))
                return true;
        }
        return false;
    }

    private static bool HasWildcard(string pattern) => pattern.Contains('*') || pattern.Contains('?');
}
