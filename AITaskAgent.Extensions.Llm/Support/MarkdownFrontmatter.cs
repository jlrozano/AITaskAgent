using Newtonsoft.Json.Linq;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace AITaskAgent.LLM.Support;

/// <summary>
/// Markdown with a YAML frontmatter between two <c>---</c> lines, as <c>SKILL.md</c> and agent definitions are written:
/// splits the text and reads the frontmatter into JSON with a bounded, non-recursive reader.
/// </summary>
public static class MarkdownFrontmatter
{
    /// <summary>
    /// Suggested <c>maxCharacters</c> for <see cref="ReadFields(string, int, int, Func{string, Exception?, Exception})"/>, in
    /// characters. <c>ReadFields</c> has no default: the caller passes its limit.
    /// </summary>
    public const int DefaultMaxCharacters = 16 * 1024;

    /// <summary>Suggested <c>maxDepth</c> for <c>ReadFields</c>: deepest nesting of maps and lists (the top map is 1).</summary>
    public const int DefaultMaxDepth = 64;

    /// <summary>
    /// The frontmatter and the body of <paramref name="text"/>; the body without the blank lines that separate it from
    /// the frontmatter. A byte order mark and Windows line ends are accepted.
    /// </summary>
    /// <param name="text">The whole text.</param>
    /// <param name="documentName">What the text is, for the messages (<c>SKILL.md</c>, <c>The agent definition</c>).</param>
    /// <param name="error">Builds the exception thrown for a problem, from its message.</param>
    /// <exception cref="Exception">What <paramref name="error"/> builds: no frontmatter, or one that is not closed (by a
    /// <c>---</c> or a <c>...</c> line).</exception>
    public static (string Frontmatter, string Body) Split(string text, string documentName, Func<string, Exception> error)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(error);
        string normalized = text.TrimStart('\uFEFF').Replace("\r\n", "\n");
        string[] lines = normalized.Split('\n');

        if (lines.Length == 0 || lines[0].TrimEnd() != "---")
        {
            throw error($"{documentName} must start with a YAML frontmatter between two '---' lines.");
        }

        for (int i = 1; i < lines.Length; i++)
        {
            if (lines[i].TrimEnd() is "---" or "...")
            {
                string frontmatter = string.Join('\n', lines[1..i]);
                string body = string.Join('\n', lines[(i + 1)..]).Trim('\n');
                return (frontmatter, body);
            }
        }

        throw error($"The frontmatter of {documentName} is not closed with a '---' line.");
    }

    /// <summary>
    /// The frontmatter as a JSON object, read from the YAML event stream with an explicit stack (YamlDotNet's object
    /// deserializer recurses once per level and a deeply nested document overflows the stack, which no catch stops):
    /// one document, no anchors or aliases, no key twice in a map; scalars as text (a plain <c>null</c>, <c>~</c> or
    /// nothing as a JSON null).
    /// </summary>
    /// <param name="frontmatter">The frontmatter (what <see cref="Split"/> returns).</param>
    /// <param name="maxCharacters">Longest frontmatter read.</param>
    /// <param name="maxDepth">Deepest nesting read.</param>
    /// <param name="error">Builds the exception thrown for a problem, from its message and the YAML error, if any.</param>
    /// <exception cref="Exception">What <paramref name="error"/> builds.</exception>
    public static JObject ReadFields(string frontmatter, int maxCharacters, int maxDepth, Func<string, Exception?, Exception> error)
    {
        ArgumentNullException.ThrowIfNull(frontmatter);
        ArgumentNullException.ThrowIfNull(error);
        if (frontmatter.Length > maxCharacters)
        {
            throw error($"The frontmatter has {frontmatter.Length} characters; at most {maxCharacters} are read.", null);
        }

        if (FlowNestingDepth(frontmatter) > maxDepth)
        {
            throw error($"The frontmatter nests more than {maxDepth} levels.", null);
        }

        JToken? root = null;
        Stack<(JContainer Container, string? PendingKey)> open = new();
        int documents = 0;

        void Add(JToken value)
        {
            if (open.Count == 0)
            {
                root = value;
                return;
            }

            (JContainer container, string? pendingKey) = open.Pop();
            switch (container)
            {
                case JArray array:
                    array.Add(value);
                    open.Push((array, null));
                    break;
                case JObject map when pendingKey is null:
                    if (value is not JValue { Type: JTokenType.String or JTokenType.Null } key)
                    {
                        throw error("The frontmatter has a key that is not text.", null);
                    }

                    string keyText = (string?)key ?? string.Empty;
                    if (map.ContainsKey(keyText))
                    {
                        throw error($"The frontmatter has the key '{keyText}' twice.", null);
                    }

                    open.Push((map, keyText));
                    break;
                case JObject map:
                    map[pendingKey!] = value;
                    open.Push((map, null));
                    break;
            }
        }

        void Push(JContainer container)
        {
            if (open.Count >= maxDepth)
            {
                throw error($"The frontmatter nests more than {maxDepth} levels.", null);
            }

            Add(container);
            open.Push((container, null));
        }

        try
        {
            Parser parser = new(new StringReader(frontmatter));
            while (parser.MoveNext())
            {
                switch (parser.Current)
                {
                    case DocumentStart when ++documents > 1:
                        throw error("The frontmatter must be a single YAML document.", null);
                    case AnchorAlias:
                        throw error("The frontmatter uses an alias (*name); aliases are not supported.", null);
                    case Scalar scalar:
                        Add(ScalarValue(scalar));
                        break;
                    case MappingStart:
                        Push(new JObject());
                        break;
                    case SequenceStart:
                        Push(new JArray());
                        break;
                    case MappingEnd or SequenceEnd:
                        open.Pop();
                        break;
                }
            }
        }
        catch (YamlException ex)
        {
            throw error($"The frontmatter is not valid YAML: {ex.Message}", ex);
        }

        return root switch
        {
            null => [],
            JObject map => map,
            JValue { Type: JTokenType.Null } => [],
            _ => throw error("The frontmatter must be a map of fields (name: ..., description: ...).", null)
        };
    }

    /// <summary>
    /// A text as a YAML scalar that reads back as the same text: a JSON string, which is a valid double-quoted YAML scalar.
    /// </summary>
    /// <param name="text">The text.</param>
    public static string Quote(string text) => Newtonsoft.Json.JsonConvert.ToString(text ?? string.Empty);

    /// <summary>A scalar as JSON: text, or a JSON null for a plain <c>null</c>, <c>~</c> or nothing.</summary>
    private static JValue ScalarValue(Scalar scalar) =>
        scalar.Style == ScalarStyle.Plain && scalar.Value is "" or "~" or "null" or "Null" or "NULL"
            ? JValue.CreateNull()
            : new JValue(scalar.Value);

    /// <summary>
    /// The deepest nesting of flow brackets (<c>[</c>, <c>{</c>), counted in one pass before any YAML reader sees the
    /// text. Brackets inside quoted text count too: telling quotes from apostrophes would need the YAML grammar, and
    /// only an absurd frontmatter has 64 of them nested in its text.
    /// </summary>
    private static int FlowNestingDepth(string text)
    {
        int depth = 0, deepest = 0;
        foreach (char c in text)
        {
            if (c is '[' or '{')
            {
                deepest = Math.Max(deepest, ++depth);
            }
            else if (c is ']' or '}')
            {
                depth = Math.Max(0, depth - 1);
            }
        }

        return deepest;
    }
}
