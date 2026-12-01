using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using WorkflowDesigner.Testing;

namespace WorkflowDesignerWeb.Tests;

/// <summary>A body whose length is not known: the request goes out chunked, with no <c>Content-Length</c> to reject early.</summary>
internal sealed class ChunkedContent(byte[] bytes) : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => stream.WriteAsync(bytes, 0, bytes.Length);

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}

/// <summary>
/// The <c>.nupkg</c> files of the local repository over the API (architecture §25.10): <c>POST /api/plugins/files</c> (raw body, validation
/// before copying, idempotence, conflicts, size cap, content types, cross-site), <c>GET /api/plugins/repo</c> and
/// <c>DELETE /api/plugins/repo/{id}/{version}</c>. Uploading registers and loads nothing; installing from the repository is the two-step flow.
/// </summary>
[Collection(PluginEndpointCollection.Name)]
public sealed class PluginFileEndpointTests : IDisposable
{
    private readonly WebTestFactory _factory;
    private readonly HttpClient _client;
    private readonly string _feed;

    public PluginFileEndpointTests()
    {
        _factory = new WebTestFactory { KeepFiles = true };
        _feed = Path.Combine(_factory.BaseDirectory, "feed");
        Directory.CreateDirectory(_feed);
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        try
        {
            Directory.Delete(_factory.BaseDirectory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A temp folder left behind is harmless.
        }
    }

    private string Repo => Path.Combine(_factory.Workspace, "data", "nuget-repo");

    /// <summary>A package built by the tests; returns its bytes (the feed folder is only where the builder writes it).</summary>
    private byte[] Nupkg(string id, string version, string? assemblyName = null, params (string Framework, string Dependency, string Range)[] dependencies)
    {
        string name = assemblyName ?? "Steps" + Guid.NewGuid().ToString("N");
        string dll = Path.Combine(_factory.BaseDirectory, "build", name + ".dll");
        PluginTestFixture.CompileTo(dll, name, "namespace " + name + "; public sealed class Marker { }");
        new NugetTestFeed(_feed).Pack(id, version, new() { [$"lib/net10.0/{name}.dll"] = File.ReadAllBytes(dll) }, dependencies);
        return File.ReadAllBytes(Path.Combine(_feed, $"{id}.{version}.nupkg"));
    }

    private static ByteArrayContent Raw(byte[] bytes, string type = "application/octet-stream")
    {
        ByteArrayContent content = new(bytes);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        return content;
    }

    private Task<HttpResponseMessage> Upload(byte[] bytes, string type = "application/octet-stream") => _client.PostAsync("/api/plugins/files", Raw(bytes, type));

    private static byte[] ZipOf(params (string Name, string Text)[] entries)
    {
        using MemoryStream stream = new();
        using (ZipArchive zip = new(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, string text) in entries)
            {
                using StreamWriter writer = new(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }
        }

        return stream.ToArray();
    }

    private static string Nuspec(string id, string version, string extra = "")
        => $"""<?xml version="1.0"?><package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>{id}</id><version>{version}</version><authors>t</authors><description>t</description>{extra}</metadata></package>""";

    private string[] RepoFiles() => Directory.Exists(Repo) ? [.. Directory.EnumerateFileSystemEntries(Repo, "*", SearchOption.AllDirectories).Select(Path.GetFileName).OfType<string>().Order()] : [];

    // ── Upload ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_valid_nupkg_is_201_with_what_the_nuspec_says_and_registers_and_loads_nothing()
    {
        string assembly = "Steps" + Guid.NewGuid().ToString("N");
        byte[] bytes = Nupkg("Acme.Up", "1.0.0", assembly);

        JsonNode body = await PluginHttp.JsonOf(await Upload(bytes), HttpStatusCode.Created);

        Assert.Equal(("Acme.Up", "1.0.0"), (body["id"]!.GetValue<string>(), body["version"]!.GetValue<string>()));
        Assert.StartsWith("sha512-", body["sha512"]!.GetValue<string>());
        Assert.Equal(bytes.Length, body["size"]!.GetValue<long>());
        Assert.False(body["alreadyPresent"]!.GetValue<bool>());
        Assert.Empty(body["dependencies"]!.AsArray());
        Assert.Equal(["acme.up.1.0.0.nupkg"], RepoFiles());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(Repo, "acme.up.1.0.0.nupkg")));

        // Nothing was registered, recorded or loaded.
        JsonNode list = await PluginHttp.JsonOf(await _client.GetAsync("/api/plugins"), HttpStatusCode.OK);
        Assert.Empty(list["plugins"]!.AsArray());
        Assert.Empty(list["pending"]!.AsArray());
        Assert.False(File.Exists(Path.Combine(list["installDirectory"]!.GetValue<string>(), "plugins.json")));
        Assert.False(StepPackageTestKit.IsLoaded(assembly));
        JsonNode catalog = await PluginHttp.JsonOf(await _client.GetAsync("/api/catalog"), HttpStatusCode.OK);
        Assert.Empty(catalog["plugins"]!.AsArray());

        JsonNode repo = await PluginHttp.JsonOf(await _client.GetAsync("/api/plugins/repo"), HttpStatusCode.OK);
        Assert.Equal(Repo, repo["directory"]!.GetValue<string>());
        JsonNode package = Assert.Single(repo["packages"]!.AsArray())!;
        Assert.Equal(("Acme.Up", "1.0.0"), (package["id"]!.GetValue<string>(), package["version"]!.GetValue<string>()));
        Assert.Empty(repo["problems"]!.AsArray());
    }

    [Fact]
    public async Task Uploading_the_same_bytes_again_is_idempotent_and_other_bytes_for_the_same_version_are_409()
    {
        byte[] bytes = Nupkg("Acme.Same", "1.0.0");
        await PluginHttp.JsonOf(await Upload(bytes), HttpStatusCode.Created);

        JsonNode again = await PluginHttp.JsonOf(await Upload(bytes), HttpStatusCode.Created);
        Assert.True(again["alreadyPresent"]!.GetValue<bool>());

        byte[] other = Nupkg("Acme.Same", "1.0.0");
        Assert.NotEqual(bytes, other);
        JsonNode conflict = await PluginHttp.JsonOf(await Upload(other), HttpStatusCode.Conflict);
        Assert.Equal("package_conflict", conflict["code"]!.GetValue<string>());
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(Repo, "acme.same.1.0.0.nupkg")));
        Assert.Equal(["acme.same.1.0.0.nupkg"], RepoFiles());
    }

    [Fact]
    public async Task Something_that_is_not_a_zip_or_has_no_single_nuspec_is_400_invalid_nupkg_and_leaves_nothing()
    {
        byte[] noNuspec = ZipOf(("lib/net10.0/x.dll", "x"));
        byte[] twoNuspecs = ZipOf(("a.nuspec", Nuspec("A.B", "1.0.0")), ("b.nuspec", Nuspec("C.D", "1.0.0")));
        byte[] nested = ZipOf(("sub/a.nuspec", Nuspec("A.B", "1.0.0")));
        byte[] badVersion = ZipOf(("a.nuspec", Nuspec("A.B", "not-a-version")));

        foreach (byte[] body in new[] { Encoding.UTF8.GetBytes("this is not a package"), [], noNuspec, twoNuspecs, nested, badVersion })
        {
            JsonNode error = await PluginHttp.JsonOf(await Upload(body), HttpStatusCode.BadRequest);
            Assert.Equal("invalid_nupkg", error["code"]!.GetValue<string>());
            // The message talks about «the uploaded file»: never the server's temporary file, its folder or its machine paths.
            string message = error["error"]!.GetValue<string>();
            Assert.Contains("uploaded file", message);
            Assert.DoesNotContain(".upload-", message);
            Assert.DoesNotContain(".tmp", message);
            Assert.DoesNotContain(_factory.Workspace, message);
        }

        Assert.Empty(RepoFiles());
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("..\\evil")]
    [InlineData("a/../../b")]
    [InlineData("bad id")]
    public async Task An_id_that_could_leave_the_repository_is_400_invalid_nupkg_and_writes_nothing_outside_it(string id)
    {
        byte[] hostile = ZipOf(("x.nuspec", Nuspec(id, "1.0.0")));
        string parent = Path.GetDirectoryName(Repo)!;
        // The repository folder is created by the first upload, valid or not; nothing else may appear next to it or above it.
        string[] Around() => [.. Directory.EnumerateFileSystemEntries(parent, "*", SearchOption.AllDirectories).Where(e => !e.StartsWith(Repo, StringComparison.OrdinalIgnoreCase)).Order()];
        string[] before = Around();

        JsonNode error = await PluginHttp.JsonOf(await Upload(hostile), HttpStatusCode.BadRequest);

        Assert.Equal("invalid_nupkg", error["code"]!.GetValue<string>());
        Assert.Empty(RepoFiles());
        Assert.Equal(before, Around());
    }

    [Fact]
    public async Task A_nuspec_with_a_dtd_or_a_decompression_bomb_is_400_invalid_nupkg()
    {
        string dtd = """<?xml version="1.0"?><!DOCTYPE package [<!ENTITY x "boom">]><package><metadata><id>A.B</id><version>1.0.0</version><description>&x;</description></metadata></package>""";
        // 5 MiB of spaces compress to a few KiB: far under any cap on the wire, far over the nuspec's own cap once decompressed.
        string bomb = Nuspec("A.B", "1.0.0", "<!--" + new string(' ', 5 * 1024 * 1024) + "-->");

        foreach (byte[] body in new[] { ZipOf(("a.nuspec", dtd)), ZipOf(("a.nuspec", bomb)) })
        {
            Assert.True(body.Length < 100_000);
            JsonNode error = await PluginHttp.JsonOf(await Upload(body), HttpStatusCode.BadRequest);
            Assert.Equal("invalid_nupkg", error["code"]!.GetValue<string>());
        }

        Assert.Empty(RepoFiles());
    }

    [Fact]
    public async Task A_body_over_the_cap_is_413_declared_or_chunked_and_leaves_nothing()
    {
        await using WebTestFactory small = new() { KeepFiles = false, Extra = { ["WorkflowDesigner:MaxPluginUploadBytes"] = "2000" } };
        using HttpClient client = small.CreateClient();
        byte[] big = ZipOf(("a.nuspec", Nuspec("A.B", "1.0.0")), ("lib/x.dll", string.Join(',', Enumerable.Range(0, 2000).Select(i => Guid.NewGuid().ToString("N")))));
        Assert.True(big.Length > 2000);

        JsonNode declared = await PluginHttp.JsonOf(await client.PostAsync("/api/plugins/files", Raw(big)), HttpStatusCode.RequestEntityTooLarge);
        ChunkedContent chunked = new(big);
        chunked.Headers.ContentType = MediaTypeHeaderValue.Parse("application/octet-stream");
        JsonNode streamed = await PluginHttp.JsonOf(await client.PostAsync("/api/plugins/files", chunked), HttpStatusCode.RequestEntityTooLarge);

        Assert.Contains("maximum size", declared["error"]!.GetValue<string>());
        Assert.NotNull(streamed["error"]);
        string repo = Path.Combine(small.Workspace, "data", "nuget-repo");
        Assert.Empty(Directory.Exists(repo) ? Directory.EnumerateFileSystemEntries(repo) : []);
    }

    [Fact]
    public async Task Multipart_and_json_bodies_are_415_and_a_zip_content_type_is_accepted()
    {
        byte[] bytes = Nupkg("Acme.Types", "1.0.0");
        using MultipartFormDataContent form = new() { { new ByteArrayContent(bytes), "file", "a.nupkg" } };

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await _client.PostAsync("/api/plugins/files", form)).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await _client.PostAsync("/api/plugins/files", Http.JsonBody("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await Upload(bytes, "text/plain")).StatusCode);
        Assert.Empty(RepoFiles());
        Assert.Equal(HttpStatusCode.Created, (await Upload(bytes, "application/zip")).StatusCode);
    }

    [Fact]
    public async Task A_cross_site_upload_is_403_and_writes_nothing()
    {
        using HttpRequestMessage request = new(HttpMethod.Post, "/api/plugins/files") { Content = Raw(Nupkg("Acme.Cross", "1.0.0")) };
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(request)).StatusCode);
        Assert.Empty(RepoFiles());
    }

    [Fact]
    public async Task A_missing_dependency_is_listed_without_availability_until_it_is_uploaded_too()
    {
        byte[] main = Nupkg("Acme.Main", "1.0.0", null, ("net10.0", "Acme.Dep", "[1.0.0, 2.0.0)"));

        JsonNode first = await PluginHttp.JsonOf(await Upload(main), HttpStatusCode.Created);

        JsonNode dependency = Assert.Single(first["dependencies"]!.AsArray())!;
        Assert.Equal("Acme.Dep", dependency["id"]!.GetValue<string>());
        Assert.Contains("1.0.0", dependency["range"]!.GetValue<string>());
        Assert.Null(dependency["availableIn"]);

        await PluginHttp.JsonOf(await Upload(Nupkg("Acme.Dep", "1.5.0")), HttpStatusCode.Created);
        JsonNode repo = await PluginHttp.JsonOf(await _client.GetAsync("/api/plugins/repo"), HttpStatusCode.OK);
        JsonNode listed = repo["packages"]!.AsArray().Single(p => p!["id"]!.GetValue<string>() == "Acme.Main")!;
        Assert.Equal("local-repository", listed["dependencies"]![0]!["availableIn"]!.GetValue<string>());
    }

    // ── Install from the repository (the flow does not change) ───────────────

    [Fact]
    public async Task An_uploaded_package_installs_from_the_repository_with_the_two_step_flow_and_no_other_source()
    {
        string assembly = StepPackageTestKit.PackSteps(new NugetTestFeed(_feed), Path.Combine(_factory.BaseDirectory, "build"), "Acme.Inst", "1.0.0", StepPackageTestKit.EchoStep("UpEcho", "AcmeUpEcho"));
        await PluginHttp.JsonOf(await Upload(File.ReadAllBytes(Path.Combine(_feed, "Acme.Inst.1.0.0.nupkg"))), HttpStatusCode.Created);
        Assert.False(StepPackageTestKit.IsLoaded(assembly));

        JsonNode first = await PluginHttp.JsonOf(await _client.PostJsonAsync("/api/plugins", new { id = "Acme.Inst", version = "1.0.0" }), HttpStatusCode.Accepted);
        JsonNode pending = first["pending"]!;
        Assert.False(StepPackageTestKit.IsLoaded(assembly));
        JsonNode done = await PluginHttp.JsonOf(await _client.PostJsonAsync("/api/plugins", new
        {
            id = "Acme.Inst",
            version = pending["version"]!.GetValue<string>(),
            approvedSha512 = pending["sha512"]!.GetValue<string>(),
            approvedClosure = pending["closure"]!.GetValue<string>()
        }), HttpStatusCode.OK);

        Assert.True(done["installed"]!.GetValue<bool>());
        Assert.True(StepPackageTestKit.IsLoaded(assembly));
        Assert.NotNull(await PluginHttp.CatalogStepAsync(_client, "AcmeUpEcho"));
    }

    [Fact]
    public async Task Uploading_other_bytes_for_the_id_and_version_of_an_installed_plugin_is_409_and_explains_what_to_do()
    {
        StepPackageTestKit.PackSteps(new NugetTestFeed(_feed), Path.Combine(_factory.BaseDirectory, "build"), "Acme.Twin", "1.0.0", StepPackageTestKit.EchoStep("TwinEcho", "AcmeTwinEcho"));
        byte[] first = File.ReadAllBytes(Path.Combine(_feed, "Acme.Twin.1.0.0.nupkg"));
        await PluginHttp.JsonOf(await Upload(first), HttpStatusCode.Created);
        JsonNode pending = (await PluginHttp.JsonOf(await _client.PostJsonAsync("/api/plugins", new { id = "Acme.Twin", version = "1.0.0" }), HttpStatusCode.Accepted))["pending"]!;
        await PluginHttp.JsonOf(await _client.PostJsonAsync("/api/plugins", new
        {
            id = "Acme.Twin", version = "1.0.0", approvedSha512 = pending["sha512"]!.GetValue<string>(), approvedClosure = pending["closure"]!.GetValue<string>()
        }), HttpStatusCode.OK);
        // The repository file can go (what is installed stays): a new upload of the same version is not a repository conflict any more.
        await PluginHttp.JsonOf(await _client.DeleteAsync("/api/plugins/repo/Acme.Twin/1.0.0"), HttpStatusCode.OK);

        byte[] second = Nupkg("Acme.Twin", "1.0.0");
        Assert.NotEqual(first, second);
        JsonNode conflict = await PluginHttp.JsonOf(await Upload(second), HttpStatusCode.Conflict);

        // Before: 201, and «Instalar» then reused the installed lock and cached copy: the user's bytes were never loaded.
        Assert.Equal("package_conflict", conflict["code"]!.GetValue<string>());
        Assert.Contains("another version", conflict["error"]!.GetValue<string>());
        Assert.Empty(RepoFiles());
    }

    // ── Remove from the repository ───────────────────────────────────────────

    [Fact]
    public async Task Delete_removes_one_version_from_the_repository_only()
    {
        await PluginHttp.JsonOf(await Upload(Nupkg("Acme.Del", "1.0.0")), HttpStatusCode.Created);
        await PluginHttp.JsonOf(await Upload(Nupkg("Acme.Del", "2.0.0")), HttpStatusCode.Created);

        JsonNode removed = await PluginHttp.JsonOf(await _client.DeleteAsync("/api/plugins/repo/Acme.Del/1.0.0"), HttpStatusCode.OK);

        Assert.Equal(("Acme.Del", "1.0.0", true), (removed["id"]!.GetValue<string>(), removed["version"]!.GetValue<string>(), removed["removed"]!.GetValue<bool>()));
        Assert.Equal(["acme.del.2.0.0.nupkg"], RepoFiles());
        Assert.Equal("repo_package_not_found", (await PluginHttp.JsonOf(await _client.DeleteAsync("/api/plugins/repo/Acme.Del/1.0.0"), HttpStatusCode.NotFound))["code"]!.GetValue<string>());
        Assert.Equal("invalid_plugin", (await PluginHttp.JsonOf(await _client.DeleteAsync("/api/plugins/repo/bad%20id/1.0.0"), HttpStatusCode.BadRequest))["code"]!.GetValue<string>());
        Assert.Equal("invalid_plugin", (await PluginHttp.JsonOf(await _client.DeleteAsync("/api/plugins/repo/Acme.Del/not-a-version"), HttpStatusCode.BadRequest))["code"]!.GetValue<string>());
        Assert.Equal(["acme.del.2.0.0.nupkg"], RepoFiles());
    }

    [Fact]
    public async Task A_cross_site_delete_of_a_repository_file_is_403_and_keeps_it()
    {
        await PluginHttp.JsonOf(await Upload(Nupkg("Acme.Keep", "1.0.0")), HttpStatusCode.Created);
        using HttpRequestMessage request = new(HttpMethod.Delete, "/api/plugins/repo/Acme.Keep/1.0.0");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        Assert.Equal(HttpStatusCode.Forbidden, (await _client.SendAsync(request)).StatusCode);
        Assert.Equal(["acme.keep.1.0.0.nupkg"], RepoFiles());
    }
}
