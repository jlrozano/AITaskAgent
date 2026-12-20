using System.Diagnostics.CodeAnalysis;

namespace AITaskAgent.Core.Commands;

/// <summary>
/// <see cref="ISlashCatalog"/> over a set of providers (the command registry, the skill registry, agents). The entries are read
/// from the providers on every call, so what is registered later shows up at once.
/// </summary>
/// <remarks>
/// A name goes to one entry by kind first (a command over a skill, a skill over an agent), whatever the entries say of the
/// user; only then is <see cref="SlashEntry.UserInvocable"/> applied: a winner the user cannot call is left out of
/// <see cref="GetEntries"/>, <see cref="Find"/>, <see cref="TryResolve"/> and <see cref="Suggest"/>, and
/// <see cref="FindNotUserInvocable"/> returns it, so the host refuses <c>/name</c> with that reason. It does not hand the
/// name to a lower entry the user could call: a host that hides a command does not turn <c>/name</c> into a skill.
/// </remarks>
public sealed class SlashCatalog : ISlashCatalog
{
    private readonly IReadOnlyList<ISlashEntryProvider> _providers;

    /// <summary>A catalog over <paramref name="providers"/> (the same provider given twice counts once).</summary>
    public SlashCatalog(IEnumerable<ISlashEntryProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _providers = [.. providers.Where(p => p != null).Distinct(ReferenceEqualityComparer.Instance).Cast<ISlashEntryProvider>()];
    }

    /// <summary>A catalog over <paramref name="providers"/>.</summary>
    public SlashCatalog(params ISlashEntryProvider[] providers) : this((IEnumerable<ISlashEntryProvider>)providers)
    {
    }

    /// <inheritdoc/>
    public IReadOnlyList<SlashEntry> GetEntries() => [.. Reachable().Values.Where(e => e.UserInvocable).OrderBy(e => e.Name, StringComparer.Ordinal)];

    /// <summary>
    /// Entries hidden by another of the same name (a skill named like a command): a host can warn about them at startup.
    /// </summary>
    public IReadOnlyList<SlashEntry> GetShadowedEntries()
    {
        List<SlashEntry> all = [.. AllEntries()];
        Dictionary<string, SlashEntry> reachable = Reachable(all);
        return [.. all.Where(e => !ReferenceEquals(reachable[e.Name], e)).OrderBy(e => e.Name, StringComparer.Ordinal)];
    }

    /// <inheritdoc/>
    public SlashEntry? Find(string name) => Reachable().GetValueOrDefault(name) is { UserInvocable: true } entry ? entry : null;

    /// <inheritdoc/>
    public SlashEntry? FindNotUserInvocable(string name) => Reachable().GetValueOrDefault(name) is { UserInvocable: false } entry ? entry : null;

    /// <inheritdoc/>
    public bool TryResolve(string? text, out SlashInput? input, [NotNullWhen(true)] out SlashEntry? entry)
    {
        entry = null;
        if (!SlashInput.TryParse(text, out input))
        {
            return false;
        }

        entry = Find(input.Name);
        return entry != null;
    }

    /// <summary>
    /// The entry the user most likely meant with a <paramref name="name"/> that names nothing: the longest reachable name
    /// it contains or that contains it, else the nearest by edit distance (<see cref="NameSuggestion.Closest"/>); null
    /// when none is close. Only entries the user can call are suggested.
    /// </summary>
    public SlashEntry? Suggest(string? name)
    {
        Dictionary<string, SlashEntry> reachable = Reachable().Where(p => p.Value.UserInvocable).ToDictionary(StringComparer.Ordinal);
        return NameSuggestion.Closest(name, reachable.Keys) is { } closest ? reachable[closest] : null;
    }

    private IEnumerable<SlashEntry> AllEntries() => _providers.SelectMany(p => p.GetSlashEntries());

    /// <summary>One entry per name: a command over a skill, a skill over an agent, else the first provider's.</summary>
    private Dictionary<string, SlashEntry> Reachable(IEnumerable<SlashEntry>? entries = null)
    {
        Dictionary<string, SlashEntry> byName = new(StringComparer.Ordinal);
        foreach (SlashEntry entry in entries ?? AllEntries())
        {
            if (!byName.TryGetValue(entry.Name, out SlashEntry? existing) || Rank(entry.Kind) < Rank(existing.Kind))
            {
                byName[entry.Name] = entry;
            }
        }

        return byName;
    }

    private static int Rank(SlashEntryKind kind) => kind switch
    {
        SlashEntryKind.Command => 0,
        SlashEntryKind.Skill => 1,
        _ => 2
    };
}
