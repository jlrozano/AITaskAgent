using System.Text.Json.Nodes;
using AITaskAgent.LLM.Configuration;

namespace KitsDemo.Agents;

/// <summary>
/// The secrets of the environment a flow runs in (every API key of every provider, profile and fallback, and the key of the
/// search engine), and what keeps them out of every text the agent flows send to the client: the events of the session
/// log and the body of <c>GET /state</c>. A secret shorter than 4 characters is not taken (it would match ordinary text).
/// </summary>
/// <remarks>
/// A model never sees a key, so a key only reaches a text through an error message (a provider that echoes its request,
/// a tool that echoes its URL, a model that repeats what the user pasted). Each text is checked on its own; the deltas
/// of a model are checked as a stream: the end of a delta that may be the start of a secret is held back until the next
/// one says whether it is (<see cref="Holdback"/>), so a key split across deltas is caught too, live and joined.
/// </remarks>
public sealed class AgentFlowRedactor
{
    /// <summary>What a secret is replaced with.</summary>
    public const string Mask = "***";

    private const int MinLength = 4;

    // Longest first: a key that contains another is replaced whole.
    private readonly string[] _secrets;

    /// <summary>A redactor for these secrets (empty, null and short ones are ignored).</summary>
    public AgentFlowRedactor(IEnumerable<string?> secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        _secrets = [.. secrets.Where(s => s is { Length: >= MinLength }).Select(s => s!).Distinct(StringComparer.Ordinal).OrderByDescending(s => s.Length)];
    }

    /// <summary>A redactor with no secrets: it leaves every text as it is.</summary>
    public static AgentFlowRedactor None { get; } = new([]);

    /// <summary>The secrets it hides.</summary>
    public IReadOnlyList<string> Secrets => _secrets;

    /// <summary>
    /// The secrets of an environment: the API key of every provider, of the provider of every profile and of every fallback
    /// of a profile, plus <paramref name="extra"/> (keys the host holds outside the LLM configuration).
    /// </summary>
    public static IEnumerable<string?> Of(LlmEnvironment? environment, params string?[] extra)
    {
        if (environment is not null)
        {
            foreach (LlmProvider provider in environment.Providers.Values)
            {
                yield return provider.ApiKey;
            }

            foreach (LlmProfile profile in environment.Profiles.Values.Concat(environment.Agents.Values.Select(a => a.Profile)))
            {
                yield return profile.Provider?.ApiKey;
                foreach (LlmFallback fallback in profile.Fallbacks ?? [])
                {
                    yield return fallback.Provider?.ApiKey;
                }
            }
        }

        foreach (string? key in extra)
        {
            yield return key;
        }
    }

    /// <summary>This redactor and <paramref name="other"/>'s secrets together.</summary>
    public AgentFlowRedactor With(AgentFlowRedactor other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return other._secrets.All(s => _secrets.Contains(s, StringComparer.Ordinal)) ? this : new AgentFlowRedactor(_secrets.Concat(other._secrets));
    }

    /// <summary>
    /// How many characters at the end of <paramref name="text"/> could be the start of a secret that the next piece of a
    /// stream would complete (the longest suffix that is a proper prefix of a secret); 0 when none. A stream of deltas holds
    /// them back until it knows (<see cref="AgentFlowEventTranslator"/>).
    /// </summary>
    public int Holdback(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        int longest = 0;
        foreach (string secret in _secrets)
        {
            for (int length = Math.Min(secret.Length - 1, text.Length); length > longest; length--)
            {
                if (string.CompareOrdinal(text, text.Length - length, secret, 0, length) == 0)
                {
                    longest = length;
                    break;
                }
            }
        }

        return longest;
    }

    /// <summary>The text with every secret replaced by <see cref="Mask"/>.</summary>
    public string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (string secret in _secrets)
        {
            if (text.Contains(secret, StringComparison.Ordinal))
            {
                text = text.Replace(secret, Mask, StringComparison.Ordinal);
            }
        }

        return text;
    }

    /// <summary>The JSON with every string (values and property names) redacted; the same node when it has no secret.</summary>
    public JsonNode? Redact(JsonNode? node)
    {
        if (node is null || _secrets.Length == 0)
        {
            return node;
        }

        switch (node)
        {
            case JsonValue value when value.TryGetValue(out string? s):
                string redacted = Redact(s);
                return redacted == s ? node : JsonValue.Create(redacted);
            case JsonObject obj:
                foreach (KeyValuePair<string, JsonNode?> pair in obj.ToList())
                {
                    JsonNode? child = Redact(pair.Value);
                    string key = Redact(pair.Key);
                    if (key != pair.Key)
                    {
                        // Removed first: the node is then free to go under its new name.
                        obj.Remove(pair.Key);
                        obj[key] = child;
                    }
                    else if (!ReferenceEquals(child, pair.Value))
                    {
                        obj[pair.Key] = child;
                    }
                }

                return obj;
            case JsonArray array:
                for (int i = 0; i < array.Count; i++)
                {
                    JsonNode? child = Redact(array[i]);
                    if (!ReferenceEquals(child, array[i]))
                    {
                        array[i] = child;
                    }
                }

                return array;
            default:
                return node;
        }
    }
}
