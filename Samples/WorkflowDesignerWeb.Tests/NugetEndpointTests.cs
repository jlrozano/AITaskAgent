using AITaskAgent.NugetLoader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Versioning;
using System.Net;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Testing;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// NuGet packages of a workflow package over the API (architecture §16.5): declarations, the lock, restoring (which needs trust and
/// fills the private cache from a local folder source, no network), the trust dialog listing the packages with hashes, and a run
/// whose C# step calls a library of the lock.
/// </summary>
public sealed class NugetEndpointTests : IDisposable
{
    private readonly WebTestFactory _factory = new();
    private readonly string _feed;
    private readonly HttpClient _client;

    public NugetEndpointTests()
    {
        _feed = Path.Combine(_factory.BaseDirectory, "feed");
        Directory.CreateDirectory(_feed);
        _factory.Extra["WorkflowDesigner:NuGetSources:0"] = _feed;
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private void Pack(string id, string version, byte[] dll)
        => new NugetTestFeed(_feed).Pack(id, version, new() { [$"lib/net10.0/{id}.dll"] = dll });

    private static readonly byte[] Greeter = NugetTestFeed.GreeterDll;

    private const string Yaml = "name: x\nsteps:\n  - id: go\n    type: CSharpStep\n    code: |\n      return call.Ok(Greeter.Hello(call.InputAs<string>() ?? \"\"));\n";

    private async Task<string> ImportAsync(string name, string requiresJson, NuGetLockSpec? @lock = null)
    {
        var contents = Pkg.Contents(name, Yaml);
        var manifest = contents.Manifest.Clone();
        manifest.Requires = new ManifestRequires { Nuget = JsonNode.Parse(requiresJson)!.AsArray().Select(n => new AITaskAgent.NugetLoader.NugetRequirement(n!["id"]!.GetValue<string>(), n["version"]!.GetValue<string>())).ToList() };
        contents.SetManifest(manifest);
        if (@lock != null)
        {
            contents.SetText(PackageFormat.NugetLockEntry, @lock.ToJson(manifest.Requires.Nuget!));
        }

        var response = await _client.PostAsync($"/api/packages/import?name={name}", Pkg.ZipBody(PackageArchive.Write(contents)));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.ReadJsonAsync())!["id"]!.GetValue<string>();
    }

    private sealed record NuGetLockSpec(string Id, string Version, string Hash)
    {
        public string ToJson(IReadOnlyList<AITaskAgent.NugetLoader.NugetRequirement> requires)
            => System.Text.Encoding.UTF8.GetString(new AITaskAgent.NugetLoader.NugetLock
            {
                RequiresHash = AITaskAgent.NugetLoader.NugetRequirement.HashOf(requires),
                Packages = [new AITaskAgent.NugetLoader.NugetLockPackage(Id, Version, Hash, true)]
            }.ToBytes());
    }

    private async Task<JsonNode> TrustOfAsync(string id) => (await (await _client.GetAsync($"/api/packages/{id}/trust")).ReadJsonAsync())!;

    [Fact]
    public async Task A_new_package_declares_nothing_and_the_configured_sources_are_listed()
    {
        var id = await Pkg.CreateOpenAsync(_client, "nu-empty");

        var state = (await (await _client.GetAsync($"/api/packages/{id}/nuget")).ReadJsonAsync())!;

        Assert.Equal("none", state["status"]!.GetValue<string>());
        Assert.Empty(state["requires"]!.AsArray());
        Assert.Null(state["lock"]);
        Assert.Equal(_feed, state["sources"]![0]!.GetValue<string>());
        var sources = (await (await _client.GetAsync("/api/nuget/sources")).ReadJsonAsync())!;
        Assert.Equal(_feed, sources["sources"]![0]!.GetValue<string>());
        Assert.Null((await TrustOfAsync(id))["nuget"]);
    }

    [Theory]
    [InlineData("""{ "requires": [ { "id": "TestLib", "version": "1.*" } ] }""", "floating")]
    [InlineData("""{ "requires": [ { "id": "../x", "version": "1.0.0" } ] }""", "not a valid NuGet package id")]
    [InlineData("""{ "requires": [ { "id": "A", "version": "1.0.0" }, { "id": "a", "version": "2.0.0" } ] }""", "more than once")]
    public async Task An_invalid_declaration_is_a_400_that_says_why(string body, string expected)
    {
        var id = await Pkg.CreateOpenAsync(_client, "nu-invalid");

        var response = await _client.PutJsonAsync($"/api/packages/{id}/nuget", body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal("invalid_nuget_requirement", json["code"]!.GetValue<string>());
        Assert.Contains(expected, json["error"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Declaring_a_package_keeps_the_authors_trust_and_shows_the_declaration_in_the_dialog_until_it_is_restored()
    {
        var id = await Pkg.CreateOpenAsync(_client, "nu-declare");

        var put = await _client.PutJsonAsync($"/api/packages/{id}/nuget", """{ "requires": [ { "id": "TestLib", "version": "1.0.0" } ] }""");
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var state = (await put.ReadJsonAsync())!;
        Assert.Equal("notRestored", state["status"]!.GetValue<string>());

        var trust = await TrustOfAsync(id);
        Assert.True(trust["required"]!.GetValue<bool>());
        Assert.True(trust["trusted"]!.GetValue<bool>());
        var item = Assert.Single(trust["nuget"]!.AsArray())!;
        Assert.Equal("TestLib", item["id"]!.GetValue<string>());
        Assert.Equal("1.0.0", item["version"]!.GetValue<string>());
        Assert.Null(item["hash"]);

        // The zip carries the declaration (and, not being restored, no lock).
        var contents = PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "nu-declare"));
        Assert.Equal("TestLib", Assert.Single(contents.Manifest.Requires!.Nuget!).Id);
        Assert.False(contents.Has(PackageFormat.NugetLockEntry));

        // Removing it clears the field.
        Assert.Equal(HttpStatusCode.OK, (await _client.PutJsonAsync($"/api/packages/{id}/nuget", """{ "requires": [] }""")).StatusCode);
        Assert.Null(PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "nu-declare")).Manifest.Requires);
    }

    [Fact]
    public async Task Restoring_an_imported_package_needs_trust_and_then_locks_hashes_and_keeps_it_trusted()
    {
        Pack("TestLib", "1.0.0", Greeter);
        var id = await ImportAsync("nu-foreign", """[ { "id": "TestLib", "version": "1.0.0" } ]""");
        var open = JsonNode.Parse(await (await _client.PostAsync($"/api/packages/{id}/open", null)).Content.ReadAsStringAsync())!;
        Assert.False(open["trust"]!["trusted"]!.GetValue<bool>());

        var denied = await _client.PostAsync($"/api/packages/{id}/nuget/restore", null);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal("untrusted_package", JsonNode.Parse(await denied.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
        Assert.False(Directory.Exists(Path.Combine(_factory.Workspace, "data", "nuget")), "nothing was downloaded before trust");

        var current = await TrustOfAsync(id);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostJsonAsync($"/api/packages/{id}/trust", $$"""{ "hash": "{{current["hash"]!.GetValue<string>()}}" }""")).StatusCode);

        var restored = await _client.PostAsync($"/api/packages/{id}/nuget/restore", null);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        var state = (await restored.ReadJsonAsync())!;
        Assert.Equal("ready", state["status"]!.GetValue<string>());
        Assert.True(state["resolved"]!.GetValue<bool>());
        var package = Assert.Single(state["lock"]!["packages"]!.AsArray())!;
        Assert.Equal("TestLib", package["id"]!.GetValue<string>());
        Assert.StartsWith("sha512-", package["hash"]!.GetValue<string>(), StringComparison.Ordinal);

        var after = await TrustOfAsync(id);
        Assert.True(after["trusted"]!.GetValue<bool>(), "the lock the designer produced for a trusted package keeps it trusted");
        Assert.Equal(package["hash"]!.GetValue<string>(), after["nuget"]![0]!["hash"]!.GetValue<string>());
        Assert.NotEqual(current["hash"]!.GetValue<string>(), after["hash"]!.GetValue<string>());

        var contents = PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "nu-foreign"));
        Assert.True(contents.Has(PackageFormat.NugetLockEntry));
        Assert.True(File.Exists(Path.Combine(_factory.Workspace, "data", "nuget", "packages", "testlib", "1.0.0", "testlib.1.0.0.nupkg")));

        // Restoring again only materializes the lock: nothing is resolved.
        var again = (await (await _client.PostAsync($"/api/packages/{id}/nuget/restore", null)).ReadJsonAsync())!;
        Assert.False(again["resolved"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_package_that_cannot_be_found_is_a_502_naming_the_package_and_the_lock_stays_absent()
    {
        var id = await Pkg.CreateOpenAsync(_client, "nu-missing");
        await _client.PutJsonAsync($"/api/packages/{id}/nuget", """{ "requires": [ { "id": "NotInTheFeed", "version": "1.0.0" } ] }""");

        var response = await _client.PostAsync($"/api/packages/{id}/nuget/restore", null);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal("nuget_restore_failed", json["code"]!.GetValue<string>());
        Assert.Equal("not_found", json["reason"]!.GetValue<string>());
        Assert.Contains("'NotInTheFeed'", json["error"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("notRestored", (await (await _client.GetAsync($"/api/packages/{id}/nuget")).ReadJsonAsync())!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_trust_hash_covers_the_locked_hashes()
    {
        const string requires = """[ { "id": "TestLib", "version": "1.0.0" } ]""";
        var first = await ImportAsync("nu-lock-a", requires, new NuGetLockSpec("TestLib", "1.0.0", "sha512-AAAA"));
        var second = await ImportAsync("nu-lock-b", requires, new NuGetLockSpec("TestLib", "1.0.0", "sha512-BBBB"));

        var a = await TrustOfAsync(first);
        var b = await TrustOfAsync(second);

        Assert.Equal("sha512-AAAA", a["nuget"]![0]!["hash"]!.GetValue<string>());
        Assert.Equal("sha512-BBBB", b["nuget"]![0]!["hash"]!.GetValue<string>());
        Assert.NotEqual(a["hash"]!.GetValue<string>(), b["hash"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_trusted_run_calls_a_library_of_the_lock_and_an_untrusted_one_is_refused()
    {
        Pack("TestLib", "1.0.0", Greeter);
        var id = await ImportAsync("nu-run", """[ { "id": "TestLib", "version": "1.0.0" } ]""");
        await _client.PostAsync($"/api/packages/{id}/open", null);
        var denied = await _client.PostJsonAsync("/api/runs", $$"""{ "package": "{{id}}", "source": "saved", "input": "Ana" }""");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var hash = (await TrustOfAsync(id))["hash"]!.GetValue<string>();
        await _client.PostJsonAsync($"/api/packages/{id}/trust", $$"""{ "hash": "{{hash}}" }""");
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{id}/nuget/restore", null)).StatusCode);

        var started = await _client.PostJsonAsync("/api/runs", $$"""{ "package": "{{id}}", "source": "saved", "input": "Ana" }""");
        var runId = (await started.ReadJsonAsync())!["runId"]!.GetValue<string>();
        var info = await Http.WaitRunAsync(_client, runId);

        Assert.Equal("completed", info["status"]!.GetValue<string>());
        Assert.Equal("Hello Ana", info["result"]!.GetValue<string>());
    }
}
