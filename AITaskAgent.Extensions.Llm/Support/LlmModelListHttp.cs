using AITaskAgent.LLM.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.Net.Http.Headers;

namespace AITaskAgent.LLM.Support;

/// <summary>
/// The one HTTP path every <c>ILlmService.ListModelsAsync</c> goes through, so the safety rules live in one place:
/// redirects are not followed, each call has its own limit (<see cref="DefaultTimeout"/> unless the request says
/// otherwise), a body over <see cref="MaxBodyBytes"/> is refused, and a failure carries only the HTTP status - never
/// the key, the URL of an exception or the provider's body, which can quote the key.
/// </summary>
public static class LlmModelListHttp
{
    /// <summary>Most models a listing returns.</summary>
    public const int MaxModels = 5000;

    /// <summary>Most pages a paged listing asks for.</summary>
    public const int MaxPages = 5;

    /// <summary>Largest response body accepted: 8 MB.</summary>
    public const int MaxBodyBytes = 8 * 1024 * 1024;

    /// <summary>Limit of each call when the request sets none.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private static readonly HttpMessageHandler SharedHandler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };

    /// <summary>The name that error messages give the provider: the request's, else <paramref name="serviceName"/>.</summary>
    public static string LabelOf(LlmModelListRequest request, string serviceName)
    {
        ArgumentNullException.ThrowIfNull(request);
        return string.IsNullOrWhiteSpace(request.ProviderName) ? serviceName : request.ProviderName;
    }

    /// <summary>The failure of a service that cannot list models.</summary>
    public static LlmModelListException NotSupported(string serviceName) => new(
        LlmModelListException.NotSupported,
        $"The models of service type '{serviceName}' cannot be listed; add them by hand.");

    /// <summary><paramref name="baseUrl"/> as an absolute http(s) URL.</summary>
    /// <exception cref="LlmModelListException"><see cref="LlmModelListException.BadConfig"/>: empty, or not an http(s) URL.</exception>
    public static Uri RequireHttpUrl(string? baseUrl, string providerLabel)
    {
        string text = (baseUrl ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            throw new LlmModelListException(LlmModelListException.BadConfig, $"Provider '{providerLabel}' has no BaseUrl.");
        }

        return Uri.TryCreate(text, UriKind.Absolute, out Uri? root) && root.Scheme is "http" or "https"
            ? root
            : throw new LlmModelListException(LlmModelListException.BadConfig, $"The BaseUrl of provider '{providerLabel}' is not an http(s) URL.");
    }

    /// <summary><c>GET</c> <paramref name="url"/> and its JSON body, under the rules of this class.</summary>
    /// <param name="request">Gives the handler and the limit of the call.</param>
    /// <param name="url">The URL to ask.</param>
    /// <param name="configure">Adds the authentication header; null for none.</param>
    /// <param name="cancellationToken">The caller's cancellation (it is rethrown as it is, not as a timeout).</param>
    /// <exception cref="LlmModelListException">
    /// <see cref="LlmModelListException.Unauthorized"/> (401, 403), <see cref="LlmModelListException.Failed"/> (another
    /// status, body too large, empty or not JSON) or <see cref="LlmModelListException.Unreachable"/> (network, timeout).
    /// </exception>
    public static async Task<JToken> GetJsonAsync(
        LlmModelListRequest request,
        Uri url,
        Action<HttpRequestMessage>? configure,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(url);

        TimeSpan timeout = request.Timeout is { } t && t > TimeSpan.Zero ? t : DefaultTimeout;
        using HttpClient client = new(request.Handler ?? SharedHandler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        using HttpRequestMessage message = new(HttpMethod.Get, url);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        configure?.Invoke(message);

        try
        {
            using HttpResponseMessage response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                int status = (int)response.StatusCode;
                // Only the status: a provider's error body can quote the key.
                throw status is 401 or 403
                    ? new LlmModelListException(LlmModelListException.Unauthorized, $"The provider rejected the API key (HTTP {status}).")
                    : new LlmModelListException(LlmModelListException.Failed, $"The provider answered HTTP {status} when listing models.");
            }

            await using Stream stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            using MemoryStream buffer = new();
            byte[] chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, limit.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxBodyBytes)
                {
                    throw new LlmModelListException(LlmModelListException.Failed, "The provider's list of models is too large.");
                }

                buffer.Write(chunk, 0, read);
            }

            return Parse(buffer);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LlmModelListException(
                LlmModelListException.Unreachable,
                string.Create(CultureInfo.InvariantCulture, $"The provider did not answer within {timeout.TotalSeconds:0.###} s."));
        }
        catch (HttpRequestException)
        {
            // The exception's message can contain the URL; nothing of it is kept.
            throw new LlmModelListException(LlmModelListException.Unreachable, "The provider could not be reached (network error).");
        }
    }

    private static JToken Parse(MemoryStream buffer)
    {
        if (buffer.Length == 0)
        {
            throw new LlmModelListException(LlmModelListException.Failed, "The provider's answer is empty.");
        }

        buffer.Position = 0;
        try
        {
            using StreamReader text = new(buffer);
            // Dates stay strings and numbers stay exact: a model id shaped like a date must not be reformatted.
            using JsonTextReader reader = new(text) { DateParseHandling = DateParseHandling.None, FloatParseHandling = FloatParseHandling.Decimal };
            JToken token = JToken.ReadFrom(reader);
            return token.Type == JTokenType.Null
                ? throw new LlmModelListException(LlmModelListException.Failed, "The provider's answer is empty.")
                : token;
        }
        catch (JsonException)
        {
            // Neither the body nor the parser's message (which quotes it) is kept.
            throw new LlmModelListException(LlmModelListException.Failed, "The provider's answer is not valid JSON.");
        }
    }

    /// <summary>The text of a JSON string value; null for anything else.</summary>
    public static string? Text(JToken? token) => token is JValue { Type: JTokenType.String } value ? value.Value<string>() : null;

    /// <summary>A whole number of tokens from a JSON number; null when absent, not a number, zero, negative or out of range.</summary>
    public static int? Tokens(JToken? token)
    {
        if (token is not JValue { Type: JTokenType.Integer or JTokenType.Float } value)
        {
            return null;
        }

        try
        {
            decimal number = value.Value<decimal>();
            return number is > 0 and <= int.MaxValue ? (int)number : null;
        }
        catch (Exception ex) when (ex is OverflowException or FormatException or InvalidCastException)
        {
            return null;
        }
    }

    /// <summary>
    /// USD per million tokens from a price per token, written as a JSON string or number. Null when absent, not a
    /// number or negative (a provider's mark for "varies").
    /// </summary>
    public static decimal? PerMillionFromPerToken(JToken? token)
    {
        decimal? perToken = token switch
        {
            JValue { Type: JTokenType.String } text
                when decimal.TryParse(text.Value<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal parsed) => parsed,
            JValue { Type: JTokenType.Integer or JTokenType.Float } number => SafeDecimal(number),
            _ => null
        };

        if (perToken is not { } price || price < 0)
        {
            return null;
        }

        try
        {
            // G29 drops the trailing zeros the multiplication leaves (0.0000025 * 1,000,000 = 2.5000000).
            return decimal.Parse((price * 1_000_000m).ToString("G29", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        catch (OverflowException)
        {
            return null;
        }
    }

    private static decimal? SafeDecimal(JValue value)
    {
        try
        {
            return value.Value<decimal>();
        }
        catch (Exception ex) when (ex is OverflowException or FormatException or InvalidCastException)
        {
            return null;
        }
    }

    /// <summary>The models without duplicate names (the first wins), sorted by name ignoring case, at most <see cref="MaxModels"/>.</summary>
    public static IReadOnlyList<LlmModelInfo> Sorted(IEnumerable<LlmModelInfo> models)
    {
        ArgumentNullException.ThrowIfNull(models);
        return [.. models
            .DistinctBy(m => m.Name, StringComparer.Ordinal)
            .Take(MaxModels)
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)];
    }
}
