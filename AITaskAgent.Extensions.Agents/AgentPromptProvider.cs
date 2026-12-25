using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using AITaskAgent.Support.Template;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.Agents;

/// <summary>
/// The texts the coordinator sends to models, as Markdown templates of the framework (<see cref="ITemplateProvider"/>,
/// rendered by <see cref="TinyTemplateRendered"/> with its <c>{{ name }}</c> syntax): the creator's instructions, the
/// headers and notices of the principal's wake-up message, the task of an agent with its inputs, the blocks of messages
/// to an agent, and the texts that end a turn with a question. Each one is a <c>&lt;name&gt;.md</c> (the names are in
/// <see cref="AgentPromptNames"/>), looked up first in the override directory
/// (<see cref="AgentCoordinatorOptions.PromptsDirectory"/>) and then among the package's embedded resources.
/// </summary>
/// <remarks>
/// <para>Each template is rendered with a typed model (<see cref="AgentPromptModels"/>): <c>{{ processId }}</c> reads
/// that property of the model (names are case-insensitive). The engine has no loops nor conditionals, so a list is
/// rendered item by item with the item's template and handed to its section as text (<c>{{ items }}</c>), and an
/// optional part is a fragment template given as a value (<see cref="AgentPromptNames.InputsEarlierOrigin"/>).</para>
/// <para>A placeholder the model does not have is an error (<see cref="AgentPromptException"/>), not an empty text.
/// An override is checked when it is loaded, by rendering it with a sample of its model, so a wrong name fails at the
/// coordinator's constructor. A file is read as UTF-8; line endings become <c>\n</c> and trailing line breaks are dropped.</para>
/// <para>The values of a model (results of agents, messages of the user, tasks) are text from outside: they are inserted
/// after the template is rendered, as they are, so neither a <c>{{ ... }}</c> nor an <c>@[path]</c> include inside them
/// is ever interpreted. Includes written in a template itself resolve against the override directory.</para>
/// <para>Tool descriptions and the error texts tools return stay in code: they belong to each tool's contract.</para>
/// </remarks>
public sealed partial class AgentPromptProvider : ITemplateProvider
{
    /// <summary>The extension of a template file.</summary>
    public const string FileExtension = ".md";

    private const string ResourcePrefix = "AITaskAgent.Agents.Prompts.";

    private static readonly Lazy<IReadOnlyDictionary<string, string>> EmbeddedTemplates = new(LoadEmbedded);

    private static readonly Lazy<AgentPromptProvider> EmbeddedProvider = new(() => new AgentPromptProvider(null, new Dictionary<string, string>(StringComparer.Ordinal)));

    private readonly string? _directory;
    private readonly IReadOnlyDictionary<string, string> _overrides;

    private AgentPromptProvider(string? directory, IReadOnlyDictionary<string, string> overrides)
    {
        _directory = directory;
        _overrides = overrides;
    }

    /// <summary>The templates built into the package, with no override directory.</summary>
    public static AgentPromptProvider Embedded => EmbeddedProvider.Value;

    /// <summary>The names of every template (file names without <see cref="FileExtension"/>).</summary>
    public static IReadOnlyCollection<string> Names => [.. EmbeddedTemplates.Value.Keys];

    /// <summary>
    /// Files of the override directory skipped because their name is not a template. <see cref="Load"/> logs them when it
    /// has a logger; the coordinator, which loads its prompts in its constructor (no logger yet), logs them on its first run.
    /// </summary>
    internal IReadOnlyList<string> IgnoredFiles { get; private init; } = [];

    /// <summary>The names whose text comes from the override directory.</summary>
    public IReadOnlyCollection<string> Overridden => [.. _overrides.Keys];

    /// <summary>
    /// The provider of the built-in templates with every <c>&lt;name&gt;.md</c> of <paramref name="directory"/> in place
    /// of the one of the same name; null or empty gives <see cref="Embedded"/>. A file whose name is not a template is
    /// skipped with a warning. Each override is rendered once with a sample of its model.
    /// </summary>
    /// <exception cref="DirectoryNotFoundException">The directory does not exist.</exception>
    /// <exception cref="AgentPromptException">An override uses a placeholder its model does not have.</exception>
    public static AgentPromptProvider Load(string? directory, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return Embedded;
        }

        string folder = Path.GetFullPath(directory);
        if (!Directory.Exists(folder))
        {
            throw new DirectoryNotFoundException($"The directory of agent prompt templates '{directory}' does not exist.");
        }

        Dictionary<string, string> overrides = new(StringComparer.Ordinal);
        List<string> ignored = [];
        foreach (string file in Directory.EnumerateFiles(folder, "*" + FileExtension).Order(StringComparer.Ordinal))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (!EmbeddedTemplates.Value.ContainsKey(name))
            {
                logger?.LogWarning("Agent prompt templates: '{File}' is not the name of a template and is ignored. The templates are: {Names}.",
                    file, string.Join(", ", EmbeddedTemplates.Value.Keys.Order(StringComparer.Ordinal)));
                ignored.Add(file);
                continue;
            }

            overrides[name] = Normalize(File.ReadAllText(file, Encoding.UTF8));
        }

        AgentPromptProvider provider = new(folder, overrides) { IgnoredFiles = ignored };
        foreach (string name in overrides.Keys)
        {
            provider.Render(name, AgentPromptModels.SampleFor(name));
        }

        return provider;
    }

    /// <inheritdoc/>
    /// <remarks>Null when there is no template of that name (the contract of <see cref="ITemplateProvider"/>).</remarks>
    public string? GetTemplate(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string key = name.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase) ? name[..^FileExtension.Length] : name;
        return _overrides.TryGetValue(key, out string? text) || EmbeddedTemplates.Value.TryGetValue(key, out text) ? text : null;
    }

    /// <summary>The raw text of a template that has no placeholders (instructions, fragments).</summary>
    /// <exception cref="AgentPromptException">There is no template of that name.</exception>
    public string Get(string name) => GetTemplate(name) ?? throw Unknown(name);

    /// <summary>Renders a template with its model (see the remarks of the class).</summary>
    /// <exception cref="AgentPromptException">There is no template of that name, or it uses a placeholder the model does not have.</exception>
    public string Render(string name, object model)
    {
        ArgumentNullException.ThrowIfNull(model);
        string template = GetTemplate(name) ?? throw Unknown(name);

        // The model's texts become markers, and go back in after the render: the engine never sees them.
        List<string> values = [];
        JToken protectedModel = Protect(JToken.FromObject(model), values);
        MissingPlaceholders missing = new();
        string rendered = TinyTemplateRendered.Render(template, protectedModel, strictMode: true, baseDirectory: _directory, logger: missing);
        if (missing.Names.Count > 0)
        {
            throw new AgentPromptException(
                $"The agent prompt template '{name}'{(_overrides.ContainsKey(name) ? " of " + _directory : string.Empty)} uses " +
                $"{string.Join(", ", missing.Names.Distinct(StringComparer.Ordinal).Select(p => "{{ " + p + " }}"))}, which its model " +
                $"({model.GetType().Name}) does not have. It has: {string.Join(", ", Properties(model))}.");
        }

        return Marker().Replace(rendered, m => values[int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)]);
    }

    /// <inheritdoc/>
    string? ITemplateProvider.Render(string name, object model) => GetTemplate(name) == null ? null : Render(name, model);

    private static JToken Protect(JToken token, List<string> values)
    {
        switch (token)
        {
            case JValue { Type: JTokenType.String } text:
                values.Add((string)text!);
                return new JValue($"\u0002{values.Count - 1}\u0003");
            case JObject obj:
                foreach (JProperty property in obj.Properties().ToList())
                {
                    property.Value = Protect(property.Value, values);
                }

                return obj;
            case JArray array:
                for (int i = 0; i < array.Count; i++)
                {
                    array[i] = Protect(array[i], values);
                }

                return array;
            default:
                return token;
        }
    }

    private static IEnumerable<string> Properties(object model)
    {
        string[] names = [.. model.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => "{{ " + char.ToLowerInvariant(p.Name[0]) + p.Name[1..] + " }}")];
        return names.Length == 0 ? ["nothing"] : names;
    }

    private static AgentPromptException Unknown(string name) =>
        new($"There is no agent prompt template '{name}'. The templates are: {string.Join(", ", EmbeddedTemplates.Value.Keys.Order(StringComparer.Ordinal))}.");

    private static IReadOnlyDictionary<string, string> LoadEmbedded()
    {
        Assembly assembly = typeof(AgentPromptProvider).Assembly;
        Dictionary<string, string> templates = new(StringComparer.Ordinal);
        foreach (string resource in assembly.GetManifestResourceNames())
        {
            if (!resource.StartsWith(ResourcePrefix, StringComparison.Ordinal) || !resource.EndsWith(FileExtension, StringComparison.Ordinal))
            {
                continue;
            }

            using Stream stream = assembly.GetManifestResourceStream(resource)!;
            using StreamReader reader = new(stream, Encoding.UTF8);
            templates[resource[ResourcePrefix.Length..^FileExtension.Length]] = Normalize(reader.ReadToEnd());
        }

        return templates;
    }

    private static string Normalize(string text) => text.TrimStart('\uFEFF').ReplaceLineEndings("\n").TrimEnd('\n');

    [GeneratedRegex("\u0002([0-9]+)\u0003")]
    private static partial Regex Marker();

    /// <summary>
    /// Collects the placeholders the engine could not resolve: it reports them as warnings (in its lenient mode a
    /// missing value renders as nothing), and here each one is an error of the template.
    /// </summary>
    private sealed class MissingPlaceholders : ILogger
    {
        public List<string> Names { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (state is IReadOnlyList<KeyValuePair<string, object?>> fields
                && fields.FirstOrDefault(f => f.Key == "{OriginalFormat}").Value is string format
                && format.StartsWith("Template placeholder", StringComparison.Ordinal)
                && fields.FirstOrDefault(f => f.Key == "Placeholder").Value is string placeholder)
            {
                Names.Add(placeholder);
            }
        }
    }
}

/// <summary>A prompt template that does not exist or cannot be rendered with its model.</summary>
public sealed class AgentPromptException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public AgentPromptException(string message) : base(message)
    {
    }
}
