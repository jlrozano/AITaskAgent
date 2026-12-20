namespace AITaskAgent.Core.Commands;

/// <summary>
/// The name a wrong one most likely meant, for a "did you mean" hint: the <c>/</c> space (<see cref="SlashCatalog.Suggest"/>)
/// and the skills a model loads by name use it.
/// </summary>
public static class NameSuggestion
{
    /// <summary>
    /// The name of <paramref name="names"/> that <paramref name="text"/> most likely meant, compared ignoring case and a
    /// leading <c>/</c>: the longest name the text contains or that contains it (words glued to the name, a name cut
    /// short), else the nearest by edit distance within a third of its length (at least 2); null when none fits.
    /// </summary>
    /// <param name="text">What was written.</param>
    /// <param name="names">The names that exist.</param>
    public static string? Closest(string? text, IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        string written = (text ?? "").Trim().TrimStart('/');
        if (written.Length == 0)
        {
            return null;
        }

        List<string> candidates = [.. names.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.Ordinal)];
        string? contained = candidates
            .Where(k => written.Contains(k, StringComparison.OrdinalIgnoreCase) || k.Contains(written, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(k => k.Length).ThenBy(k => k, StringComparer.Ordinal)
            .FirstOrDefault();
        if (contained != null)
        {
            return contained;
        }

        string lower = written.ToLowerInvariant();
        return candidates
            .Select(k => (Key: k, Distance: Distance(lower, k.ToLowerInvariant())))
            .Where(c => c.Distance <= Math.Max(2, c.Key.Length / 3))
            .OrderBy(c => c.Distance).ThenBy(c => c.Key, StringComparer.Ordinal)
            .Select(c => c.Key)
            .FirstOrDefault();
    }

    private static int Distance(string a, string b)
    {
        int[] previous = [.. Enumerable.Range(0, b.Length + 1)];
        int[] current = new int[b.Length + 1];
        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}
