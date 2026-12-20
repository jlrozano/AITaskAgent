using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using AITaskAgent.LLM.Models;

namespace KitsDemo.Tools;

/// <summary>
/// A fetch that was refused or failed; the message is meant for the model. An expected failure of the tool
/// (<see cref="ToolErrorException"/>): logged as one warning, without a stack trace.
/// </summary>
public sealed class WebFetchException(string message) : ToolErrorException(message);

/// <summary>
/// Downloads an http(s) page and returns its main content as Markdown: bounded in size and time, redirects followed by hand (at most 5) and
/// checked hop by hop with <see cref="UrlGuard"/>.
/// </summary>
public sealed partial class WebFetcher
{
    public const int MaxBytes = 1_000_000;

    /// <summary>The characters of text returned when the configuration says nothing (<c>KitsDemo:WebFetch:MaxChars</c>).</summary>
    public const int DefaultMaxChars = 12_000;
    private const int MaxRedirects = 5;

    private readonly HttpClient _http;

    /// <param name="timeout">Per request; default 15 s.</param>
    /// <param name="handler">Only for tests. Without it, <see cref="CreateHandler"/>.</param>
    /// <param name="maxChars">The most characters of page text returned; default <see cref="DefaultMaxChars"/>.</param>
    public WebFetcher(HttpMessageHandler? handler = null, TimeSpan? timeout = null, int? maxChars = null)
    {
        _http = new HttpClient(handler ?? CreateHandler(), disposeHandler: true) { Timeout = timeout ?? TimeSpan.FromSeconds(15) };
        MaxChars = maxChars is > 0 ? maxChars.Value : DefaultMaxChars;
    }

    /// <summary>The most characters of page text a fetch returns (the URL and title lines and the truncation note aside).</summary>
    public int MaxChars { get; }

    /// <summary>
    /// The handler of a real fetcher: no automatic redirects (each hop is checked here), no proxy, sockets that refuse private addresses
    /// (<see cref="UrlGuard.ConnectAsync"/>), and gzip, deflate and brotli decompressed (some servers compress even when not asked). The
    /// <see cref="MaxBytes"/> limit counts the decompressed bytes, so a small compressed body cannot blow up past it.
    /// </summary>
    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        ConnectCallback = UrlGuard.ConnectAsync,
        AutomaticDecompression = DecompressionMethods.All,
    };

    /// <summary>Title and text of the page at <paramref name="url"/>. Throws <see cref="WebFetchException"/> when it is refused or fails.</summary>
    public async Task<string> FetchAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out Uri? current))
        {
            throw new WebFetchException("The URL is not a valid absolute URL.");
        }

        for (int hop = 0; ; hop++)
        {
            if (await UrlGuard.CheckAsync(current, ct) is { } refusal)
            {
                throw new WebFetchException("Blocked: " + refusal + ".");
            }

            using HttpRequestMessage request = new(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd("KitsDemo/1.0 (+web_fetch)");
            request.Headers.Accept.ParseAdd("text/html,text/plain,application/json;q=0.9,*/*;q=0.1");
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException e)
            {
                throw new WebFetchException("The request failed: " + e.Message);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new WebFetchException("The request timed out.");
            }

            using (response)
            {
                if (response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.RedirectMethod
                    or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (response.Headers.Location is not { } location || hop >= MaxRedirects)
                    {
                        throw new WebFetchException("Too many redirects, or a redirect without a destination.");
                    }

                    current = location.IsAbsoluteUri ? location : new Uri(current, location);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new WebFetchException($"The server answered {(int)response.StatusCode} {response.ReasonPhrase}.");
                }

                string mediaType = response.Content.Headers.ContentType?.MediaType ?? "text/html";
                bool html = mediaType is "text/html" or "application/xhtml+xml";
                if (!html && !mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) && !mediaType.EndsWith("json", StringComparison.OrdinalIgnoreCase) && !mediaType.EndsWith("xml", StringComparison.OrdinalIgnoreCase))
                {
                    throw new WebFetchException($"The content type {mediaType} is not text.");
                }

                (string body, bool partial) = await ReadBoundedAsync(response, ct);
                string text = body.Trim();
                string? title = null;
                if (html)
                {
                    (text, title) = ExtractMarkdown(body, current);
                }
                StringBuilder result = new();
                result.Append("URL: ").AppendLine(current.ToString());
                if (!string.IsNullOrWhiteSpace(title))
                {
                    result.Append("Title: ").AppendLine(title);
                }

                result.AppendLine();
                result.Append(Bounded(text, partial));
                return result.ToString();
            }
        }
    }

    /// <summary>
    /// The text cut to <see cref="MaxChars"/>, with a note that says so and how much there was; also a note when the
    /// download itself stopped at <see cref="MaxBytes"/> (<paramref name="partial"/>), since then the page was longer.
    /// </summary>
    internal string Bounded(string text, bool partial)
    {
        string more = partial ? "+" : string.Empty;
        if (text.Length > MaxChars)
        {
            int cut = char.IsHighSurrogate(text[MaxChars - 1]) ? MaxChars - 1 : MaxChars;
            string total = text.Length.ToString("N0", CultureInfo.InvariantCulture) + more;
            return text[..cut] + $"\n\n[Truncated: showing the first {cut.ToString("N0", CultureInfo.InvariantCulture)} of {total} characters.]";
        }

        return partial
            ? text + $"\n\n[Truncated: the page is larger than {MaxBytes.ToString("N0", CultureInfo.InvariantCulture)} bytes; only that part was read.]"
            : text;
    }

    /// <summary>The body, read up to <see cref="MaxBytes"/>; <c>Partial</c> when there was more.</summary>
    private static async Task<(string Body, bool Partial)> ReadBoundedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using Stream stream = await response.Content.ReadAsStreamAsync(ct);
        using MemoryStream buffer = new();
        byte[] chunk = new byte[16 * 1024];
        int read;
        bool partial = false;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            int room = (int)(MaxBytes - buffer.Length);
            buffer.Write(chunk, 0, Math.Min(read, room));
            if (read > room)
            {
                partial = true;
                break;
            }
        }

        Encoding encoding = Encoding.UTF8;
        if (response.Content.Headers.ContentType?.CharSet is { } charset)
        {
            try { encoding = Encoding.GetEncoding(charset.Trim('"')); } catch (ArgumentException) { }
        }

        return (encoding.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), partial);
    }

    [GeneratedRegex("<(script|style|noscript|svg|head|template|iframe)\\b.*?</\\1\\s*>|<!--.*?-->", RegexOptions.Singleline | RegexOptions.IgnoreCase, 2000)]
    private static partial Regex Noise();

    [GeneratedRegex("<title[^>]*>(.*?)</title>", RegexOptions.Singleline | RegexOptions.IgnoreCase, 2000)]
    private static partial Regex TitleTag();

    [GeneratedRegex("\\n\\s*\\n\\s*(\\n\\s*)+")]
    private static partial Regex BlankLines();

    private static readonly ReverseMarkdown.Converter Markdown = CreateConverter();

    private static ReverseMarkdown.Converter CreateConverter()
    {
        ReverseMarkdown.Config config = new() { GithubFlavored = true };
        config.Tags.Unknown = ReverseMarkdown.Config.UnknownTagsOption.Bypass;
        config.Formatting.RemoveComments = true;
        config.Links.SmartHref = true;
        return new ReverseMarkdown.Converter(config);
    }

    /// <summary>
    /// The main content of an HTML page as Markdown: SmartReader (a port of Mozilla Readability) picks the article and drops navigation and
    /// ads, ReverseMarkdown turns it into Markdown. When the page has no article (a listing, an app shell) the whole body goes through
    /// ReverseMarkdown, once scripts, styles and comments are removed.
    /// </summary>
    public static (string Text, string? Title) ExtractMarkdown(string html, Uri url)
    {
        string? title = null;
        string? content = null;
        try
        {
            SmartReader.Article article = SmartReader.Reader.ParseArticle(url.ToString(), html);
            title = article.Title;
            content = article.IsReadable ? article.Content : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Readability could not parse it: fall back to the whole page.
        }

        string markdown = Markdown.Convert(content ?? Noise().Replace(html, " "));
        title ??= TitleOf(html);
        return (BlankLines().Replace(markdown, "\n\n").Trim(), string.IsNullOrWhiteSpace(title) ? TitleOf(html) : title);
    }

    /// <summary>The content of the <c>&lt;title&gt;</c> element, or null.</summary>
    public static string? TitleOf(string html)
    {
        Match m = TitleTag().Match(html);
        return m.Success ? System.Text.RegularExpressions.Regex.Replace(WebUtility.HtmlDecode(m.Groups[1].Value), "\\s+", " ").Trim() : null;
    }
}
