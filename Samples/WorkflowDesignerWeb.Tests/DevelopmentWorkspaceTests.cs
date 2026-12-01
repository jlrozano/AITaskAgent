using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// In Development nothing points the backend at a folder of the repository any more: without an explicit option or a
/// remembered workspace it opens the default location, which is seeded with the example (no keys). The tests give the
/// factory a temporary default location and settings file, so the real profile is never touched.
/// </summary>
public sealed class DevelopmentWorkspaceTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "wfd-web-tests", Guid.NewGuid().ToString("N"));

    private sealed class DevelopmentFactory(string folder) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WorkflowDesigner:DefaultWorkspace"] = Path.Combine(folder, "default"),
                ["WorkflowDesigner:SettingsFile"] = Path.Combine(folder, "settings.json"),
                ["WorkflowDesigner:SseKeepAliveSeconds"] = "1"
            }));
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_base, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Under the temp directory.
        }
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AITaskAgent.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }

    [Fact]
    public void Development_settings_no_longer_name_a_workspace()
    {
        string json = File.ReadAllText(Path.Combine(RepositoryRoot(), "Samples", "WorkflowDesignerWeb", "appsettings.Development.json"));
        Assert.DoesNotContain("Workspace", json);
    }

    [Fact]
    public async Task Development_opens_the_default_location_seeded_and_never_the_repository()
    {
        await using DevelopmentFactory factory = new(_base);
        using HttpClient client = factory.CreateClient();

        string workspace = factory.Services.GetRequiredService<WorkflowDesignerOptions>().Workspace;
        Assert.Equal(Path.Combine(_base, "default"), workspace, ignoreCase: true);
        Assert.False(workspace.StartsWith(RepositoryRoot(), StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(Path.Combine(workspace, "workflows", "hello-script.zip")));

        HttpResponseMessage response = await client.PostJsonAsync("/api/workspace/migrate", """{ "dryRun": true }""");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonNode report = (await response.ReadJsonAsync())!;
        Assert.False(report["needed"]!.GetValue<bool>());
    }
}
