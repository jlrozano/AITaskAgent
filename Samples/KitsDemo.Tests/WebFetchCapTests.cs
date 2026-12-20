using System.Net;
using System.Text;
using KitsDemo.Tools;

namespace KitsDemo.Tests;

/// <summary>The cap of <c>web_fetch</c>: what it returns is cut to <see cref="WebFetcher.MaxChars"/>, and the result says so.</summary>
public sealed class WebFetchCapTests
{
    private static WebFetcher Fetcher(string body, string mediaType, int? maxChars = null) =>
        new(new Stub(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) }), maxChars: maxChars);

    [Fact]
    public async Task A_long_text_is_cut_to_the_cap_with_a_note_of_how_much_there_was()
    {
        string body = string.Concat(Enumerable.Range(0, 5000).Select(i => (i % 10).ToString()));
        string result = await Fetcher(body, "text/plain", maxChars: 1000).FetchAsync("http://93.184.216.34/source", CancellationToken.None);
        result = result.ReplaceLineEndings("\n");

        Assert.EndsWith("\n\n[Truncated: showing the first 1,000 of 5,000 characters.]", result, StringComparison.Ordinal);
        string text = result[(result.IndexOf("\n\n", StringComparison.Ordinal) + 2)..result.LastIndexOf("\n\n", StringComparison.Ordinal)];
        Assert.Equal(body[..1000], text);
    }

    [Fact]
    public async Task A_page_longer_than_the_download_limit_says_that_there_was_more()
    {
        string body = new('a', WebFetcher.MaxBytes + 200_000);
        string result = await Fetcher(body, "text/plain").FetchAsync("http://93.184.216.34/huge", CancellationToken.None);

        Assert.EndsWith($"[Truncated: showing the first 12,000 of 1,000,000+ characters.]", result, StringComparison.Ordinal);
        Assert.True(result.Length < WebFetcher.DefaultMaxChars + 200, result.Length.ToString());
    }

    [Fact]
    public async Task A_long_html_page_is_converted_then_cut()
    {
        string paragraphs = string.Concat(Enumerable.Range(0, 400).Select(i => $"<p>Paragraph {i} of the article, with enough words to be read as content by the readability heuristics.</p>"));
        string html = $"<html><head><title>Spec</title><script>var x = 1;</script></head><body><article><h1>Spec</h1>{paragraphs}</article></body></html>";
        string result = await Fetcher(html, "text/html", maxChars: 2000).FetchAsync("http://93.184.216.34/spec", CancellationToken.None);

        Assert.Contains("Title: Spec", result, StringComparison.Ordinal);
        Assert.Contains("Paragraph 0 of the article", result, StringComparison.Ordinal);
        Assert.DoesNotContain("<p>", result, StringComparison.Ordinal);
        Assert.Matches(@"\[Truncated: showing the first 2,000 of [0-9,]+ characters\.\]$", result);
    }

    [Fact]
    public async Task A_short_page_has_no_note_and_the_description_names_the_real_cap()
    {
        string result = await Fetcher("short text", "text/plain").FetchAsync("http://93.184.216.34/short", CancellationToken.None);
        result = result.ReplaceLineEndings("\n");

        Assert.EndsWith("\n\nshort text", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Truncated", result, StringComparison.Ordinal);
        Assert.Contains("cut to 500 characters", new WebFetchTool(new WebFetcher(maxChars: 500)).Description, StringComparison.Ordinal);
        Assert.Equal(WebFetcher.DefaultMaxChars, new WebFetcher(maxChars: 0).MaxChars);
    }

    private sealed class Stub(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond());
    }
}
