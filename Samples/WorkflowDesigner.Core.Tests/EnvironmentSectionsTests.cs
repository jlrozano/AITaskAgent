using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// The <c>Storage</c>, <c>FileTools</c> and <c>Mcp</c> sections of <c>environment.json</c> (architecture §10.1): MCP
/// secrets kept like API keys, validation, variable expansion, and old files without the sections.
/// </summary>
public sealed class EnvironmentSectionsTests
{
    private static JsonObject WithMcp(string headers, string environment = "{}") => new()
    {
        ["Providers"] = new JsonObject { ["P"] = new JsonObject { ["BaseUrl"] = "http://x", ["ApiKey"] = "sk-provider-secret" } },
        ["Profiles"] = new JsonObject { ["default"] = new JsonObject { ["Provider"] = "P", ["Model"] = "m" } },
        ["Mcp"] = new JsonArray(new JsonObject
        {
            ["Name"] = "docs",
            ["TransportType"] = "StreamableHttp",
            ["Url"] = "http://localhost:1/mcp",
            ["Headers"] = JsonNode.Parse(headers),
            ["EnvironmentVariables"] = JsonNode.Parse(environment)
        })
    };

    [Fact]
    public async Task Mcp_headers_and_environment_values_are_encrypted_masked_and_kept_like_api_keys()
    {
        await using TestWorkspace ws = new();
        ws.Environment.Save(WithMcp("""{ "Authorization": "Bearer top-secret", "X-Ref": "${MCP_TOKEN}" }""", """{ "TOKEN": "env-secret" }"""));

        string file = File.ReadAllText(ws.Store.ConfigPath);
        Assert.DoesNotContain("top-secret", file);
        Assert.DoesNotContain("env-secret", file);
        Assert.DoesNotContain("sk-provider-secret", file);
        Assert.Contains("${MCP_TOKEN}", file);

        JsonObject shown = ws.Environment.Read();
        JsonObject server = (JsonObject)shown["Mcp"]![0]!;
        Assert.Equal(ConfigStore.Mask, server["Headers"]!["Authorization"]!.GetValue<string>());
        Assert.Equal("${MCP_TOKEN}", server["Headers"]!["X-Ref"]!.GetValue<string>());
        Assert.Equal(ConfigStore.Mask, server["EnvironmentVariables"]!["TOKEN"]!.GetValue<string>());
        Assert.Equal(ConfigStore.Mask, shown["Providers"]!["P"]!["ApiKey"]!.GetValue<string>());

        // Saving what was read (masks included) keeps every stored secret.
        ws.Environment.Save(shown);
        JsonObject engine = ws.Environment.ReadForEngine()!;
        Assert.Equal("Bearer top-secret", engine["Mcp"]![0]!["Headers"]!["Authorization"]!.GetValue<string>());
        Assert.Equal("env-secret", engine["Mcp"]![0]!["EnvironmentVariables"]!["TOKEN"]!.GetValue<string>());
        Assert.Equal("sk-provider-secret", engine["Providers"]!["P"]!["ApiKey"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_masked_secret_of_a_renamed_server_must_be_entered_again()
    {
        await using TestWorkspace ws = new();
        ws.Environment.Save(WithMcp("""{ "Authorization": "Bearer top-secret" }"""));
        JsonObject shown = ws.Environment.Read();
        shown["Mcp"]![0]!["Name"] = "renamed";

        var ex = Assert.Throws<EnvironmentValidationException>(() => ws.Environment.Save(shown));
        Assert.Contains(ex.Errors, e => e.Contains("renamed") && e.Contains("Headers.Authorization"));
        Assert.DoesNotContain("top-secret", ex.Message);
    }

    [Theory]
    [InlineData("""{ "Storage": { "Context": { "Type": "redis" } } }""", "Storage.Context.Type")]
    [InlineData("""{ "Storage": { "Conversation": { "Type": "yaml" } } }""", "Storage.Conversation.Directory")]
    [InlineData("""{ "Storage": { "Context": { "Type": "yaml", "Directory": "x" } } }""", "Storage.Context.Type")]
    [InlineData("""{ "FileTools": { "AdditionalAllowedDirectories": "C:/" } }""", "AdditionalAllowedDirectories")]
    [InlineData("""{ "Mcp": [ { "Name": "a", "TransportType": "Pipe" } ] }""", "TransportType")]
    [InlineData("""{ "Mcp": [ { "Name": "a", "TransportType": "Stdio" } ] }""", "Command")]
    [InlineData("""{ "Mcp": [ { "Name": "a", "TransportType": "Sse" } ] }""", "Url")]
    [InlineData("""{ "Mcp": [ { "Name": "a", "TransportType": "Stdio", "Command": "x" }, { "Name": "A", "TransportType": "Stdio", "Command": "y" } ] }""", "repeated")]
    [InlineData("""{ "Mcp": [ { "TransportType": "Stdio", "Command": "x" } ] }""", "Name")]
    public async Task Invalid_sections_are_refused_on_save(string sections, string expected)
    {
        await using TestWorkspace ws = new();
        JsonObject env = (JsonObject)JsonNode.Parse(sections)!;
        string before = File.ReadAllText(ws.Store.ConfigPath); // the empty configuration of the new package

        var ex = Assert.Throws<EnvironmentValidationException>(() => ws.Environment.Save(env));
        Assert.Contains(ex.Errors, e => e.Contains(expected));
        Assert.Equal(before, File.ReadAllText(ws.Store.ConfigPath));
    }

    [Fact]
    public void Valid_sections_pass_and_an_environment_without_them_has_the_defaults()
    {
        JsonObject env = (JsonObject)JsonNode.Parse("""
            {
              "Storage": { "Context": { "Type": "FILE", "Directory": "data/contexts" }, "Conversation": { "Type": "yaml", "Directory": "${NOPE_UNDEFINED_VAR}/c" } },
              "FileTools": { "Enabled": true, "RootDirectory": "", "AdditionalAllowedDirectories": [ "${HOME}/docs" ] },
              "Mcp": [ { "Name": "fs", "TransportType": "stdio", "Command": "npx", "Arguments": ["-y", "x"], "TimeoutSeconds": 10 } ]
            }
            """)!;
        Assert.Empty(EnvironmentSections.Validate(env));

        StorageSettings defaults = EngineSettings.Storage(new JsonObject(), "C:/ws");
        Assert.True(defaults.ContextInMemory);
        Assert.True(defaults.ConversationInMemory);
        FileToolsSettings fileTools = EngineSettings.FileTools(new JsonObject());
        Assert.True(fileTools.Enabled);
        Assert.Equal(Directory.GetCurrentDirectory(), fileTools.Root);
        Assert.Empty(fileTools.Additional);
        Assert.Empty(EngineSettings.Mcp(new JsonObject()).Servers);
    }

    [Fact]
    public void Variables_are_expanded_and_relative_storage_folders_resolve_against_the_workspace()
    {
        string name = "WFD_TEST_" + Guid.NewGuid().ToString("N");
        string folder = Path.Combine(Path.GetTempPath(), "wfd-extra");
        Environment.SetEnvironmentVariable(name, folder);
        try
        {
            JsonObject env = (JsonObject)JsonNode.Parse($$"""
                {
                  "Storage": { "Context": { "Type": "file", "Directory": "data/contexts" }, "Conversation": { "Type": "file", "Directory": "${{{name}}}/conv" } },
                  "FileTools": { "AdditionalAllowedDirectories": [ "${{{name}}}", "${NOPE_UNDEFINED_VAR}/x", "relative/folder" ] },
                  "Mcp": [ { "Name": "s", "TransportType": "Stdio", "Command": "${{{name}}}/server.exe", "Headers": { "K": "${NOPE_UNDEFINED_VAR}" } } ]
                }
                """)!;
            string workspace = Path.Combine(Path.GetTempPath(), "wfd-ws");

            StorageSettings storage = EngineSettings.Storage(env, workspace);
            Assert.Equal(Path.Combine(workspace, "data", "contexts"), storage.ContextDirectory);
            Assert.Equal(Path.GetFullPath(Path.Combine(folder, "conv")), storage.ConversationDirectory);

            FileToolsSettings fileTools = EngineSettings.FileTools(env);
            Assert.Equal([Path.GetFullPath(folder)], fileTools.Additional);
            Assert.Equal(2, fileTools.Warnings.Count);

            var (servers, problems) = EngineSettings.Mcp(env);
            Assert.Empty(servers);
            Assert.Contains(problems, p => p.Contains("NOPE_UNDEFINED_VAR"));

            Assert.Equal("a " + folder, EnvironmentSections.Expand("a ${" + name + "}", out var undefined));
            Assert.Empty(undefined);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }
}
