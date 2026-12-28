using AITaskAgent.Core.Models;
using AITaskAgent.FileTools.Tools;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace OddAgent;

/// <summary>
/// Wraps the file tools that only read (<c>view_file</c>, <c>view_file_outline</c>, <c>view_code_item</c>, <c>list_dir</c>, <c>find_by_name</c>, <c>grep_search</c>) so
/// that an argument the tool does not know is an error instead of being dropped without a word.
/// </summary>
/// <remarks>
/// Why: the framework's file tools bind the arguments to a record by name and ignore the rest. A model that misspells one (<c>SearchDirectory</c> for
/// <c>Directory</c>) gets the answer of the default (the whole repository) and cannot tell its filter did nothing (seen in the simulation of 2026-11-01, req-0011).
/// The valid names are read from the tool's own schema; the aliases the tools accept on purpose (<c>path</c>, <c>dir</c>, <c>file</c>...) are accepted too, and names are compared
/// ignoring case, like the tools do. The tools themselves are not touched (they belong to the framework); this wrapper replaces them in the engine's service collection
/// (<see cref="Guard"/>), the way <see cref="GitMetadataGuard"/> does for the writing ones.
/// </remarks>
public sealed class UnknownArgumentGuard(ITool inner) : ITool
{
    /// <summary>Names of the read-only file tools that get the check.</summary>
    public static IReadOnlyList<string> GuardedTools { get; } =
        ["view_file", "view_file_outline", "view_code_item", "list_dir", "find_by_name", "grep_search"];

    /// <inheritdoc/>
    public string Name => inner.Name;

    /// <inheritdoc/>
    public string Description => inner.Description;

    /// <inheritdoc/>
    public string? UsageGuidelines => inner.UsageGuidelines;

    /// <inheritdoc/>
    public bool IsReadOnly => inner.IsReadOnly;

    /// <inheritdoc/>
    public ToolDefinition GetDefinition() => inner.GetDefinition();

    /// <inheritdoc/>
    public Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, ILogger logger, CancellationToken cancellationToken = default)
    {
        if (Unknown(inner.GetDefinition().ParametersJsonSchema, argumentsJson) is { Count: > 0 } unknown)
        {
            return Task.FromResult(Message(unknown, ValidNames(inner.GetDefinition().ParametersJsonSchema)));
        }

        return inner.ExecuteAsync(argumentsJson, context, stepName, logger, cancellationToken);
    }

    /// <summary>The error text the model gets: what was not recognised and what is valid.</summary>
    public static string Message(IReadOnlyList<string> unknown, IReadOnlyList<string> valid)
        => $"Error: argumento no reconocido: {string.Join(", ", unknown)} (válidos: {string.Join(", ", valid)}). "
           + "La herramienta no se ha ejecutado; repite la llamada con los nombres de argumento correctos.";

    /// <summary>The argument names of the call that the schema does not declare (and that are not aliases of one that it does); empty when all are known or the arguments cannot be judged.</summary>
    public static List<string> Unknown(string? schemaJson, string argumentsJson)
    {
        List<string> unknown = [];
        IReadOnlyList<string> valid = ValidNames(schemaJson);
        if (valid.Count == 0)
        {
            return unknown;
        }

        HashSet<string> accepted = new(StringComparer.OrdinalIgnoreCase);
        foreach (string name in valid)
        {
            accepted.Add(name);
            foreach (string alias in AliasesOf(name))
            {
                accepted.Add(alias);
            }
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in doc.RootElement.EnumerateObject())
                {
                    if (!accepted.Contains(property.Name))
                    {
                        unknown.Add(property.Name);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Not parseable: the tool reports that itself (and tries to repair it).
        }

        return unknown;
    }

    /// <summary>The property names of a tool's parameter schema, in the order it declares them.</summary>
    public static IReadOnlyList<string> ValidNames(string? schemaJson)
    {
        if (string.IsNullOrWhiteSpace(schemaJson))
        {
            return [];
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(schemaJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("properties", out JsonElement properties)
                && properties.ValueKind == JsonValueKind.Object
                    ? [.. properties.EnumerateObject().Select(p => p.Name)]
                    : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // The aliases BaseFileTool maps on purpose (its GetParameterAliases is private: this mirrors it).
    private static string[] AliasesOf(string name) => name.ToLowerInvariant() switch
    {
        "directorypath" => ["path", "directory", "dir", "folder"],
        "directory" => ["path", "directorypath", "dir", "folder"],
        "filepath" => ["path", "file", "absolutepath", "targetfile"],
        "absolutepath" => ["path", "filepath", "file", "targetfile"],
        "absolutepaths" => ["paths", "filepaths", "files"],
        "targetfile" => ["path", "filepath", "file", "absolutepath"],
        "searchpath" => ["path", "directory", "dir"],
        "searchdirectory" => ["path", "directory", "dir", "searchpath"],
        _ => []
    };

    /// <summary>Replaces the registrations of the read-only file tools in <paramref name="services"/> with checked ones.</summary>
    public static void Guard(IServiceCollection services)
    {
        foreach (ServiceDescriptor descriptor in services.Where(d => d.ServiceType == typeof(ITool) && d.ImplementationType is { } t && IsReader(t)).ToList())
        {
            Type implementation = descriptor.ImplementationType!;
            services.Remove(descriptor);
            services.Add(new ServiceDescriptor(
                typeof(ITool),
                sp => new UnknownArgumentGuard((ITool)ActivatorUtilities.CreateInstance(sp, implementation)),
                descriptor.Lifetime));
        }
    }

    private static bool IsReader(Type type)
        => type == typeof(ViewFileTool) || type == typeof(ViewFileOutlineTool) || type == typeof(ViewCodeItemTool)
           || type == typeof(ListDirTool) || type == typeof(FindByNameTool) || type == typeof(GrepSearchTool);
}
