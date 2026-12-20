using AITaskAgent.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using System.Runtime.CompilerServices;

namespace AITaskAgent.LLM.Skills;

/// <summary>
/// Explicit activation of skills: the skills activated on a context enter, in full, the system prompt of the next turn of
/// an LLM step on that context, and only of that turn. It is what a host or the agent coordinator calls when the user
/// writes <c>/name-of-skill</c>; it works for explicit and auto skills alike, and for skills the step does not have.
/// </summary>
/// <remarks>
/// Every activation names the step it is for (<c>stepName</c>, required): only an LLM step with that name takes it, so a
/// worker, a parallel branch or a command step that shares the context's metadata never takes what was meant for another
/// step. The activation waits in <see cref="PipelineContext.Metadata"/> (as JSON, so a persisted context keeps it) until
/// that step starts a turn, which takes it: retries and fallbacks of that turn keep it, a suspended turn saves it and
/// gets it back when it resumes, and the next turn no longer has it. A step that does not derive from <c>BaseLlmStep</c> takes its activations with
/// <see cref="TakeSkillActivations(PipelineContext, string, IEnumerable{SkillDefinition}?)"/> and puts them in its prompt
/// with <see cref="SkillPrompt.BuildActive"/>.
/// A skill restored from a persisted context is found again by name (the step's skills, then the
/// <see cref="ISkillRegistry"/> of the context's services); when neither has it, its saved instructions are used
/// without its files.
/// </remarks>
public static class SkillActivation
{
    /// <summary>Key of the pending activations in <see cref="PipelineContext.Metadata"/>.</summary>
    public const string MetadataKey = "__llm_activated_skills__";

    private static readonly Lock Gate = new();

    /// <summary>The live definition behind each entry written in this process, so its files are not lost.</summary>
    private static readonly ConditionalWeakTable<JObject, SkillDefinition> Live = [];

    /// <summary>Activates <paramref name="skills"/> for the next turn of the LLM step <paramref name="stepName"/> on <paramref name="context"/>.</summary>
    /// <param name="context">The context of the conversation.</param>
    /// <param name="skills">The skills.</param>
    /// <param name="stepName">The step that takes them (its <c>Name</c>); no other step does.</param>
    /// <exception cref="ArgumentException"><paramref name="stepName"/> is empty.</exception>
    public static void ActivateSkills(this PipelineContext context, IEnumerable<SkillDefinition> skills, string stepName)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(skills);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepName);

        List<JObject> entries = [.. skills.Select(skill =>
        {
            ArgumentNullException.ThrowIfNull(skill);
            JObject entry = ToEntry(skill);
            entry["step"] = stepName;
            return entry;
        })];

        lock (Gate)
        {
            // Changed in place, under the lock: copying a JArray clones its entries and would lose their live definitions.
            if (!context.Metadata.TryGetValue(MetadataKey, out object? existing) || existing is not JArray pending)
            {
                pending = [];
                context.Metadata[MetadataKey] = pending;
            }

            foreach (JObject entry in entries)
            {
                pending.Add(entry);
            }
        }
    }

    /// <summary>Activates one skill (see <see cref="ActivateSkills(PipelineContext, IEnumerable{SkillDefinition}, string?)"/>).</summary>
    public static void ActivateSkill(this PipelineContext context, SkillDefinition skill, string stepName) =>
        context.ActivateSkills([skill], stepName);

    /// <summary>
    /// Activates the skills called <paramref name="names"/> (a leading <c>/</c> is ignored), looked up in
    /// <paramref name="registry"/>, for the step <paramref name="stepName"/>.
    /// </summary>
    /// <returns>The skills activated.</returns>
    /// <exception cref="ArgumentException">Some name is not in the registry, or <paramref name="stepName"/> is empty; nothing is activated.</exception>
    public static IReadOnlyList<SkillDefinition> ActivateSkills(
        this PipelineContext context, ISkillRegistry registry, IEnumerable<string> names, string stepName)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(names);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepName);

        List<string> wanted = [.. names.Select(n => (n ?? string.Empty).Trim().TrimStart('/'))];
        List<string> missing = [.. wanted.Where(n => registry.GetSkill(n) == null)];
        if (missing.Count > 0)
        {
            throw new ArgumentException($"Unknown skill(s): {string.Join(", ", missing)}.", nameof(names));
        }

        List<SkillDefinition> skills = [.. wanted.Select(n => registry.GetSkill(n)!)];
        context.ActivateSkills(skills, stepName);
        return skills;
    }

    /// <summary>Names of the skills activated and not yet taken by a step.</summary>
    public static IReadOnlyList<string> GetPendingSkillActivations(this PipelineContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        lock (Gate)
        {
            return context.Metadata.TryGetValue(MetadataKey, out object? existing) && existing is JArray array
                ? [.. array.OfType<JObject>().Select(e => e.Value<string>("name") ?? string.Empty)]
                : [];
        }
    }

    /// <summary>Drops the pending activations; returns how many there were.</summary>
    public static int ClearSkillActivations(this PipelineContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        lock (Gate)
        {
            return context.Metadata.TryRemove(MetadataKey, out object? existing) && existing is JArray array ? array.Count : 0;
        }
    }

    /// <summary>
    /// Takes the pending activations meant for <paramref name="stepName"/>: they are removed from the context and
    /// returned, so the caller puts them in the turn it starts (<see cref="SkillPrompt.BuildActive"/>). What a
    /// <c>BaseLlmStep</c> does by itself; a step of another kind calls it once at the start of each turn, keeps the
    /// skills for the retries of that turn and saves them with it if it suspends.
    /// </summary>
    /// <param name="context">The context of the conversation.</param>
    /// <param name="stepName">The step that starts the turn.</param>
    /// <param name="known">Skills to find a restored activation by name before the context's <see cref="ISkillRegistry"/> (the step's own); null for none.</param>
    public static IReadOnlyList<SkillDefinition> TakeSkillActivations(
        this PipelineContext context, string stepName, IEnumerable<SkillDefinition>? known = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(stepName);
        return Take(context, stepName, known ?? []);
    }

    /// <summary>Takes the pending activations meant for <paramref name="stepName"/>.</summary>
    internal static List<SkillDefinition> Take(PipelineContext context, string stepName, IEnumerable<SkillDefinition> known)
    {
        List<JObject> taken = [];
        lock (Gate)
        {
            if (!context.Metadata.TryGetValue(MetadataKey, out object? existing) || existing is not JArray array)
            {
                return [];
            }

            taken.AddRange(array.OfType<JObject>()
                .Where(entry => string.Equals(entry.Value<string>("step"), stepName, StringComparison.Ordinal)));
            foreach (JObject entry in taken)
            {
                entry.Remove();
            }

            if (array.Count == 0)
            {
                context.Metadata.TryRemove(MetadataKey, out _);
            }
        }

        return FromEntries(taken, known, context.ServiceProvider);
    }

    /// <summary>The skills as plain JSON (name, description, instructions), for a saved turn.</summary>
    internal static JArray ToJson(IEnumerable<SkillDefinition> skills) => [.. skills.Select(ToEntry)];

    /// <summary>The skills of a saved turn, found again as <see cref="Take"/> finds them.</summary>
    internal static List<SkillDefinition> FromJson(JToken? saved, IEnumerable<SkillDefinition> known, IServiceProvider services) =>
        saved is JArray array ? FromEntries(array.OfType<JObject>(), known, services) : [];

    private static JObject ToEntry(SkillDefinition skill)
    {
        JObject entry = new()
        {
            ["name"] = skill.Name,
            ["description"] = skill.Description,
            ["instructions"] = skill.Instructions
        };
        Live.AddOrUpdate(entry, skill);
        return entry;
    }

    private static List<SkillDefinition> FromEntries(IEnumerable<JObject> entries, IEnumerable<SkillDefinition> known, IServiceProvider services)
    {
        List<SkillDefinition> skills = [];
        ISkillRegistry? registry = null;
        bool registryLooked = false;

        foreach (JObject entry in entries)
        {
            if (Live.TryGetValue(entry, out SkillDefinition? live))
            {
                skills.Add(live);
                continue;
            }

            string name = entry.Value<string>("name") ?? string.Empty;
            SkillDefinition? found = known.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));
            if (found == null)
            {
                if (!registryLooked)
                {
                    registry = services.GetService<ISkillRegistry>();
                    registryLooked = true;
                }

                found = registry?.GetSkill(name);
            }

            if (found == null)
            {
                try
                {
                    found = new SkillDefinition
                    {
                        Name = name,
                        Description = entry.Value<string>("description") ?? name,
                        Instructions = entry.Value<string>("instructions") ?? string.Empty
                    };
                }
                catch (SkillFormatException)
                {
                    continue;
                }
            }

            skills.Add(found);
        }

        return [.. skills.DistinctBy(s => s.Name)];
    }
}
