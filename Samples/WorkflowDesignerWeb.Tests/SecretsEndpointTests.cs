using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesignerWeb.Tests;

/// <summary>Records the text of every response (and the URL) that goes through a client, to look for what must never be there.</summary>
internal sealed class CaptureHandler(StringBuilder sink) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        lock (sink)
        {
            sink.AppendLine($"{request.Method} {request.RequestUri}");
            foreach (var header in response.Headers)
            {
                sink.AppendLine($"{header.Key}: {string.Join(",", header.Value)}");
            }
        }

        if (response.Content != null && response.Content.Headers.ContentType?.MediaType is not "application/zip")
        {
            await response.Content.LoadIntoBufferAsync();
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            lock (sink)
            {
                sink.AppendLine(text);
            }
        }

        return response;
    }
}

/// <summary>
/// One web host with the portable encryption in play (specification §5, cases 13-18): an LLM double that records the key it gets, every
/// log line, every response and every run event captured. The master password and the keys are looked for in all of it.
/// </summary>
internal sealed class SecretHost : IDisposable
{
    public const string Password = "pw-correct-horse-battery-staple";
    public const string Secret = "sk-v2-web-0123456789-SECRET";

    public static readonly AesGcmSecretProtector UserProtector = new([.. Enumerable.Range(11, 32).Select(i => (byte)i)]);

    private readonly WebTestFactory _base;
    private readonly WebApplicationFactoryWithLogs _wrapped;
    private readonly StringBuilder _traffic = new();

    public SecretHost(bool? requireMasterKey = true, Dictionary<string, string?>? extra = null, string? workspace = null)
    {
        _base = new WebTestFactory { RequireMasterKey = requireMasterKey, Extra = extra ?? [] };
        if (workspace != null)
        {
            _base.Extra["WorkflowDesigner:Workspace"] = workspace;
        }

        _wrapped = new WebApplicationFactoryWithLogs(_base, UserProtector);
        Client = _wrapped.Factory.CreateDefaultClient(new CaptureHandler(_traffic));
        var options = _wrapped.Factory.Services.GetRequiredService<WorkflowDesignerOptions>();
        options.ConfigureEngineServices = services =>
        {
            services.AddSingleton<AITaskAgent.LLM.Abstractions.ILlmService>(Llm);
            services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(_wrapped.Logs));
        };
    }

    public HttpClient Client { get; }

    public RecordingLlm Llm { get; } = new();

    public string Workspace => _base.Workspace;

    /// <summary>Everything the API answered plus every log line so far.</summary>
    public string Everything => _traffic + "\n" + _wrapped.Logs.Text;

    public void Dispose()
    {
        Client.Dispose();
        _wrapped.Factory.Dispose();
        _base.Dispose();
    }

    public async Task<JsonNode> UnlockAsync(string? password = null)
    {
        var response = await Client.PostJsonAsync("/api/secrets/unlock", new { password = password ?? Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.ReadJsonAsync())!;
    }

    public async Task<JsonNode> StatusAsync() => (await (await Client.GetAsync("/api/secrets/status")).ReadJsonAsync())!;

    public async Task LockAsync() => Assert.Equal(HttpStatusCode.OK, (await Client.PostAsync("/api/secrets/lock", null)).StatusCode);

    /// <summary>A configuration with the key of provider <paramref name="provider"/> (and an LLM role on it).</summary>
    public static string Config(string apiKey, string provider = "p", string? mcpHeader = null)
    {
        var config = new JsonObject
        {
            ["Providers"] = new JsonObject
            {
                [provider] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://localhost:1", ["ApiKey"] = apiKey },
                ["vars"] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://localhost:2", ["ApiKey"] = "${SOME_VARIABLE}" }
            },
            ["Profiles"] = new JsonObject { ["default"] = new JsonObject { ["Provider"] = provider, ["Model"] = "m" } },
            ["DefaultProfile"] = "default"
        };
        if (mcpHeader != null)
        {
            config["Mcp"] = new JsonArray
            {
                new JsonObject
                {
                    ["Name"] = "remote", ["TransportType"] = "StreamableHttp", ["Url"] = "http://127.0.0.1:1/mcp", ["TimeoutSeconds"] = 2,
                    ["Headers"] = new JsonObject { ["Authorization"] = mcpHeader }
                }
            };
        }

        return config.ToJsonString();
    }

    public const string GreetDocument = """
        { "name": "greet", "steps": [
          { "id": "greet", "type": "LlmStep", "properties": { "userPrompt": "Say hi to {{input.name}}", "useConversationHistory": false } } ] }
        """;

    public const string GreetYaml = """
        name: greet
        steps:
          - id: greet
            type: LlmStep
            userPrompt: Say hi to {{input.name}}
            useConversationHistory: false
        """;

    /// <summary>Creates and opens a package, saves a configuration with <see cref="Secret"/> in it (the password must be unlocked) and the greet workflow.</summary>
    public async Task<string> CreateWithKeyAsync(string name, string? mcpHeader = null)
    {
        var id = await Pkg.CreateOpenAsync(Client, name);
        var put = await Client.PutJsonAsync($"/api/packages/{id}/config", Config(Secret, mcpHeader: mcpHeader));
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Client.PutJsonAsync($"/api/packages/{id}/workflow", $$"""{ "document": {{GreetDocument}} }""")).StatusCode);
        var save = await Client.PostAsync($"/api/packages/{id}/save", null);
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        Assert.Empty((await save.ReadJsonAsync())!["warnings"]!.AsArray());
        return id;
    }

    public string StoredConfig(string name) => PackageArchive.Read(Pkg.ZipPath(Workspace, name)).TryGetText("config.json")!;

    public string StoredKey(string name, string provider = "p")
        => JsonNode.Parse(StoredConfig(name))!["Providers"]![provider]!["ApiKey"]!.GetValue<string>();

    /// <summary>Runs the greet workflow of a package and returns the run's status and body; the events are added to what is searched.</summary>
    public async Task<(HttpStatusCode Status, JsonNode Body)> RunGreetAsync(string id, string source = "working")
    {
        var response = await Client.PostJsonAsync("/api/runs", $$"""{ "package": "{{id}}", "source": "{{source}}", "document": {{GreetDocument}}, "input": { "name": "Ana" } }""");
        return (response.StatusCode, (await response.ReadJsonAsync())!);
    }

    public async Task<JsonNode> FinishRunAsync(string runId)
    {
        var run = await Http.WaitRunAsync(Client, runId);
        var events = await Sse.ReadAllAsync(Client, runId);
        lock (_traffic)
        {
            _traffic.AppendLine(string.Join("\n", events.Select(e => e.Data.ToJsonString())));
        }

        return run;
    }

    /// <summary>The password, the key and the given encrypted values are nowhere in the responses, the events or the logs.</summary>
    public void AssertClean(params string?[] encrypted)
    {
        var text = Everything;
        Assert.DoesNotContain(Password, text);
        Assert.DoesNotContain(Secret, text);
        foreach (var value in encrypted.OfType<string>().Where(v => v.StartsWith("enc:", StringComparison.Ordinal)))
        {
            Assert.DoesNotContain(value, text);
            Assert.DoesNotContain(value["enc:v2:".Length..], text);
        }
    }
}

/// <summary>
/// <c>/api/secrets/*</c> and the encryption of a package over HTTP: unlock and lock (the password only in memory), 423 and 422 with their codes,
/// <c>enc:v2</c> in the zip, the migration of an <c>enc:v1</c> key, the key from configuration and the export without keys.
/// </summary>
public sealed class SecretsEndpointTests
{
    [Fact]
    public async Task Status_is_locked_and_first_time_in_a_fresh_workspace()
    {
        using var host = new SecretHost();
        var status = await host.StatusAsync();

        Assert.False(status["unlocked"]!.GetValue<bool>());
        Assert.Null(status["source"]);
        Assert.False(status["hasEncryptedSecrets"]!.GetValue<bool>());
        Assert.True(status["firstTime"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Unlock_needs_a_password_and_lock_reports_the_status()
    {
        using var host = new SecretHost();

        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PostJsonAsync("/api/secrets/unlock", "{}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PostJsonAsync("/api/secrets/unlock", """{ "password": "" }""")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.PostAsync("/api/secrets/unlock", null)).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await host.Client.PostAsync("/api/secrets/unlock", new StringContent(SecretHost.Password))).StatusCode);

        var unlocked = await host.UnlockAsync();
        Assert.True(unlocked["unlocked"]!.GetValue<bool>());
        Assert.Equal("session", unlocked["source"]!.GetValue<string>());

        var @lock = await host.Client.PostAsync("/api/secrets/lock", null);
        Assert.Equal(HttpStatusCode.OK, @lock.StatusCode);
        var status = (await @lock.ReadJsonAsync())!;
        Assert.False(status["unlocked"]!.GetValue<bool>());
        Assert.Null(status["source"]);
        host.AssertClean();
    }

    // ── Cases 13 and 15: the first password, enc:v2 in the zip, nothing leaks ─────────────────────

    [Fact]
    public async Task The_first_password_encrypts_keys_as_v2_and_neither_it_nor_the_key_appear_anywhere()
    {
        using var host = new SecretHost();
        await host.UnlockAsync();
        var id = await host.CreateWithKeyAsync("v2-flow");

        var stored = host.StoredKey("v2-flow");
        Assert.StartsWith("enc:v2:", stored);
        Assert.DoesNotContain(SecretHost.Secret, host.StoredConfig("v2-flow"));
        Assert.Contains("\"Verifier\"", host.StoredConfig("v2-flow"));

        var status = await host.StatusAsync();
        Assert.True(status["hasEncryptedSecrets"]!.GetValue<bool>());
        Assert.False(status["firstTime"]!.GetValue<bool>());

        var get = await (await host.Client.GetAsync($"/api/packages/{id}/config")).Content.ReadAsStringAsync();
        Assert.Equal("********", JsonNode.Parse(get)!["Providers"]!["p"]!["ApiKey"]!.GetValue<string>());

        // The masked body goes back: the stored value stays, byte for byte.
        Assert.Equal(HttpStatusCode.NoContent, (await host.Client.PutJsonAsync($"/api/packages/{id}/config", get)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.PostAsync($"/api/packages/{id}/save", null)).StatusCode);
        Assert.Equal(stored, host.StoredKey("v2-flow"));

        // Case 13 (with the password): it runs, and the key reaches the provider only in memory.
        var (status202, body) = await host.RunGreetAsync(id);
        Assert.Equal(HttpStatusCode.Accepted, status202);
        var run = await host.FinishRunAsync(body["runId"]!.GetValue<string>());
        Assert.Equal("completed", run["status"]!.GetValue<string>());
        Assert.Equal(SecretHost.Secret, Assert.Single(host.Llm.ApiKeys));

        // Lock forgets everything: the same package now says it is locked.
        await host.LockAsync();
        host.AssertClean(stored);
    }

    // ── Case 13: no password, wrong password ──────────────────────────────────────────────────────

    [Fact]
    public async Task Without_the_password_a_new_key_is_423_and_a_run_that_needs_it_is_423_secrets_locked()
    {
        // The host's own default (RequireMasterKeyForNewSecrets = true), not the tests' compatibility mode.
        using var host = new SecretHost(requireMasterKey: null);
        var id = await Pkg.CreateOpenAsync(host.Client, "locked-flow");

        var put = await host.Client.PutJsonAsync($"/api/packages/{id}/config", SecretHost.Config(SecretHost.Secret));
        Assert.Equal((HttpStatusCode)423, put.StatusCode);
        var error = (await put.ReadJsonAsync())!;
        Assert.Equal("secrets_locked", error["code"]!.GetValue<string>());
        // Nothing was written to the working copy: the configuration is still the empty one.
        var config = (await (await host.Client.GetAsync($"/api/packages/{id}/config")).ReadJsonAsync())!;
        Assert.Empty(config["Providers"]!.AsObject());

        await host.UnlockAsync();
        await host.CreateWithKeyAsync("locked-flow-2");
        var id2 = await Pkg.IdAsync(host.Client, "locked-flow-2");
        await host.LockAsync();

        var (status, body) = await host.RunGreetAsync(id2);
        Assert.Equal((HttpStatusCode)423, status);
        Assert.Equal("secrets_locked", body["code"]!.GetValue<string>());
        Assert.Empty(host.Llm.ApiKeys);

        var validation = (await (await host.Client.PostJsonAsync($"/api/packages/{id2}/validate", $$"""{ "document": {{SecretHost.GreetDocument}} }""")).ReadJsonAsync())!;
        Assert.False(validation["ok"]!.GetValue<bool>());
        Assert.Contains("bloqueadas", validation.ToJsonString());
        // Hosts decide on the code, not on the text.
        Assert.Equal("secrets_locked", validation["errors"]![0]!["code"]!.GetValue<string>());

        // Typing the password again lets it run.
        await host.UnlockAsync();
        var (again, ok) = await host.RunGreetAsync(id2);
        Assert.Equal(HttpStatusCode.Accepted, again);
        Assert.Equal("completed", (await host.FinishRunAsync(ok["runId"]!.GetValue<string>()))["status"]!.GetValue<string>());
        host.AssertClean(host.StoredKey("locked-flow-2"));
    }

    [Fact]
    public async Task A_wrong_password_is_422_wrong_master_key_and_changes_nothing()
    {
        using var host = new SecretHost();
        await host.UnlockAsync();
        await host.CreateWithKeyAsync("wrong-pw");
        await host.LockAsync();

        var wrong = await host.Client.PostJsonAsync("/api/secrets/unlock", new { password = "another-password-entirely" });
        Assert.Equal((HttpStatusCode)422, wrong.StatusCode);
        var body = await wrong.Content.ReadAsStringAsync();
        Assert.Equal("wrong_master_key", JsonNode.Parse(body)!["code"]!.GetValue<string>());
        Assert.DoesNotContain("another-password-entirely", body);
        Assert.False((await host.StatusAsync())["unlocked"]!.GetValue<bool>());

        Assert.True((await host.UnlockAsync())["unlocked"]!.GetValue<bool>());
        host.AssertClean(host.StoredKey("wrong-pw"));
        Assert.DoesNotContain("another-password-entirely", host.Everything);
    }

    [Fact]
    public async Task A_package_made_with_another_password_is_wrong_master_key_when_it_runs()
    {
        using var other = new SecretHost();
        await other.UnlockAsync("the-other-machines-password");
        await other.CreateWithKeyAsync("travelled");

        using var host = new SecretHost();
        await host.UnlockAsync();
        await host.CreateWithKeyAsync("home");
        File.Copy(Pkg.ZipPath(other.Workspace, "travelled"), Pkg.ZipPath(host.Workspace, "travelled"));
        var travelled = await Pkg.IdAsync(host.Client, "travelled");

        var (status, body) = await host.RunGreetAsync(travelled, source: "saved");
        Assert.Equal((HttpStatusCode)422, status);
        Assert.Equal("wrong_master_key", body["code"]!.GetValue<string>());
        Assert.Empty(host.Llm.ApiKeys);
        host.AssertClean(host.StoredKey("travelled"));
        Assert.DoesNotContain("the-other-machines-password", host.Everything);

        // The password that made it opens it (a workspace may hold several passwords).
        await host.UnlockAsync("the-other-machines-password");
        var (again, ok) = await host.RunGreetAsync(travelled, source: "saved");
        Assert.Equal(HttpStatusCode.Accepted, again);
        Assert.Equal("completed", (await host.FinishRunAsync(ok["runId"]!.GetValue<string>()))["status"]!.GetValue<string>());
    }

    // ── Case 14: an altered value ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_altered_value_is_a_422_that_names_the_provider_and_never_shows_the_value()
    {
        using var host = new SecretHost();
        await host.UnlockAsync();
        var id = await host.CreateWithKeyAsync("altered");
        var original = host.StoredKey("altered");
        Assert.Equal(HttpStatusCode.NoContent, (await host.Client.PostJsonAsync($"/api/packages/{id}/close", "{}")).StatusCode);

        // One character of the ciphertext changed in the zip, as a damaged copy would be.
        var path = Pkg.ZipPath(host.Workspace, "altered");
        var contents = PackageArchive.Read(path);
        var parts = original.Split('.');
        var payload = parts[^1].ToCharArray();
        var middle = payload.Length / 2;
        payload[middle] = payload[middle] == 'A' ? 'B' : 'A';
        parts[^1] = new string(payload);
        contents.SetText("config.json", contents.TryGetText("config.json")!.Replace(original, string.Join('.', parts)));
        PackageArchive.WriteFile(path, contents);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.PostAsync($"/api/packages/{id}/open", null)).StatusCode);

        var (status, body) = await host.RunGreetAsync(id);
        Assert.Equal((HttpStatusCode)422, status);
        Assert.Contains("alterado", body["error"]!.GetValue<string>());
        Assert.Contains("'p'", body["error"]!.GetValue<string>());

        var validation = (await (await host.Client.PostJsonAsync($"/api/packages/{id}/validate", $$"""{ "document": {{SecretHost.GreetDocument}} }""")).ReadJsonAsync())!;
        Assert.False(validation["ok"]!.GetValue<bool>());
        Assert.Contains("alterado", validation.ToJsonString());
        Assert.Empty(host.Llm.ApiKeys);
        host.AssertClean(original, string.Join('.', parts));
    }

    // ── Case 18: no LLM, no password needed ───────────────────────────────────────────────────────

    [Fact]
    public async Task A_workflow_without_llm_runs_with_the_keys_locked()
    {
        using var host = new SecretHost();
        await host.UnlockAsync();
        var id = await host.CreateWithKeyAsync("script-only");
        await host.LockAsync();

        var response = await host.Client.PostJsonAsync("/api/runs", Samples.InlineRun(id, "plain", "return 'ok';"));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var run = await host.FinishRunAsync((await response.ReadJsonAsync())!["runId"]!.GetValue<string>());
        Assert.Equal("completed", run["status"]!.GetValue<string>());
        host.AssertClean(host.StoredKey("script-only"));
    }

    // ── Case 16: an enc:v1 key moves to v2 when the package is saved with the password ──────────────

    [Fact]
    public async Task A_v1_key_is_resealed_to_v2_on_save_with_the_password_and_the_save_warns_without_it()
    {
        using var host = new SecretHost();
        var v1 = ApiKeySecrets.Encrypt(SecretHost.UserProtector, SecretHost.Secret);
        var id = Pkg.WriteZip(host.Workspace, "was-v1", SecretHost.GreetYaml, SecretHost.Config(v1));
        Assert.Equal(HttpStatusCode.OK, (await host.Client.PostAsync($"/api/packages/{id}/open", null)).StatusCode);

        // Locked: the package is saved as it is, and the response says why the key was not migrated.
        var save = await host.Client.PostJsonAsync($"/api/packages/{id}/save", """{ "force": true }""");
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var warnings = (await save.ReadJsonAsync())!["warnings"]!.AsArray();
        Assert.NotEmpty(warnings);
        Assert.StartsWith("enc:v1:", host.StoredKey("was-v1"));

        await host.UnlockAsync();
        var saved = (await (await host.Client.PostJsonAsync($"/api/packages/{id}/save", """{ "force": true }""")).ReadJsonAsync())!;
        Assert.True(saved["changed"]!.GetValue<bool>());
        Assert.Empty(saved["warnings"]!.AsArray());
        Assert.StartsWith("enc:v2:", host.StoredKey("was-v1"));

        var (status, body) = await host.RunGreetAsync(id, source: "saved");
        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal("completed", (await host.FinishRunAsync(body["runId"]!.GetValue<string>()))["status"]!.GetValue<string>());
        Assert.Equal(SecretHost.Secret, Assert.Single(host.Llm.ApiKeys));
        host.AssertClean(v1, host.StoredKey("was-v1"));
    }

    [Fact]
    public async Task In_compatibility_mode_a_new_key_is_kept_as_v1_and_the_config_save_answers_200_with_the_warning()
    {
        using var host = new SecretHost(requireMasterKey: false);
        var id = await Pkg.CreateOpenAsync(host.Client, "compat");

        var put = await host.Client.PutJsonAsync($"/api/packages/{id}/config", SecretHost.Config(SecretHost.Secret));

        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var body = (await put.ReadJsonAsync())!;
        Assert.NotEmpty(body["warnings"]!.AsArray());
        Assert.True(body["changed"]!.GetValue<bool>());
        Assert.DoesNotContain(SecretHost.Secret, body.ToJsonString());
    }

    // ── The key from configuration ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_configured_master_key_is_unlocked_from_the_start_and_lock_forgets_it()
    {
        using var host = new SecretHost(extra: new() { ["WorkflowDesigner:MasterKey"] = SecretHost.Password });

        var status = await host.StatusAsync();
        Assert.True(status["unlocked"]!.GetValue<bool>());
        Assert.Equal("configuration", status["source"]!.GetValue<string>());

        var id = await host.CreateWithKeyAsync("configured");
        Assert.StartsWith("enc:v2:", host.StoredKey("configured"));
        var (code, body) = await host.RunGreetAsync(id);
        Assert.Equal(HttpStatusCode.Accepted, code);
        Assert.Equal("completed", (await host.FinishRunAsync(body["runId"]!.GetValue<string>()))["status"]!.GetValue<string>());

        await host.LockAsync();
        Assert.False((await host.StatusAsync())["unlocked"]!.GetValue<bool>());
        host.AssertClean(host.StoredKey("configured"));
    }

    // ── Case 17: export without keys ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Export_without_keys_replaces_every_secret_lists_the_variables_and_needs_no_password()
    {
        using var host = new SecretHost();
        await host.UnlockAsync();
        var id = await host.CreateWithKeyAsync("to-share", mcpHeader: "Bearer web-share-secret-123");
        var stored = host.StoredConfig("to-share");
        Assert.Contains("enc:v2:", stored);
        await host.LockAsync();

        var response = await host.Client.GetAsync($"/api/packages/{id}/export?secrets=strip");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType!.MediaType);
        var header = Assert.Single(response.Headers.GetValues("X-Required-Variables"));
        Assert.Equal("WD_P_APIKEY,WD_REMOTE_AUTHORIZATION", header);

        var exported = PackageArchive.Read(await response.Content.ReadAsByteArrayAsync());
        var config = exported.TryGetText("config.json")!;
        Assert.DoesNotContain("enc:", config);
        Assert.DoesNotContain("Verifier", config);
        Assert.DoesNotContain("Secrets", config);
        Assert.DoesNotContain(SecretHost.Secret, config);
        Assert.DoesNotContain("web-share-secret-123", config);
        Assert.Contains("${WD_P_APIKEY}", config);
        Assert.Contains("${WD_REMOTE_AUTHORIZATION}", config);
        Assert.Contains("${SOME_VARIABLE}", config);

        // The list in the JSON form is the one of the header, and the zip inside is the same.
        var json = (await (await host.Client.GetAsync($"/api/packages/{id}/export?secrets=strip&format=json")).ReadJsonAsync())!;
        Assert.Equal(new[] { "WD_P_APIKEY", "WD_REMOTE_AUTHORIZATION" }, json["requiredVariables"]!.AsArray().Select(v => v!.GetValue<string>()));
        Assert.Equal("to-share.zip", json["fileName"]!.GetValue<string>());
        Assert.Equal(config, PackageArchive.Read(Convert.FromBase64String(json["contentBase64"]!.GetValue<string>())).TryGetText("config.json"));

        // Without variables: empty values, and what was emptied is listed.
        var empty = (await (await host.Client.GetAsync($"/api/packages/{id}/export?secrets=strip&style=empty&format=json")).ReadJsonAsync())!;
        Assert.Empty(empty["requiredVariables"]!.AsArray());
        Assert.Equal(2, empty["blanked"]!.AsArray().Count);
        Assert.DoesNotContain("enc:", PackageArchive.Read(Convert.FromBase64String(empty["contentBase64"]!.GetValue<string>())).TryGetText("config.json")!);

        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.GetAsync($"/api/packages/{id}/export?secrets=strip&style=nope")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.GetAsync($"/api/packages/{id}/export?secrets=strip&format=xml")).StatusCode);

        // `keep` is the saved zip, still encrypted.
        Assert.Contains("enc:v2:", PackageArchive.Read(await (await host.Client.GetAsync($"/api/packages/{id}/export?secrets=keep")).Content.ReadAsByteArrayAsync()).TryGetText("config.json")!);

        // What was exported can be imported again (it is a package like any other).
        var import = await host.Client.PostAsync("/api/packages/import?name=shared-copy", Pkg.ZipBody(await response.Content.ReadAsByteArrayAsync()));
        Assert.Equal(HttpStatusCode.Created, import.StatusCode);
        host.AssertClean(host.StoredKey("to-share"));
        Assert.DoesNotContain("web-share-secret-123", host.Everything);
    }
}
