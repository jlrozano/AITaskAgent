using System.Text.RegularExpressions;

namespace OpenAILLmService;

/// <summary>
/// The one guess, from the model name, of whether a model is an OpenAI reasoning model (o-series, GPT-5 and later).
/// Chat completions uses it to send <c>max_completion_tokens</c> instead of <c>max_tokens</c>; the Responses API to
/// leave out <c>temperature</c>/<c>top_p</c>. The two services used to guess differently (chat missed o4, gpt-6 and
/// prefixed names such as <c>openai/o3</c>; Responses missed deployments like <c>my-gpt-5</c>). The configuration
/// still wins: <c>UseMaxCompletionTokens</c> in chat, the reasoning effort in Responses.
/// </summary>
internal static partial class OpenAIReasoningModels
{
    /// <summary>
    /// <c>gpt-5</c>/<c>gpt-6</c> anywhere in the name (an Azure deployment can wrap it), or an o-series name
    /// (<c>o</c> and a digit) at the start or after a separator, so <c>gpt-4o</c> does not count.
    /// </summary>
    [GeneratedRegex(@"gpt-[56]|(^|[^a-z0-9])o\d", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public static bool LooksLikeReasoningModel(string? model) =>
        !string.IsNullOrEmpty(model) && Pattern().IsMatch(model);
}
