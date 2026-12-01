using System.Net;
using System.Text.Json;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// End to end: names and ids that come from the browser (<c>..</c>, absolute paths, separators, Windows device names)
/// never reach a file outside the workspace; the base folder (a sentinel next to the workspace) stays untouched.
/// </summary>
public sealed class WorkspaceContainmentTests : IClassFixture<WebTestFactory>
{
    private readonly WebTestFactory _factory;
    private readonly HttpClient _client;
    private readonly string _sentinel;

    public WorkspaceContainmentTests(WebTestFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        Directory.CreateDirectory(factory.BaseDirectory);
        _sentinel = Path.Combine(factory.BaseDirectory, "sentinel.txt");
        File.WriteAllText(_sentinel, "do not touch");
    }

    public static TheoryData<string> BadNames() =>
    [
        "..",
        "%2e%2e",
        "..%2fsentinel",
        "..%5csentinel",
        "%2e%2e%2f%2e%2e%2fsentinel",
        "a%2fb",
        "a%5cb",
        "C%3A%5CWindows%5Cx",
        "%2fetc%2fpasswd",
        "CON",
        "nul",
        "NUL.txt",
        "COM1",
        "lpt9.x",
        "name.",
        "a..b",
        "sp%20ace",
        "colon%3Astream",
        "star%2A"
    ];

    private string[] Snapshot() => [.. Directory.EnumerateFileSystemEntries(_factory.BaseDirectory, "*", SearchOption.AllDirectories)
        .Where(p => !p.StartsWith(_factory.Workspace, StringComparison.OrdinalIgnoreCase))
        .Order()];

    private string[] WorkflowFiles() => [.. Directory.EnumerateFileSystemEntries(Path.Combine(_factory.Workspace, "workflows")).Order()];

    // 405: the client normalised ".." away and the request landed on /api/ itself; nothing reaches the disk either way.
    private static void AssertRejected(HttpResponseMessage response)
    {
        Assert.True(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
            $"Unexpected status {(int)response.StatusCode} for {response.RequestMessage!.Method} {response.RequestMessage.RequestUri}");
    }

    [Theory]
    [MemberData(nameof(BadNames))]
    public async Task Package_ids_in_the_url_cannot_leave_the_workspace(string id)
    {
        var before = Snapshot();
        var files = WorkflowFiles();

        AssertRejected(await _client.GetAsync($"/api/packages/{id}"));
        AssertRejected(await _client.PostAsync($"/api/packages/{id}/open", null));
        AssertRejected(await _client.PostAsync($"/api/packages/{id}/save", null));
        AssertRejected(await _client.PostAsync($"/api/packages/{id}/close", null));
        AssertRejected(await _client.PostJsonAsync($"/api/packages/{id}/rename", """{ "name": "x" }"""));
        AssertRejected(await _client.DeleteAsync($"/api/packages/{id}"));
        AssertRejected(await _client.GetAsync($"/api/packages/{id}/export"));
        AssertRejected(await _client.GetAsync($"/api/packages/{id}/workflow"));
        AssertRejected(await _client.GetAsync($"/api/packages/{id}/trust"));
        AssertRejected(await _client.PostAsync($"/api/packages/{id}/trust", null));
        AssertRejected(await _client.PostJsonAsync("/api/runs", $$"""{ "package": "{{Uri.UnescapeDataString(id).Replace("\\", "\\\\")}}", "source": "saved", "input": {} }"""));

        Assert.Equal(before, Snapshot());
        Assert.Equal(files, WorkflowFiles());
        Assert.Equal("do not touch", File.ReadAllText(_sentinel));
    }

    [Theory]
    [MemberData(nameof(BadNames))]
    public async Task Package_names_cannot_leave_the_workspace(string name)
    {
        var before = Snapshot();
        var files = WorkflowFiles();
        var decoded = JsonSerializer.Serialize(Uri.UnescapeDataString(name));
        var id = await Pkg.OpenAsync(_client, "hello-script");
        var zip = PackageArchive.Write(Pkg.Contents("fine", Pkg.EmptyWorkflow));

        AssertRejected(await _client.PostJsonAsync("/api/packages", $$"""{ "name": {{decoded}} }"""));
        AssertRejected(await _client.PostJsonAsync($"/api/packages/{id}/rename", $$"""{ "name": {{decoded}} }"""));
        AssertRejected(await _client.PostJsonAsync($"/api/packages/{id}/save-as", $$"""{ "name": {{decoded}} }"""));
        AssertRejected(await _client.PostAsync($"/api/packages/import?name={name}", Pkg.ZipBody(zip)));

        Assert.Equal(before, Snapshot());
        Assert.Equal(files, WorkflowFiles());
        Assert.Equal("do not touch", File.ReadAllText(_sentinel));
    }

    [Theory]
    [MemberData(nameof(BadNames))]
    public async Task Schema_and_prompt_names_cannot_leave_the_workspace(string name)
    {
        // The client normalises ".." away before sending: `/schemas/..` arrives as `/api/packages/{id}/`, a route of its own
        // (and a DELETE there would be the package's), so the name never reaches the server.
        if (Uri.UnescapeDataString(name) == "..")
        {
            return;
        }

        var before = Snapshot();
        var id = await Pkg.OpenAsync(_client, "hello-script");

        AssertRejected(await _client.PutJsonAsync($"/api/packages/{id}/schemas/{name}", """{ "type": "object" }"""));
        AssertRejected(await _client.GetAsync($"/api/packages/{id}/schemas/{name}"));
        AssertRejected(await _client.DeleteAsync($"/api/packages/{id}/schemas/{name}"));
        AssertRejected(await _client.PutJsonAsync($"/api/packages/{id}/prompts/{name}", """{ "text": "x" }"""));
        AssertRejected(await _client.GetAsync($"/api/packages/{id}/prompts/{name}"));
        AssertRejected(await _client.DeleteAsync($"/api/packages/{id}/prompts/{name}"));

        Assert.Equal(before, Snapshot());
        Assert.Equal("do not touch", File.ReadAllText(_sentinel));
    }

    [Fact]
    public async Task Names_the_workspace_rejects_answer_400_with_an_error_message()
    {
        var response = await _client.PostJsonAsync("/api/packages", """{ "name": "CON" }""");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("CON", (await response.ReadJsonAsync())!["error"]!.GetValue<string>());

        var id = await Pkg.OpenAsync(_client, "hello-script");
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PutJsonAsync($"/api/packages/{id}/prompts/a..b", """{ "text": "x" }""")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PutJsonAsync($"/api/packages/{id}/schemas/NUL.json", """{ "type": "object" }""")).StatusCode);
    }

    [Fact]
    public async Task Valid_names_stay_inside_their_own_place()
    {
        var created = await _client.PostJsonAsync("/api/packages", """{ "name": "ok.name_1-v2" }""");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.True(File.Exists(Pkg.ZipPath(_factory.Workspace, "ok.name_1-v2")));
        var id = (await created.ReadJsonAsync())!["id"]!.GetValue<string>();
        await _client.PostAsync($"/api/packages/{id}/open", null);

        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{id}/prompts/ok.name_1-v2", """{ "text": "x" }""")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{id}/save", null)).StatusCode);
        Assert.Contains("ok.name_1-v2", PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "ok.name_1-v2")).PromptNames);
    }
}
