using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Serialization;

namespace AITaskAgent.Support.Template;

/// <summary>Renders templates with <c>{{ ... }}</c> placeholders, pipe filters and file includes.</summary>
public sealed partial class TinyTemplateRendered : ITemplateRendered
{
    // {{ property }} / {{ object.property }} / {{ dict['Key'] }}
    // Supports pipes: {{ value | filter }} / {{ value | filter "arg" }}
    // Supports the legacy default: {{ value ?? fallback }}
    private static readonly Regex TemplatePattern = TemplateRegex();

    private static readonly Regex FileIncludePattern = FileIncludeRegex();

    private static readonly Regex ScribanIncludePattern = ScribanIncludeRegex();

    private static readonly Regex ScribanCommentPattern = ScribanCommentRegex();

    /// <summary>Deepest chain of nested includes; a deeper one is treated as a runaway (audit 2026-11-15, A3).</summary>
    internal const int MaxIncludeDepth = 32;

    // Files being included on this thread, outermost first. Rendering is synchronous, so a thread-local chain follows the
    // recursion of ResolveFileInclude → RenderInternal without threading it through every signature. Without it, a file that
    // includes itself (or A → B → A) recursed until a StackOverflowException, which cannot be caught and ends the process.
    [ThreadStatic]
    private static List<string>? _includeChain;

    // Serializer that lowercases C# property names (SomeProperty → someproperty).
    // Dictionaries keep their keys literally; they are read with ['Key'] (or case-insensitively, see SelectTokenIgnoreCase).
    private static readonly JsonSerializer LowercaseSerializer = JsonSerializer.Create(new JsonSerializerSettings
    {
        ContractResolver = new DefaultContractResolver
        {
            NamingStrategy = new LowercaseNamingStrategy()
        },
        ReferenceLoopHandling = ReferenceLoopHandling.Ignore
    });

    /// <summary>
    /// Renders <paramref name="template"/> against <paramref name="obj"/>: removes <c>{{# ... #}}</c> comments, resolves
    /// <c>{{ include 'path' }}</c>, interpolates <c>{{ path }}</c> placeholders (with <c>| filter</c> chains and
    /// <c>?? default</c>), then resolves legacy <c>@[path]</c> includes. A null or blank template, or one longer than
    /// 2,000,000 characters, is returned unchanged; Scriban directives (<c>for</c>, <c>if</c>, <c>end</c>...) are left as written.
    /// </summary>
    /// <param name="template">Template text.</param>
    /// <param name="obj">Model; properties are lowercased, dictionary keys stay literal.</param>
    /// <param name="strictMode">
    /// Throw when an include fails (missing file, outside <paramref name="baseDirectory"/>, cycle, too deep). Without it a
    /// missing include is left in place and any other include failure renders as <c>[Error reading path]</c>.
    /// </param>
    /// <param name="baseDirectory">
    /// Base for relative includes, and the folder every include must stay inside; null means the working directory, with
    /// no confinement (absolute paths are accepted).
    /// </param>
    /// <param name="logger">
    /// Optional. When supplied, a <c>{{ placeholder }}</c> that resolves to nothing (and has no
    /// <c>??</c> default) leaves a warning with its name; the rendered text is unchanged.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="obj"/> is null and the template is not blank.</exception>
    public static string Render(string template, object obj, bool strictMode = false, string? baseDirectory = null, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return template;
        }

        ArgumentNullException.ThrowIfNull(obj);

        // C# properties → lowercase. Dictionary keys → literal.
        var jToken = JToken.FromObject(obj, LowercaseSerializer);
        return RenderInternal(template, jToken, strictMode, baseDirectory, logger);
    }

    string ITemplateRendered.Render(string template, object obj) => Render(template, obj, false);

    /// <summary>
    /// The model as the renderer sees it (C# properties lowercased, dictionary keys literal), for
    /// callers that look a value up instead of rendering text.
    /// </summary>
    internal static JToken ToModelToken(object obj) => JToken.FromObject(obj, LowercaseSerializer);

    private static string RenderInternal(string template, JToken rootToken, bool strictMode, string? baseDirectory = null, ILogger? logger = null)
    {
        if (string.IsNullOrEmpty(template) || template.Length > 2_000_000)
        {
            return template;
        }

        // Pass 0: remove {{# ... #}} comments
        var result = ScribanCommentPattern.Replace(template, string.Empty);

        // Pass 1: {{ include 'path' }}
        result = ScribanIncludePattern.Replace(result, match =>
        {
            var rawPath = match.Groups[1].Value.Trim();
            return ResolveFileInclude(rawPath, match.Value, rootToken, strictMode, baseDirectory, logger);
        });

        // Pass 2: interpolation {{ property }} / {{ property | filter }} / {{ dict['Key'] }}
        result = TemplatePattern.Replace(result, match =>
        {
            var expr = match.Groups[1].Value.Trim();
            var pipeExpr = match.Groups[2].Success ? match.Groups[2].Value.Trim() : null;
            var defaultVal = match.Groups[3].Success ? match.Groups[3].Value.Trim() : null;

            if (IsScribanDirective(expr))
            {
                return match.Value;
            }

            try
            {
                // Convert the Scriban syntax dict['Key'] → JPath dict.Key
                var jpath = ToJPath(expr);
                var token = rootToken.SelectToken(jpath) ?? SelectTokenIgnoreCase(rootToken, jpath);
                List<(string Name, string Arg)> filters = pipeExpr is null ? [] : ParseFilters(pipeExpr, logger);
                bool hasDefaultFilter = filters.Any(f => f.Name == "default");

                if (token is null or { Type: JTokenType.Null })
                {
                    if (token is null && defaultVal is null && !hasDefaultFilter)
                    {
                        logger?.LogWarning("Template placeholder '{Placeholder}' did not resolve to a value and was rendered empty.", expr);
                    }

                    // A missing value used to skip the filters, so `| default "x"` never applied to the
                    // one case it exists for. Without a `default` filter nothing changes.
                    if (!hasDefaultFilter)
                    {
                        return defaultVal ?? string.Empty;
                    }

                    token = new JValue(string.Empty);
                }

                return filters.Count == 0 ? token.ToString() : ApplyPipeFilters(token, filters, logger);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Template placeholder '{Placeholder}' could not be rendered and was left as written.", expr);
                return defaultVal ?? match.Value;
            }
        });

        // Pass 3: @[path] includes (legacy)
        // ACCEPTED RISK (audit 2026-11-15, C1; owner's decision 2026-11-16): this pass runs AFTER interpolation on
        // purpose, so a step can make the next one include a file by returning "@[path]" inside a value such as
        // {{ input.content }}. The flip side: any interpolated text (a tool result, a file read from a third-party
        // repository) that contains "@[path]" to an existing file also gets that file into the prompt; with
        // baseDirectory null, absolute paths are accepted. Do not reorder or restrict this pass without checking
        // which pipelines rely on it. Callers that interpolate untrusted text neutralize "@[" themselves
        // (e.g. report verification, document facets, analysis profiles).
        result = FileIncludePattern.Replace(result, match =>
        {
            var rawPath = match.Groups[1].Value.Trim();
            var cleanPath = rawPath.Trim('[', ']', '@', ' ', '\t', '\r', '\n');
            return ResolveFileInclude(cleanPath, match.Value, rootToken, strictMode, baseDirectory, logger);
        });

        return result;
    }

    /// <summary>
    /// Resolves a JPath segment by segment, matching each property name case-insensitively
    /// (the caller tries the exact <c>SelectToken</c> first).
    /// </summary>
    /// <remarks>
    /// Needed because one path can mix two conventions: C# properties are serialized in lower case
    /// (<c>Content</c> → <c>content</c>) while dictionary keys keep their literal form. Neither
    /// <c>SelectToken(path)</c> nor <c>SelectToken(path.ToLower())</c> resolves <c>{{Data.OriginalKey}}</c>: the
    /// first trips over <c>Data</c> and the second over <c>OriginalKey</c>. Going segment by segment, each part
    /// resolves with its own convention.
    /// </remarks>
    internal static JToken? SelectTokenIgnoreCase(JToken root, string jpath)
    {
        JToken? current = root;

        foreach (var segment in jpath.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current is null)
            {
                return null;
            }

            // A segment may carry array indices attached to it: items[0][1]
            var name = segment;
            var bracket = segment.IndexOf('[');
            var indices = "";
            if (bracket >= 0)
            {
                name = segment[..bracket];
                indices = segment[bracket..];
            }

            if (name.Length > 0)
            {
                if (current is not JObject obj)
                {
                    return null;
                }

                current = obj.GetValue(name, StringComparison.OrdinalIgnoreCase);
            }

            if (indices.Length > 0 && current is not null)
            {
                current = current.SelectToken("$" + indices);
            }
        }

        return current;
    }

    /// <summary>
    /// Converts a Scriban expression to a JPath that SelectToken accepts.
    /// dict['Key']   → dict.Key
    /// dict["Key"]   → dict.Key
    /// input.arr[0]  → input.arr[0]  (numeric index, already a valid JPath)
    /// context.mykey → context.mykey (unchanged)
    /// </summary>
    private static string ToJPath(string expr)
    {
        var result = PipeFilterRegex().Replace(expr, ".$1");
        result = result.Replace("..", ".");
        return result.TrimStart('.');
    }

    private static bool IsScribanDirective(string expr)
    {
        var keyword = expr.Split(' ')[0].ToLowerInvariant();
        return keyword is "for" or "end" or "if" or "else" or "elsif"
                       or "func" or "ret" or "break" or "continue"
                       or "capture" or "wrap" or "with";
    }

    /// <summary>
    /// Splits <c>upcase | default "x"</c> into its filters (name lowercased, quoted argument). A segment
    /// that is not <c>name</c> or <c>name "arg"</c> is skipped with a warning.
    /// </summary>
    private static List<(string Name, string Arg)> ParseFilters(string pipeExpr, ILogger? logger)
    {
        List<string> segments = [];
        StringBuilder current = new();
        char quote = '\0';
        foreach (char c in pipeExpr)
        {
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '|')
            {
                segments.Add(current.ToString());
                current.Clear();
                continue;
            }

            current.Append(c);
        }

        segments.Add(current.ToString());

        List<(string Name, string Arg)> filters = [];
        foreach (string segment in segments)
        {
            var match = FilterSegmentRegex().Match(segment);
            if (!match.Success)
            {
                logger?.LogWarning("Template filter '{Filter}' is not valid and was ignored.", segment.Trim());
                continue;
            }

            filters.Add((match.Groups[1].Value.ToLowerInvariant(), match.Groups[2].Success ? match.Groups[2].Value : string.Empty));
        }

        return filters;
    }

    /// <summary>
    /// Applies the filters in order, each to the previous one's text. Only the first used to apply,
    /// the rest of the chain was dropped silently. An unknown filter leaves the value as it is, with a warning.
    /// </summary>
    private static string ApplyPipeFilters(JToken token, List<(string Name, string Arg)> filters, ILogger? logger)
    {
        JToken current = token;
        foreach ((string name, string arg) in filters)
        {
            string? text = ApplyPipeFilter(current, name, arg);
            if (text is null)
            {
                logger?.LogWarning("Template filter '{Filter}' is unknown and was ignored.", name);
                continue;
            }

            current = new JValue(text);
        }

        return current.ToString();
    }

    private static string? ApplyPipeFilter(JToken token, string filterName, string arg)
    {
        return filterName switch
        {
            "json" or "object.json" => token.ToString(
                                          arg is "indent" or "indented"
                                              ? Formatting.Indented
                                              : Formatting.None),
            "yaml" or "object.yaml" => SerializeToYaml(token),
            "upcase" => token.ToString().ToUpperInvariant(),
            "downcase" => token.ToString().ToLowerInvariant(),
            "capitalize" => Capitalize(token.ToString()),
            "strip" or "strip_newlines" => token.ToString().Trim(),
            "date" => token.Type == JTokenType.Date
                                          ? token.ToObject<DateTime>().ToString(arg)
                                          : token.ToString(),
            "default" => string.IsNullOrEmpty(token.ToString()) ? arg : token.ToString(),
            "csv" => FormatAsCsv(token),
            "size" => token switch
            {
                JArray a => a.Count.ToString(),
                JObject o => o.Count.ToString(),
                _ => token.ToString().Length.ToString()
            },
            _ => null
        };
    }

    private static string Capitalize(string s) =>
        string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static string ResolveFileInclude(
        string rawPath, string originalMatch,
        JToken rootToken, bool strictMode, string? baseDirectory, ILogger? logger = null)
    {
        var filePath = rawPath;
        try
        {
            filePath = filePath
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);

            var resolvedBase = baseDirectory ?? Directory.GetCurrentDirectory();
            if (!Path.IsPathRooted(filePath))
            {
                filePath = Path.Combine(resolvedBase, filePath);
            }

            filePath = Path.GetFullPath(filePath);

            if (baseDirectory is not null)
            {
                var safeBase = Path.GetFullPath(baseDirectory);
                if (!safeBase.EndsWith(Path.DirectorySeparatorChar))
                {
                    safeBase += Path.DirectorySeparatorChar;
                }

                if (!filePath.StartsWith(safeBase, StringComparison.OrdinalIgnoreCase))
                {
                    throw new UnauthorizedAccessException(
                        $"File include path '{rawPath}' resolves outside the allowed base directory '{baseDirectory}'.");
                }
            }

            if (!File.Exists(filePath))
            {
                return strictMode ? throw new FileNotFoundException($"Included template file not found: {filePath}", filePath) : originalMatch;
            }

            List<string> chain = _includeChain ??= [];
            if (chain.Contains(filePath, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Template include cycle: {string.Join(" -> ", chain.Select(Path.GetFileName))} -> {Path.GetFileName(filePath)}.");
            }

            if (chain.Count >= MaxIncludeDepth)
            {
                throw new InvalidOperationException($"Template includes nested deeper than {MaxIncludeDepth} levels at '{rawPath}'.");
            }

            chain.Add(filePath);
            try
            {
                return RenderInternal(File.ReadAllText(filePath), rootToken, strictMode, baseDirectory, logger);
            }
            finally
            {
                chain.RemoveAt(chain.Count - 1);
            }
        }
        catch (Exception ex)
        {
            if (strictMode)
            {
                throw;
            }

            // To the logger, not Console (a library has no business writing to the host's console), and
            // the path as the template wrote it: the resolved absolute path used to end up in the prompt.
            logger?.LogWarning(ex, "Template include '{Path}' could not be read: {Error}", rawPath, ex.Message);
            return $"[Error reading {rawPath}]";
        }
    }

    private static string FormatAsCsv(JToken token)
    {
        if (token is not JArray array || array.Count == 0)
        {
            return token.ToString();
        }

        StringBuilder sb = new();
        if (array[0] is JObject firstObj)
        {
            var headers = firstObj.Properties().Select(p => p.Name).ToArray();
            sb.AppendLine(string.Join(",", headers));
            foreach (var item in array.OfType<JObject>())
            {
                sb.AppendLine(string.Join(",", headers.Select(h => EscapeCsvValue(item[h]?.ToString() ?? ""))));
            }
        }
        else
        {
            foreach (var item in array)
            {
                sb.AppendLine(EscapeCsvValue(item.ToString()));
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static string EscapeCsvValue(string v) =>
        v.Contains(',') || v.Contains('"') || v.Contains('\n')
            ? $"\"{v.Replace("\"", "\"\"")}\""
            : v;

    private static string SerializeToYaml(JToken token)
    {
        var serializer = new SerializerBuilder()
            .DisableAliases()
            .Build();

        // YamlDotNet does not know JToken: it walked it as an IEnumerable<JToken>, so every scalar
        // came out as [] ({"a": 1} rendered "a: []"). Plain .NET values serialize as expected.
        return serializer.Serialize(ToPlainValue(token));
    }

    private static object? ToPlainValue(JToken token) => token switch
    {
        JObject obj => obj.Properties().ToDictionary(p => p.Name, p => ToPlainValue(p.Value)),
        JArray array => array.Select(ToPlainValue).ToList(),
        JValue value => value.Value,
        _ => token.ToString()
    };

    [GeneratedRegex(@"\[['""](.*?)['""]\]")]
    private static partial Regex PipeFilterRegex();
    [GeneratedRegex(@"^\s*(\w[\w.]*)\s*(?:[""']([^""']*)[""'])?\s*$")]
    private static partial Regex FilterSegmentRegex();
    [GeneratedRegex(@"\{\{-?\s*([^}|?{]+?)\s*(?:\|\s*([^}?""']+(?:""[^""]*""|'[^']*')?[^}?]*))?(?:\?\?\s*([^}]+?))?\s*-?\}\}", RegexOptions.Compiled)]
    private static partial Regex TemplateRegex();
    [GeneratedRegex(@"@\[\s*([^\]\s]+)\s*\]", RegexOptions.Compiled)]
    private static partial Regex FileIncludeRegex();
    [GeneratedRegex(@"\{\{-?\s*include\s+['""]([^'""]+)['""]\s*-?\}\}", RegexOptions.IgnoreCase | RegexOptions.Compiled, "es-ES")]
    private static partial Regex ScribanIncludeRegex();
    [GeneratedRegex(@"\{\{-?\s*#[^#]*#\s*-?\}\}", RegexOptions.Compiled)]
    private static partial Regex ScribanCommentRegex();
}

/// <summary>
/// NamingStrategy that turns C# property names into plain lower case.
/// SomeProperty → someproperty
/// Dictionaries do NOT go through it: their keys are used literally.
/// </summary>
internal sealed class LowercaseNamingStrategy : NamingStrategy
{
    protected override string ResolvePropertyName(string name) => name.ToLowerInvariant();
}