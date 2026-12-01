using Microsoft.Extensions.Configuration;
using System.Net;
using System.Text;
using WorkflowDesigner.Core.Packages;
using WorkflowDesignerWeb.Hosting;

namespace WorkflowDesignerWeb.Tests;

/// <summary>Host filtering, cross-site guard, JSON-only bodies, body size, loopback URLs and the CSP.</summary>
public sealed class SecurityTests : IClassFixture<WebTestFactory>
{
    private readonly WebTestFactory _factory;
    private readonly HttpClient _client;

    public SecurityTests(WebTestFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private static HttpRequestMessage Request(HttpMethod method, string url, string? host = null, string? site = null, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = content };
        if (host != null)
        {
            request.Headers.Host = host;
        }

        if (site != null)
        {
            request.Headers.Add("Sec-Fetch-Site", site);
        }

        return request;
    }

    // ── Host ─────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("evil.example.com")]
    [InlineData("evil.example.com:5190")]
    [InlineData("127.0.0.1.evil.com")]
    public async Task A_foreign_host_header_is_rejected(string host)
    {
        var response = await _client.SendAsync(Request(HttpMethod.Get, "/api/catalog", host));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("localhost:5174")]
    [InlineData("127.0.0.1:5190")]
    [InlineData("[::1]:5190")]
    public async Task Loopback_host_headers_are_accepted(string host)
    {
        var response = await _client.SendAsync(Request(HttpMethod.Get, "/api/catalog", host));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ── Cross-site ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("cross-site")]
    [InlineData("same-site")]
    public async Task State_changing_requests_from_another_site_are_403_and_change_nothing(string site)
    {
        var id = await Pkg.OpenAsync(_client, "hello-script");
        var put = await _client.SendAsync(Request(HttpMethod.Put, $"/api/packages/{id}/prompts/xsite", site: site, content: Http.JsonBody("""{ "text": "x" }""")));
        var post = await _client.SendAsync(Request(HttpMethod.Post, "/api/runs", site: site, content: Http.JsonBody(Samples.HelloRunBody(id))));
        var del = await _client.SendAsync(Request(HttpMethod.Delete, $"/api/packages/{id}", site: site));
        var cancel = await _client.SendAsync(Request(HttpMethod.Post, "/api/runs/anything/cancel", site: site));
        var save = await _client.SendAsync(Request(HttpMethod.Post, $"/api/packages/{id}/save", site: site));
        var import = await _client.SendAsync(Request(HttpMethod.Post, "/api/packages/import?name=xsite-import", site: site,
            content: Pkg.ZipBody(PackageArchive.Write(Pkg.Contents("xsite-import", Pkg.EmptyWorkflow)))));

        Assert.All(new[] { put, post, del, cancel, save, import }, r => Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode));
        Assert.NotNull((await put.ReadJsonAsync())!["error"]);
        var prompts = (await (await _client.GetAsync($"/api/packages/{id}/prompts")).ReadJsonAsync())!.AsArray();
        Assert.DoesNotContain(prompts, p => p!.GetValue<string>() == "xsite");
        Assert.True(File.Exists(Pkg.ZipPath(_factory.Workspace, "hello-script")));
        Assert.False(File.Exists(Pkg.ZipPath(_factory.Workspace, "xsite-import")));
    }

    [Theory]
    [InlineData("same-origin")]
    [InlineData("none")]
    public async Task Same_origin_requests_and_clients_without_the_header_pass(string site)
    {
        var id = await Pkg.OpenAsync(_client, "hello-script");
        var put = await _client.SendAsync(Request(HttpMethod.Put, $"/api/packages/{id}/prompts/same-origin", site: site, content: Http.JsonBody("""{ "text": "x" }""")));
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
    }

    [Fact]
    public async Task Reads_from_another_site_are_not_blocked_by_the_guard()
    {
        var response = await _client.SendAsync(Request(HttpMethod.Get, "/api/catalog", site: "cross-site"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ── Content type and size ────────────────────────────────────────────────

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("multipart/form-data; boundary=x")]
    public async Task A_body_that_is_not_json_is_415(string contentType)
    {
        var content = new StringContent("""{ "text": "x" }""", Encoding.UTF8, "text/plain");
        content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
        var id = await Pkg.OpenAsync(_client, "hello-script");
        var response = await _client.SendAsync(Request(HttpMethod.Put, $"/api/packages/{id}/prompts/not-json", content: content));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.NotNull((await response.ReadJsonAsync())!["error"]);
        var prompts = (await (await _client.GetAsync($"/api/packages/{id}/prompts")).ReadJsonAsync())!.AsArray();
        Assert.DoesNotContain(prompts, p => p!.GetValue<string>() == "not-json");

        var post = await _client.SendAsync(Request(HttpMethod.Post, "/api/runs", content: content));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, post.StatusCode);
    }

    [Fact]
    public async Task A_body_without_content_type_is_415()
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes("""{ "text": "x" }"""));
        var id = await Pkg.OpenAsync(_client, "hello-script");
        var response = await _client.SendAsync(Request(HttpMethod.Put, $"/api/packages/{id}/prompts/no-type", content: content));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task A_body_over_the_limit_is_413_and_nothing_is_written()
    {
        using var factory = new WebTestFactory { Extra = { ["WorkflowDesigner:MaxBodyKilobytes"] = "1" } };
        var client = factory.CreateClient();
        var id = await Pkg.OpenAsync(client, "hello-script");

        var big = new string('a', 4096);
        var response = await client.PutJsonAsync($"/api/packages/{id}/prompts/big", $$"""{ "text": "{{big}}" }""");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.NotNull((await response.ReadJsonAsync())!["error"]);
        async Task<bool> Listed(string name)
            => (await (await client.GetAsync($"/api/packages/{id}/prompts")).ReadJsonAsync())!.AsArray().Any(p => p!.GetValue<string>() == name);
        Assert.False(await Listed("big"));

        // Without a declared length (chunked) the limit still applies while reading.
        var chunked = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes($$"""{ "text": "{{big}}" }""")));
        chunked.Headers.ContentType = new("application/json");
        var chunkedResponse = await client.SendAsync(Request(HttpMethod.Put, $"/api/packages/{id}/prompts/big", content: chunked));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, chunkedResponse.StatusCode);

        var small = await client.PutJsonAsync($"/api/packages/{id}/prompts/small", """{ "text": "ok" }""");
        Assert.Equal(HttpStatusCode.NoContent, small.StatusCode);
        Assert.True(await Listed("small"));

        // The import route has its own limit (20 MiB): a zip bigger than the JSON limit of this host still gets in.
        var zip = PackageArchive.Write(Pkg.Contents("bigger-than-the-json-limit", Pkg.EmptyWorkflow, prompts: new() { ["long"] = string.Join(' ', Enumerable.Range(0, 3000).Select(i => "word" + i)) }));
        Assert.True(zip.Length > 1024);
        var import = await client.PostAsync("/api/packages/import", Pkg.ZipBody(zip));
        Assert.Equal(HttpStatusCode.Created, import.StatusCode);
    }

    // ── Loopback ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("http://127.0.0.1:5190", true)]
    [InlineData("http://localhost:5190", true)]
    [InlineData("http://[::1]:5190", true)]
    [InlineData("http://0.0.0.0:5190", false)]
    [InlineData("http://*:5190", false)]
    [InlineData("http://+:5190", false)]
    [InlineData("http://192.168.1.10:5190", false)]
    [InlineData("http://example.com:5190", false)]
    public void IsLoopbackUrl_only_accepts_loopback(string url, bool expected)
        => Assert.Equal(expected, WebSecurity.IsLoopbackUrl(url));

    [Theory]
    [InlineData("urls", "http://0.0.0.0:5190")]
    [InlineData("urls", "http://127.0.0.1:5190;http://*:5191")]
    [InlineData("http_ports", "5190")]
    [InlineData("Kestrel:Endpoints:Web:Url", "http://*:5190")]
    public void EnsureLoopbackUrls_rejects_non_loopback_bindings(string key, string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();
        Assert.Throws<InvalidOperationException>(() => WebSecurity.EnsureLoopbackUrls(configuration));
    }

    [Fact]
    public void EnsureLoopbackUrls_accepts_loopback_and_nothing()
    {
        WebSecurity.EnsureLoopbackUrls(new ConfigurationBuilder().Build());
        WebSecurity.EnsureLoopbackUrls(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["urls"] = "http://127.0.0.1:5190;http://localhost:5191" }).Build());
    }

    // ── SPA ──────────────────────────────────────────────────────────────────

    [Fact]
    public void The_csp_forbids_frames_plugins_and_foreign_scripts()
    {
        var csp = SpaSecurityHeaders.ContentSecurityPolicy;
        Assert.Contains("script-src 'self'", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.Contains("object-src 'none'", csp);
        Assert.DoesNotContain("unsafe-eval", csp);
        Assert.DoesNotContain("http:", csp);
    }

    [Fact]
    public async Task The_spa_fallback_never_answers_for_api_routes()
    {
        var response = await _client.GetAsync("/api/anything/else");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
    }
}
