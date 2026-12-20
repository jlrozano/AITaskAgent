using System.Diagnostics.CodeAnalysis;

namespace AITaskAgent.Core.Commands;

/// <summary>What a <c>/name</c> runs.</summary>
public enum SlashEntryKind
{
    /// <summary>A command (<see cref="ICommand"/>): code or a step that runs when the user calls it.</summary>
    Command,

    /// <summary>A skill: text that enters the model's context for the turn in which the user calls it.</summary>
    Skill,

    /// <summary>
    /// An agent a host can launch by name (<c>/name task</c>): the rest of the text is its task. The lowest of the three:
    /// a command or a skill of the same name hides it.
    /// </summary>
    Agent
}

/// <summary>
/// One entry of the <c>/</c> space as a host shows it (a <c>/</c> menu, a help command): its kind, name, description and
/// usage. It is the descriptor commands, skills and launchable agents publish for discovery.
/// </summary>
/// <param name="Kind">Command, skill or agent.</param>
/// <param name="Name">Name without the slash (see <see cref="SlashInput.IsValidName"/>).</param>
/// <param name="Description">One line on what it does.</param>
/// <param name="Usage">How to call it (<c>/deploy &lt;environment&gt;</c>), or null when the name alone says it.</param>
/// <remarks>
/// <see cref="UserInvocable"/> false keeps an entry in its provider (so the name stays taken and a <c>/name</c> of it is
/// refused with a clear reason instead of "unknown") while <see cref="ISlashCatalog"/> leaves it out of the menu.
/// </remarks>
public sealed record SlashEntry(SlashEntryKind Kind, string Name, string Description, string? Usage = null)
{
    /// <summary>
    /// Whether the user can call it with <c>/name</c> and it appears in the <c>/</c> menu (the <c>user-invocable</c> field of
    /// a skill or agent file; a command's <see cref="ICommand.UserInvocable"/>). True by default.
    /// </summary>
    public bool UserInvocable { get; init; } = true;

    /// <summary>
    /// A free label a host may group the entries of a kind by in its menu; for agents the coordinator says where each
    /// one comes from (<c>catalog</c>, <c>conversation</c> or <c>library</c>). Null when there is none.
    /// </summary>
    public string? Group { get; init; }
}

/// <summary>Something that publishes entries of the <c>/</c> space: the command registry, the skill registry, a set of agents.</summary>
public interface ISlashEntryProvider
{
    /// <summary>The entries it holds now, sorted by name.</summary>
    IReadOnlyList<SlashEntry> GetSlashEntries();
}

/// <summary>
/// The single <c>/</c> space of a host: the entries of every <see cref="ISlashEntryProvider"/> (commands, skills, agents)
/// under one name each. When two share a name, a command wins over a skill and a skill over an agent; the hidden one
/// cannot be called with <c>/</c> (a skill stays usable as a skill of a role, an agent by whoever launches it by name).
/// </summary>
public interface ISlashCatalog
{
    /// <summary>Every reachable entry the user can call, sorted by name: what a <c>/</c> menu lists.</summary>
    IReadOnlyList<SlashEntry> GetEntries();

    /// <summary>The entry called <paramref name="name"/> the user can call, or null.</summary>
    SlashEntry? Find(string name);

    /// <summary>
    /// The entry called <paramref name="name"/> when it exists but the user cannot call it
    /// (<see cref="SlashEntry.UserInvocable"/> false), so a host can refuse <c>/name</c> with that reason instead of
    /// "unknown"; null when the name is callable or names nothing. The default implementation knows of none.
    /// </summary>
    SlashEntry? FindNotUserInvocable(string name) => null;

    /// <summary>
    /// Reads <paramref name="text"/> as a slash input (<see cref="SlashInput.TryParse"/>) and finds its entry. False
    /// when the text is not a slash input or names nothing the user can call: <paramref name="input"/> is still set in
    /// the second case, so the host can say "unknown command" (or, with <see cref="FindNotUserInvocable"/>, why not).
    /// </summary>
    bool TryResolve(string? text, out SlashInput? input, [NotNullWhen(true)] out SlashEntry? entry);
}
