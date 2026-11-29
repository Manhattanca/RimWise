using System.Text.RegularExpressions;

namespace RimWise.Integration.Game;

/// <summary>Conservatively extracts mod IDs only from explicit loaded-mod sections in the game log.</summary>
public static partial class GameLoadedModReader
{
    [GeneratedRegex(@"\((?<id>[A-Za-z0-9][A-Za-z0-9._-]{1,127})\)")]
    private static partial Regex ListedPackageId();

    [GeneratedRegex(@"^-\s*(?<id>[A-Za-z0-9][A-Za-z0-9._-]{1,127})(?:\s|\(|$)")]
    private static partial Regex SavePackageId();

    public static IReadOnlySet<string> ReadLoadedIds(string text)
    {
        var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var section = 0;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            if (line.Contains("Loaded mods:", StringComparison.OrdinalIgnoreCase))
            { section = 1; continue; }
            if (line.Contains("Loading game from file", StringComparison.OrdinalIgnoreCase)
                && line.Contains("with mods:", StringComparison.OrdinalIgnoreCase))
            { section = 2; continue; }
            if (line.Contains("Log file contents:", StringComparison.OrdinalIgnoreCase)) { section = 0; continue; }
            if (section == 1)
            {
                var match = ListedPackageId().Match(line);
                if (match.Success) loaded.Add(match.Groups["id"].Value);
            }
            else if (section == 2)
            {
                var match = SavePackageId().Match(line.Trim());
                if (match.Success) loaded.Add(match.Groups["id"].Value);
                else if (line.Length > 0 && !line.StartsWith(' ') && !line.StartsWith('-')) section = 0;
            }
        }
        return loaded;
    }
}
