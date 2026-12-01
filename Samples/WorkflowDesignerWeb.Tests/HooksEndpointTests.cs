using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Hooks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core;

namespace WorkflowDesignerWeb.Tests;

/// <summary><c>GET /api/hooks</c> and the use of hooks and validators by validation and runs (architecture §14.5). The host registers its hooks with <c>ConfigureEngineServices</c>.</summary>
public sealed class HooksEndpointTests : IClassFixture<WebTestFactory>
{
    private readonly WebTestFactory _factory;
    private readonly HttpClient _client;

    public HooksEndpointTests(WebTestFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private void RegisterHooks()
    {
        // The options object is the one of the host: engines read ConfigureEngineServices each time they are built.
        _factory.Services.GetRequiredService<WorkflowDesignerOptions>().ConfigureEngineServices = services =>
        {
            HookRegistry registry = new();
            registry.Add("Web.Done", HookKind.Hook, (Func<FinalizeArgs, Task>)(_ => Task.CompletedTask), "Runs when the step ends.");
            registry.Add("Web.NoBad", HookKind.StepValidator, (Func<ValidateArgs, Task<(bool IsValid, string? Error)>>)(args =>
                Task.FromResult<(bool, string?)>(args.Result.Value?.ToString()?.Contains("bad", StringComparison.Ordinal) == true ? (false, "web says bad") : (true, null))));
            registry.Add("Web.Shape", HookKind.ResultValidator, (Func<ResultValidateArgs, Task<(bool IsValid, string? Error)>>)(_ => Task.FromResult<(bool, string?)>((true, null))));
            services.RemoveAll<HookRegistry>();
            services.RemoveAll<IHookRegistry>();
            services.AddSingleton(registry);
            services.AddSingleton<IHookRegistry>(registry);
        };
    }

    [Fact]
    public async Task Hooks_lists_what_the_host_registered_sorted_with_kind_signature_and_source()
    {
        RegisterHooks();
        var node = (await (await _client.GetAsync("/api/hooks")).ReadJsonAsync())!;

        var hooks = node["hooks"]!.AsArray().Select(h => h!.AsObject()).ToList();
        Assert.Equal(["Web.Done", "Web.NoBad", "Web.Shape"], hooks.Select(h => h["name"]!.GetValue<string>()));
        Assert.Equal(["hook", "stepValidator", "resultValidator"], hooks.Select(h => h["kind"]!.GetValue<string>()));
        Assert.Equal("Func<FinalizeArgs, Task>", hooks[0]["signature"]!.GetValue<string>());
        Assert.Equal("Runs when the step ends.", hooks[0]["description"]!.GetValue<string>());
        Assert.All(hooks, h => Assert.Equal("host", h["source"]!.GetValue<string>()));
        Assert.Null(hooks[1]["description"]);
    }

    [Fact]
    public async Task Validation_reports_unknown_hook_names_and_accepts_registered_ones()
    {
        RegisterHooks();
        var id = await Pkg.CreateOpenAsync(_client, "hooked-validate");
        const string good = """{ "document": { "name": "g", "steps": [ { "id": "a", "type": "ScriptStep", "hooks": { "onFinalize": "Web.Done" }, "validators": ["Web.NoBad"], "resultValidators": ["Web.Shape"], "properties": { "script": "return 1;" } } ] } }""";
        const string bad = """{ "document": { "name": "b", "steps": [ { "id": "a", "type": "ScriptStep", "validators": ["Nope"], "properties": { "script": "return 1;" } } ] } }""";

        var ok = (await (await _client.PostJsonAsync($"/api/packages/{id}/validate", good)).ReadJsonAsync())!;
        var failed = (await (await _client.PostJsonAsync($"/api/packages/{id}/validate", bad)).ReadJsonAsync())!;

        Assert.True(ok["ok"]!.GetValue<bool>(), ok.ToJsonString());
        Assert.False(failed["ok"]!.GetValue<bool>());
        Assert.Contains("'Nope' is not a registered step validator", failed["errors"]![0]!["message"]!.GetValue<string>());
        Assert.Equal("a", failed["errors"]![0]!["stepId"]!.GetValue<string>());
        Assert.NotNull(failed["errors"]![0]!["line"]);
    }

    [Fact]
    public async Task A_run_applies_the_validators_and_the_yaml_keeps_the_keys()
    {
        RegisterHooks();
        var id = await Pkg.CreateOpenAsync(_client, "hooked-run");
        const string document = """{ "name": "r", "steps": [ { "id": "a", "type": "ScriptStep", "validators": ["Web.NoBad"], "properties": { "script": "return input.v;" } } ] }""";
        Assert.Equal(System.Net.HttpStatusCode.OK, (await _client.PutJsonAsync($"/api/packages/{id}/workflow", $$"""{ "document": {{document}} }""")).StatusCode);

        var yaml = await (await _client.GetAsync($"/api/packages/{id}/yaml")).Content.ReadAsStringAsync();
        var fine = await Http.WaitRunAsync(_client, await Http.StartRunAsync(_client, $$"""{ "package": "{{id}}", "input": { "v": "fine" } }"""));
        var bad = await Http.WaitRunAsync(_client, await Http.StartRunAsync(_client, $$"""{ "package": "{{id}}", "input": { "v": "bad" } }"""));

        Assert.Contains("validators:", yaml);
        Assert.Contains("Web.NoBad", yaml);
        Assert.Equal("completed", fine["status"]!.GetValue<string>());
        Assert.Equal("failed", bad["status"]!.GetValue<string>());
        Assert.Contains("web says bad", bad["error"]!.GetValue<string>());
    }
}
