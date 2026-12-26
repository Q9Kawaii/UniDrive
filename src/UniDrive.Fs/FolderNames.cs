using UniDrive.Core;

namespace UniDrive.Fs;

/// <summary>How remote names appear as folder and file names on the mounted drive.</summary>
public static class FolderNames
{
    public static string Sanitize(string name)
    {
        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars()) { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };
        var chars = name.Select(c => invalid.Contains(c) || c < 32 ? '_' : c).ToArray();
        var s = new string(chars).TrimEnd(' ', '.');
        return s.Length == 0 ? "_" : s;
    }

    /// <summary>The top-level folder name of each account, keyed by account id.</summary>
    public static IReadOnlyDictionary<string, string> ForAccounts(IEnumerable<Account> accounts) =>
        Disambiguate(accounts.Select(a => (a.Id, a.DisplayName))).ToDictionary(d => d.Key, d => d.Display);

    /// <summary>Deterministically assign unique display names (case-insensitive) to (key, name) pairs.</summary>
    internal static List<(string Key, string Display)> Disambiguate(IEnumerable<(string Key, string Name)> entries)
    {
        var ordered = entries
            .Select(e => (e.Key, Name: Sanitize(e.Name)))
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Key, StringComparer.Ordinal)
            .ToList();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<(string, string)>(ordered.Count);
        // Names that are unique as-is keep their name; duplicates get suffixes after the first.
        foreach (var e in ordered)
        {
            var display = e.Name;
            var n = 2;
            while (!used.Add(display)) display = WithSuffix(e.Name, n++);
            result.Add((e.Key, display));
        }
        return result;
    }

    private static string WithSuffix(string name, int n)
    {
        var ext = Path.GetExtension(name);
        var stem = ext.Length > 0 && ext.Length < name.Length ? name[..^ext.Length] : name;
        if (ext.Length == name.Length) { stem = name; ext = ""; }
        return $"{stem} ({n}){ext}";
    }
}
