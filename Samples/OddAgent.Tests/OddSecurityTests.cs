using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.Script.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using OddAgent.Host;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace OddAgent.Tests;

/// <summary>
/// Findings of the independent security review (docs/odd-agent/IMPLEMENTACION.md, «Seguridad»): environment of the children, cost cap, task state,
/// Host header, metering, concurrency, paths, deny list, git metadata, memory and persisted state.
/// </summary>
[Collection("OddFakePath")]
public sealed class OddSecurityTests
{
    private static OddScenario Small() => new() { NeedsFanOut = false };

    private const string AskCargo = """{"command":"cargo","args":["--version"],"reason":"ver la versión de cargo"}""";

    private static JObject Out(IStepResult result)
    {
        Assert.False(result.HasError, result.Error?.Message);
        return (JObject)(result.Value as JToken ?? JToken.FromObject(result.Value!));
    }

    private static int Count(OddHarness h, OddCall kind) => h.Llm.Of(kind).Count;

    private static string Str(JsonObject o, string name) => (string)o[name]!;

    private static string TempDir(string prefix = "odd-sec-")
    {
        string dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static bool Present(OddHarness h, string key) => h.Context.Metadata.TryGetValue(key, out object? v) && v is JToken { Type: not JTokenType.Null };

    // ── A1: environment of the children and job object ───────────────────────

    [Fact]
    public async Task A1_run_command_child_gets_a_minimal_environment_and_never_the_secrets()
    {
        string[] names = ["ODD_LLM_API_KEY", "ODD_HOST_RepoRoot", "ODD_TEST_PLAIN", "MY_APP_TOKEN", "NuGetPackageSourceCredentials_feed", "ODD_SEC_OTHER", "NUGET_FEED_BLOCKED", "NUGET_FEED_OK", "DOTNET_ODD_FLAG", "HTTP_PROXY"];
        Dictionary<string, string?> before = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        using OddHarness h = new(new OddScenario());
        await h.PrepareAsync();
        try
        {
            Environment.SetEnvironmentVariable("ODD_LLM_API_KEY", "sk-secret-api-key-value");
            Environment.SetEnvironmentVariable("ODD_HOST_RepoRoot", "C:\\secret-repo");
            Environment.SetEnvironmentVariable("ODD_TEST_PLAIN", "plain-value-odd");
            Environment.SetEnvironmentVariable("MY_APP_TOKEN", "token-value-123");
            Environment.SetEnvironmentVariable("NuGetPackageSourceCredentials_feed", "Username=a;Password=b");
            Environment.SetEnvironmentVariable("ODD_SEC_OTHER", "other-odd-value");
            Environment.SetEnvironmentVariable("NUGET_FEED_BLOCKED", "blocked-by-name");
            Environment.SetEnvironmentVariable("NUGET_FEED_OK", "feed-ok-value");
            Environment.SetEnvironmentVariable("DOTNET_ODD_FLAG", "1");
            Environment.SetEnvironmentVariable("HTTP_PROXY", "http://user:proxy-pass@proxy.local:8080");
            ChildEnvironment.Block("NUGET_FEED_BLOCKED");

            string result = await ToolSandbox.Call(new RunCommandTool(), h.Context, new { command = "dotnet", args = new[] { "__print_env__" } });

            Assert.StartsWith("exitCode: 0", result, StringComparison.Ordinal);
            Assert.Contains("ENV:PATH=", result, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ENV:NUGET_FEED_OK=feed-ok-value", result, StringComparison.Ordinal);
            Assert.Contains("ENV:DOTNET_ODD_FLAG=1", result, StringComparison.Ordinal);
            foreach (string leaked in new[] { "sk-secret-api-key-value", "secret-repo", "plain-value-odd", "token-value-123", "Password=b", "other-odd-value", "blocked-by-name", "proxy-pass" })
            {
                Assert.DoesNotContain(leaked, result, StringComparison.Ordinal);
            }

            Assert.DoesNotContain("ENV:ComSpec=", result, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            foreach ((string name, string? value) in before)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    [Fact]
    public void A1_child_environment_allow_list_rules()
    {
        Dictionary<string, string> built = ChildEnvironment.Build(new Dictionary<string, string?>
        {
            ["PATH"] = "x", ["SystemRoot"] = "C:\\Windows", ["TEMP"] = "t", ["HOME"] = "h", ["COMPUTERNAME"] = "pc", ["ComSpec"] = "cmd",
            ["ODD_LLM_API_KEY"] = "k", ["AWS_SECRET_ACCESS_KEY"] = "s", ["GITHUB_TOKEN"] = "g", ["RANDOM_VAR"] = "r", ["DOTNET_CLI_HOME"] = "d", ["GIT_CONFIG_COUNT"] = "0"
        });

        Assert.Equal(["COMPUTERNAME", "DOTNET_CLI_HOME", "GIT_CONFIG_COUNT", "HOME", "PATH", "SystemRoot", "TEMP"], built.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    [Fact]
    public void A1_the_job_object_kills_what_a_command_leaves_alive_when_it_is_closed()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using ChildProcessJob job = ChildProcessJob.Create();
        Assert.True(job.IsJob);
        using Process leftover = Process.Start(new ProcessStartInfo("ping", "-n 60 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        Assert.True(job.Assign(leftover));
        Assert.False(leftover.HasExited);

        job.Dispose();

        Assert.True(leftover.WaitForExit(10_000), "the process did not die with the job");
    }

    // ── A2: prices and the cost cap ──────────────────────────────────────────

    private static JsonObject PackageConfig() => JsonNode.Parse(File.ReadAllText(Path.Combine(OddHarness.PackageDirectory, "config.json")))!.AsObject();

    private static OddSettings Settings(string json) => WithKey(OddSettings.FromJson(json));

    private static OddSettings WithKey(OddSettings s)
    {
        s.ApiKey = "dummy-key";
        return s;
    }

    private const string ModelsJson = """
        "models": { "Triage": "m-small", "Explorer": "m-small", "Planner": "m-big", "Scribe": "m-small", "Coder": "m-big", "Verifier": "m-other", "Reporter": "m-small" }
        """;

    [Fact]
    public void A2_a_cost_cap_with_unpriced_models_fails_naming_them()
    {
        OddSettings s = Settings("{" + ModelsJson + ", \"maxCostUsd\": 5, \"prices\": { \"m-small\": { \"inputPerMillion\": 1, \"outputPerMillion\": 2 } } }");

        OddConfigurationException e = Assert.Throws<OddConfigurationException>(() => s.ApplyTo(PackageConfig(), null));

        Assert.Contains("m-big", e.Message, StringComparison.Ordinal);
        Assert.Contains("m-other", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("m-small,", e.Message, StringComparison.Ordinal);
        Assert.Contains("AllowUnpricedModels", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A2_prices_are_written_as_the_models_of_the_provider_and_the_cap_is_accepted()
    {
        OddSettings s = Settings("{" + ModelsJson + ", \"maxCostUsd\": 5, \"prices\": { \"m-small\": { \"inputPerMillion\": 1, \"outputPerMillion\": 2, \"cachedInputPerMillion\": 0.5 },"
            + " \"m-big\": { \"inputPerMillion\": 10, \"outputPerMillion\": 20 }, \"m-other\": { \"inputPerMillion\": 11, \"outputPerMillion\": 21 } } }");

        JsonObject config = s.ApplyTo(PackageConfig(), null);

        JsonArray models = config["Providers"]!["Main"]!["Models"]!.AsArray();
        Assert.Equal(3, models.Count);
        JsonNode small = models.Single(m => (string?)m!["Name"] == "m-small")!;
        Assert.Equal(1m, (decimal)small["InputPricePerMillion"]!);
        Assert.Equal(2m, (decimal)small["OutputPricePerMillion"]!);
        Assert.Equal(0.5m, (decimal)small["CachedInputPricePerMillion"]!);
        Assert.Null(models.Single(m => (string?)m!["Name"] == "m-big")!["CachedInputPricePerMillion"]);
    }

    [Fact]
    public void A2_the_opt_out_no_cap_and_an_injected_service_skip_the_check_and_a_negative_price_is_refused()
    {
        string unpriced = "{" + ModelsJson + ", \"maxCostUsd\": 5";
        Assert.NotNull(Settings(unpriced + ", \"allowUnpricedModels\": true }").ApplyTo(PackageConfig(), null));
        Assert.NotNull(Settings("{" + ModelsJson + ", \"maxCostUsd\": 0 }").ApplyTo(PackageConfig(), null));
        Assert.NotNull(Settings(unpriced + " }").ApplyTo(PackageConfig(), "openai"));

        OddSettings viaEnv = OddSettings.Load(null, name => name == OddSettings.EnvAllowUnpricedModels ? "true" : null);
        Assert.True(viaEnv.AllowUnpricedModels);

        OddSettings negative = Settings("{" + ModelsJson + ", \"prices\": { \"m-small\": { \"inputPerMillion\": -1, \"outputPerMillion\": 2 } } }");
        Assert.Contains("negative", Assert.Throws<OddConfigurationException>(() => negative.Validate()).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A2_the_shipped_example_settings_carry_prices_for_every_role_model_and_bind()
    {
        OddSettings s = OddSettings.Load(Path.Combine(AppContext.BaseDirectory, "odd.settings.example.json"), _ => null);
        s.ApiKey = "dummy-key";

        Assert.True(s.MaxCostUsd > 0);
        JsonObject config = s.ApplyTo(PackageConfig(), null);
        Assert.NotEmpty(config["Providers"]!["Main"]!["Models"]!.AsArray());
    }

    [Fact]
    public void A2_the_runtime_refuses_to_start_a_cap_over_unpriced_models()
    {
        OddSettings s = Settings("{ \"serviceType\": \"openai\", " + ModelsJson + ", \"maxCostUsd\": 5 }");
        string repo = TempDir();
        try
        {
            Assert.Throws<OddConfigurationException>(() => OddRuntime.Create(new OddRuntimeOptions { RepoRoot = repo, PackageDirectory = OddHarness.PackageDirectory, Settings = s }));
        }
        finally
        {
            Directory.Delete(repo, recursive: true);
        }
    }

    // ── M1 / M2: per-call meter, cap between iterations ──────────────────────

    private sealed class FixedLlm(int promptTokens, int completionTokens, string model) : ILlmService
    {
        public int Calls { get; private set; }

        public string Name => "openai";

        public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(LlmResult.Success([new LlmResponse { Content = "x", FinishReason = FinishReason.Stop }], promptTokens: promptTokens, completionTokens: completionTokens, model: model));
        }

        public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public int EstimateTokenCount(string text) => 1;

        public int GetMaxContextTokens(string? model = null) => 1;
    }

    [Fact]
    public async Task M1_the_meter_prices_each_call_as_it_returns_and_refuses_the_next_one_over_the_cap()
    {
        Dictionary<string, OddModelPrice> prices = new(StringComparer.OrdinalIgnoreCase) { ["m1"] = new OddModelPrice { InputPerMillion = 1, OutputPerMillion = 2, CachedInputPerMillion = 0.5m } };
        FixedLlm inner = new(1_000_000, 1_000_000, "m1");
        MeteringLlmService meter = new(inner, prices);
        PipelineContext context = new();
        CostGuardMiddleware.SetLimit(context, 0.5m);
        LlmRequest request = new() { Model = "m1", Conversation = new AITaskAgent.LLM.Conversation.Context.ConversationContext() };

        using (OddCostScope.Enter(context))
        {
            LlmResult first = await meter.InvokeAsync(request);
            Assert.True(first.IsSuccess);
            Assert.Equal(3m, CostGuardMiddleware.Spent(context)); // 1M prompt at 1 + 1M completion at 2

            // Over the cap: the next call is not made and answers the typed cut.
            LlmResult second = await meter.InvokeAsync(request);
            Assert.False(second.IsSuccess);
            Assert.IsType<CostLimitExceededException>(second.Error);
            Assert.Equal(1, inner.Calls);
            Assert.Equal(3m, CostGuardMiddleware.Spent(context));
        }

        // Cached prompt tokens are billed at the cached price.
        FixedLlm cachedInner = new(1_000_000, 0, "m1");
        Assert.Equal(1.5m, new MeteringLlmService(cachedInner, prices).CostOf(LlmResult.Success([new LlmResponse { Content = "x", FinishReason = FinishReason.Stop }], promptTokens: 2_000_000, cachedPromptTokens: 1_000_000, model: "m1"), "m1"));
    }

    [Fact]
    public async Task M1_the_cost_of_the_calls_of_a_cancelled_turn_is_still_added_to_the_conversation()
    {
        OddScenario scenario = Small() with
        {
            CostPerCallUsd = 0.01m,
            ToolCalls = [new ScriptedToolCall(OddCall.CoderRed, 1, "list_dir", """{"DirectoryPath":"."}""")]
        };
        using HostCase h = new(scenario);
        (_, JsonObject first) = await h.Turn(new { message = "primero" });
        string id = Str(first, "idConversacion");
        TurnService turns = h.Service<TurnService>();
        ConversationStore store = h.Service<ConversationStore>();
        decimal before = store.Find(id)!.CostUsd;

        // Cancel the client in the middle of the tool loop of the coder: after the call that asked for the tool, before the follow-up.
        using CancellationTokenSource client = new();
        int started = h.Harness.Llm.Calls.Count;
        h.Harness.Llm.BeforeCall = async ct =>
        {
            if (h.Harness.Llm.Calls.Count - started >= 6)
            {
                await client.CancelAsync();
                await Task.Delay(Timeout.Infinite, ct);
            }
        };

        try
        {
            await turns.RunAsync(new TurnRequest { IdConversacion = id, Message = "segundo" }, client.Token);
        }
        catch (OperationCanceledException)
        {
            // Expected: the client went away.
        }

        decimal spent = store.Find(id)!.CostUsd - before;
        Assert.True(spent >= 0.06m, $"the six finished calls cost 0.06 USD, only {spent} was recorded");
    }

    [Fact]
    public async Task M2_the_cap_acts_between_the_iterations_of_a_tool_loop_not_only_after_the_step()
    {
        // Five calls before the coder (recall, authorize, scout, frame, plan) cost 0.05; the coder's first call (it asks for a tool) takes the run to 0.06, over the
        // cap of 0.055: its follow-up call after the tool result must not be made.
        OddScenario scenario = Small() with
        {
            CostPerCallUsd = 0.01m,
            MaxCostUsd = 0.055m,
            ToolCalls = [new ScriptedToolCall(OddCall.CoderRed, 1, "list_dir", """{"DirectoryPath":"."}""")]
        };
        using OddHarness h = new(scenario);
        await h.PrepareAsync();

        IStepResult result = await h.RunAsync().WaitAsync(TimeSpan.FromMinutes(3));

        Assert.True(result.HasError);
        Assert.IsType<CostLimitExceededException>(result.Error?.OriginalException);
        Assert.Equal(1, Count(h, OddCall.CoderRed));
        Assert.True(CostGuardMiddleware.Spent(h.Context) <= 0.061m);
    }

    // ── A3: the task state is closed with the task ───────────────────────────

    [Fact]
    public async Task A3_a_completed_task_is_cleared_and_the_next_message_goes_through_authorize()
    {
        using OddHarness h = new(new OddScenario { Size = "large", Risk = "low", Tasks = 2, NeedsFanOut = false });
        await h.PrepareAsync();

        JObject first = Out(await h.RunAsync().WaitAsync(TimeSpan.FromMinutes(3)));

        Assert.Equal("done", (string?)first["status"]);
        Assert.False(Present(h, "taskDoc"));
        Assert.False(Present(h, "plan"));
        Assert.False(Present(h, "done"));
        Assert.False(Present(h, "evidence"));
        Assert.NotNull(h.Meta("taskDoc")); // the snapshot of what was closed
        Assert.Equal(2, ((JArray)h.Meta("done")!).Count);
        int authorize = Count(h, OddCall.Authorize);

        h.NextTurn();
        JObject second = Out(await h.RunAsync().WaitAsync(TimeSpan.FromMinutes(3)));

        Assert.Equal("done", (string?)second["status"]);
        Assert.Equal(authorize + 1, Count(h, OddCall.Authorize)); // it did not enter through `resume`
        Assert.Equal(2, Count(h, OddCall.Plan));
    }

    [Fact]
    public async Task A3_a_task_with_pending_work_keeps_its_state()
    {
        using OddHarness h = new(new OddScenario { Size = "large", Risk = "high", Tasks = 1, NeedsFanOut = false, VerifierRejectsTimes = 99 });
        await h.PrepareAsync();

        JObject json = Out(await h.RunAsync().WaitAsync(TimeSpan.FromMinutes(5)));

        Assert.Equal("done", (string?)json["status"]);
        Assert.True(Present(h, "taskDoc"));
        Assert.True(Present(h, "plan"));
        Assert.Empty((JArray)h.Meta("done")!);
    }

    [Fact]
    public async Task A3_with_a_task_open_a_message_that_continues_it_resumes_and_closes_it()
    {
        using OddHarness h = new(new OddScenario { Resume = true, Tasks = 3, Message = "sigue" });
        await h.PrepareAsync();

        JObject json = Out(await h.RunAsync().WaitAsync(TimeSpan.FromMinutes(3)));

        Assert.Equal("done", (string?)json["status"]);
        Assert.Equal(1, Count(h, OddCall.Authorize));
        Assert.Equal(0, Count(h, OddCall.Plan));
        Assert.Equal(2, Count(h, OddCall.CoderRed)); // T2 and T3
        Assert.False(Present(h, "taskDoc")); // all done: closed
    }

    [Fact]
    public async Task A3_with_a_task_open_another_request_does_not_resume_it_and_starts_a_new_task()
    {
        using OddHarness h = new(new OddScenario { Resume = true, Size = "small", Tasks = 3, FirstIsNewRequest = true, NeedsFanOut = false });
        await h.PrepareAsync();

        JObject json = Out(await h.RunAsync().WaitAsync(TimeSpan.FromMinutes(3)));

        Assert.Equal("done", (string?)json["status"]);
        Assert.Equal(2, Count(h, OddCall.Authorize)); // the gate and the normal flow
        Assert.Equal(1, Count(h, OddCall.Plan));
        Assert.Equal(3, Count(h, OddCall.CoderRed)); // the three tasks of the NEW plan (resuming the open one would have worked T2 and T3 only)
        Assert.False(Present(h, "taskDoc"));
    }

    [Fact]
    public async Task A3_with_a_task_open_a_readonly_question_keeps_it_and_an_ambiguous_message_asks_then_resumes()
    {
        using (OddHarness readonlyCase = new(new OddScenario { Resume = true, Intent = "readonly", Tasks = 3 }))
        {
            await readonlyCase.PrepareAsync();
            JObject json = Out(await readonlyCase.RunAsync().WaitAsync(TimeSpan.FromMinutes(3)));
            Assert.Equal(OddScenario.ReadonlyAnswer, (string?)json["response"]);
            Assert.True(Present(readonlyCase, "taskDoc"));
            Assert.Equal(0, Count(readonlyCase, OddCall.CoderRed));
        }

        using OddHarness h = new(new OddScenario { Resume = true, Intent = "ambiguous", FollowUpIntent = "change", Tasks = 3, Message = "sigue?" });
        await h.PrepareAsync();
        JObject ask = Out(await h.RunAsync().WaitAsync(TimeSpan.FromMinutes(3)));
        Assert.Equal("awaiting_user", (string?)ask["status"]);
        Assert.Equal(OddScenario.AmbiguousQuestion, (string?)ask["question"]);
        Assert.True(Present(h, "taskDoc"));

        h.NextTurn();
        JObject resumed = Out(await h.RunAsync(new JObject { ["message"] = "sí, continúa" }).WaitAsync(TimeSpan.FromMinutes(3)));
        Assert.Equal("done", (string?)resumed["status"]);
        Assert.Equal(2, Count(h, OddCall.Authorize));
        Assert.Equal(2, Count(h, OddCall.CoderRed));
    }

    // ── A4: Host header ──────────────────────────────────────────────────────

    private static async Task<HttpStatusCode> Get(HostCase h, string path, string? host, string? key = null)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, path);
        if (host is not null)
        {
            request.Headers.Host = host;
        }

        if (key is not null)
        {
            request.Headers.Add("X-Api-Key", key);
        }

        return (await h.Client.SendAsync(request)).StatusCode;
    }

    [Fact]
    public async Task A4_a_foreign_Host_header_is_refused_with_or_without_a_key_and_loopback_names_pass()
    {
        using (HostCase open = new(Small()))
        {
            Assert.Equal(HttpStatusCode.OK, await Get(open, "/health", "localhost"));
            Assert.Equal(HttpStatusCode.OK, await Get(open, "/health", "127.0.0.1:5200"));
            Assert.Equal(HttpStatusCode.OK, await Get(open, "/health", "[::1]:5200"));
            Assert.Equal(HttpStatusCode.MisdirectedRequest, await Get(open, "/health", "evil.example.com"));
            Assert.Equal(HttpStatusCode.MisdirectedRequest, await Get(open, "/health", "evil.example.com:5200"));
            Assert.Equal(HttpStatusCode.MisdirectedRequest, await Get(open, "/health", "localhost:9999"));

            // The rebinding case on the endpoint that matters: no key is needed on loopback, so the Host header is the only guard.
            (HttpStatusCode code, JsonObject body) = await TurnWithHost(open, "evil.example.com");
            Assert.Equal(HttpStatusCode.MisdirectedRequest, code);
            Assert.Equal("host_not_allowed", Str(body, "error"));
            Assert.Equal(0, Count(open.Harness, OddCall.Authorize));
        }

        const string key = "host-key-0123456789";
        using HostCase keyed = new(Small(), new() { ["HostApiKey"] = key });
        Assert.Equal(HttpStatusCode.MisdirectedRequest, await Get(keyed, "/health", "evil.example.com", key));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(keyed, "/turn", "localhost", null));
        Assert.Equal(HttpStatusCode.OK, await Get(keyed, "/health", "localhost", key));
    }

    private static async Task<(HttpStatusCode Code, JsonObject Body)> TurnWithHost(HostCase h, string host)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, "/turn") { Content = JsonContent.Create(new { message = "hola" }) };
        request.Headers.Host = host;
        HttpResponseMessage response = await h.Client.SendAsync(request);
        string text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, JsonNode.Parse(text)!.AsObject());
    }

    [Fact]
    public async Task A4_AllowedHosts_replaces_the_default_list()
    {
        using HostCase h = new(Small(), new() { ["AllowedHosts:0"] = "myhost.lan" });

        Assert.Equal(HttpStatusCode.OK, await Get(h, "/health", "myhost.lan"));
        Assert.Equal(HttpStatusCode.OK, await Get(h, "/health", "MYHOST.lan:5200"));
        Assert.Equal(HttpStatusCode.MisdirectedRequest, await Get(h, "/health", "localhost"));
    }

    [Fact]
    public void A4_beyond_loopback_the_default_accepts_any_host_because_a_key_is_already_required()
    {
        string root = TempDir();
        try
        {
            string repo = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            File.WriteAllText(Path.Combine(root, "odd.settings.json"), "{}");
            IConfiguration wide = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["urls"] = "http://0.0.0.0:5200" }).Build();
            ResolvedHostOptions options = HostConfig.Resolve(new OddHostOptions { RepoRoot = repo, HostApiKey = "a-key-0123456789abcdef" }, wide, root);

            Assert.Equal(["*"], options.AllowedHosts);
            Assert.True(HostConfig.IsHostAllowed("anything.example", 5200, options));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ── M2: concurrency and the budget of the host ───────────────────────────

    [Fact]
    public async Task M2_one_turn_at_a_time_in_the_host_and_a_second_one_that_cannot_get_a_slot_gets_429()
    {
        using HostCase h = new(Small(), new() { ["TurnQueueSeconds"] = "1" });
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Harness.Llm.BeforeCall = async ct =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
        };

        Task<(HttpStatusCode Code, JsonObject Body)> running = h.Turn(new { message = "primero" });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));

        (HttpStatusCode busy, JsonObject body) = await h.Turn(new { message = "otra conversación" });
        Assert.Equal((HttpStatusCode)429, busy);
        Assert.Equal("host_busy", Str(body, "error"));

        release.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await running.WaitAsync(TimeSpan.FromSeconds(30))).Code);
    }

    [Fact]
    public async Task M2_a_daily_budget_of_the_host_stops_the_turns_once_spent()
    {
        using HostCase h = new(Small() with { CostPerCallUsd = 0.01m }, new() { ["MaxGlobalCostUsd"] = "0.05" });

        (_, JsonObject first) = await h.Turn(new { message = "primero" });
        Assert.Equal("cost_limit", Str(first, "status"));
        int calls = h.Harness.Llm.Calls.Count;
        Assert.True(h.Service<GlobalBudget>().SpentToday >= 0.05m);

        (_, JsonObject second) = await h.Turn(new { message = "segundo, otra conversación" });
        Assert.Equal("cost_limit", Str(second, "status"));
        Assert.Equal(calls, h.Harness.Llm.Calls.Count); // not a single model call
        Assert.Contains("today", Str(second, "error"), StringComparison.Ordinal);
    }

    [Fact]
    public void M2_the_budget_rolls_over_at_midnight_utc_and_survives_a_restart()
    {
        string dir = TempDir();
        try
        {
            ManualClock clock = new(new DateTimeOffset(2026, 11, 1, 23, 0, 0, TimeSpan.Zero));
            GlobalBudget first = new(1m, dir, clock);
            first.Add(0.4m);
            Assert.Equal(0.6m, first.Remaining);

            Assert.Equal(0.4m, new GlobalBudget(1m, dir, clock).SpentToday);

            clock.Advance(TimeSpan.FromHours(2));
            Assert.Equal(0m, first.SpentToday);
            Assert.Equal(0m, new GlobalBudget(1m, dir, clock).SpentToday);
            Assert.Null(new GlobalBudget(0m, null, clock).Remaining);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ── M3: deny list and risk ───────────────────────────────────────────────

    [Theory]
    [InlineData("python"), InlineData("python3.12"), InlineData("NODE.EXE"), InlineData("npx"), InlineData("msbuild"), InlineData("csi"), InlineData("dotnet-script")]
    [InlineData("regsvr32"), InlineData("certutil"), InlineData("curl"), InlineData("wget"), InlineData("ssh"), InlineData("reg"), InlineData("net1"), InlineData("mklink"), InlineData("explorer")]
    [InlineData("winget"), InlineData("perl"), InlineData("ruby3.3"), InlineData("git-bash"), InlineData("schtasks"), InlineData("icacls")]
    public void M3_interpreters_installers_and_network_clients_are_never_allowed(string name)
    {
        Assert.True(CommandNames.IsBlocked(name));
        Assert.Throws<ArgumentException>(() => new AllowListStore().Allow(name));
    }

    [Theory]
    [InlineData("dotnet"), InlineData("git"), InlineData("cargo"), InlineData("make")]
    public void M3_dotnet_and_git_stay_allowed_by_the_users_decision(string name)
        => Assert.False(CommandNames.IsBlocked(name));

    [Fact]
    public async Task M3_the_permission_request_says_how_risky_the_name_is()
    {
        Assert.Equal("low", CommandNames.RiskOf("dotnet"));
        Assert.Equal("low", CommandNames.RiskOf("GIT"));
        Assert.Equal("high", CommandNames.RiskOf("cargo"));

        using HostCase h = new(Small() with { ToolCalls = [new ScriptedToolCall(OddCall.CoderRed, 1, "run_command", AskCargo)] });
        (_, JsonObject body) = await h.Turn(new { message = h.Harness.Scenario.Message });

        Assert.Equal("awaiting_permission", Str(body, "status"));
        Assert.Equal("high", (string?)body["permission"]!["risk"]);
    }

    // ── M4: where the configuration lives ────────────────────────────────────

    private static OddHostOptions Options(string repo, string settings, string? allow = null, string? persistence = null, string? docs = null)
        => new() { RepoRoot = repo, SettingsFile = settings, AllowListFile = allow, PersistenceDir = persistence, DocsRoot = docs };

    [Fact]
    public void M4_settings_allow_list_and_persistence_inside_the_repository_are_refused()
    {
        string root = TempDir();
        try
        {
            string repo = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            Directory.CreateDirectory(Path.Combine(repo, "docs"));
            string outside = Path.Combine(root, "cfg.json");
            File.WriteAllText(outside, "{}");
            string inside = Path.Combine(repo, "odd.settings.json");
            File.WriteAllText(inside, "{}");
            IConfiguration none = new ConfigurationBuilder().Build();

            Assert.NotNull(HostConfig.Resolve(Options(repo, outside), none, root));

            Assert.Contains("SettingsFile", Assert.Throws<OddConfigurationException>(() => HostConfig.Resolve(Options(repo, inside), none, root)).Message, StringComparison.Ordinal);
            Assert.Contains("AllowListFile", Assert.Throws<OddConfigurationException>(() => HostConfig.Resolve(Options(repo, outside, Path.Combine(repo, "docs", "allow.json")), none, root)).Message, StringComparison.Ordinal);
            Assert.Contains("PersistenceDir", Assert.Throws<OddConfigurationException>(() => HostConfig.Resolve(Options(repo, outside, persistence: Path.Combine(repo, "state")), none, root)).Message, StringComparison.Ordinal);

            // The documents repository is writable by the agent too, wherever it is.
            string docs = Directory.CreateDirectory(Path.Combine(root, "docs-elsewhere")).FullName;
            string settingsInDocs = Path.Combine(docs, "odd.settings.json");
            File.WriteAllText(settingsInDocs, "{}");
            Assert.Contains("DocsRoot", Assert.Throws<OddConfigurationException>(() => HostConfig.Resolve(Options(repo, settingsInDocs, docs: docs), none, root)).Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void M4_a_link_that_leads_into_the_repository_does_not_hide_the_file()
    {
        string root = TempDir();
        try
        {
            string repo = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            string real = Path.Combine(repo, "odd.settings.json");
            File.WriteAllText(real, "{}");
            string link = Path.Combine(root, "lnk");
            try
            {
                Directory.CreateSymbolicLink(link, repo);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                return; // creating links needs a privilege this machine does not give the test
            }

            string viaLink = Path.Combine(link, "odd.settings.json");
            Assert.True(PathReal.IsUnder(viaLink, repo));
            Assert.Throws<OddConfigurationException>(() => HostConfig.Resolve(Options(repo, viaLink), new ConfigurationBuilder().Build(), root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task M4_B10_a_documents_root_outside_the_repository_is_granted_to_the_file_tools_and_host_file_as_a_second_root()
    {
        string root = TempDir();
        try
        {
            string repo = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            string docs = Directory.CreateDirectory(Path.Combine(root, "docs")).FullName;
            OddSettings settings = new() { ApiKey = "dummy" };
            foreach (string role in OddRoles.All)
            {
                settings.Models[role] = OddRoles.Marker(role);
            }

            using OddRuntime runtime = OddRuntime.Create(new OddRuntimeOptions
            {
                RepoRoot = repo,
                DocsRoot = docs,
                PackageDirectory = OddHarness.PackageDirectory,
                Settings = settings,
                LlmService = new ScriptedOddLlm(new OddScenario(), docs)
            });

            string[] fileRoots = [.. runtime.Services.GetRequiredService<ScriptHostOptions>().FileRoots];
            Assert.Equal([repo, docs], fileRoots);
            Assert.Contains(Path.GetFullPath(docs), AITaskAgent.FileTools.FileToolsConfiguration.AllowedDirectories.Select(Path.GetFullPath));

            // A documents root inside the repository adds nothing.
            ITool write = runtime.Services.GetServices<ITool>().Last(t => t.Name == "write_to_file");
            string target = Path.Combine(docs, "odd", "note.md");
            string result = await write.ExecuteAsync(new JObject { ["TargetFile"] = target, ["CodeContent"] = "hola", ["Overwrite"] = true }.ToString(), new PipelineContext(), "test", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Assert.DoesNotContain("Access denied", result, StringComparison.Ordinal);
            Assert.True(File.Exists(target), result);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // ── M5: bare names of dotnet and git ─────────────────────────────────────

    [Fact]
    public async Task M5_a_dotnet_exe_where_windows_looks_first_makes_the_policy_refuse_the_command_and_the_host_refuse_to_start()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string root = TempDir();
        try
        {
            string repo = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            string appDir = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
            string cwd = Directory.CreateDirectory(Path.Combine(root, "cwd")).FullName;
            Assert.Empty(ProcessHardening.Check(repo, appDir, cwd));

            File.WriteAllText(Path.Combine(cwd, "git.exe"), "planted");
            File.WriteAllText(Path.Combine(repo, "dotnet.exe"), "planted");
            IReadOnlyList<string> problems = ProcessHardening.Check(repo, appDir, cwd);
            Assert.Equal(2, problems.Count);
            Assert.Contains(problems, p => p.Contains("RepoRoot", StringComparison.Ordinal) && p.Contains("dotnet", StringComparison.Ordinal));
            Assert.Throws<OddConfigurationException>(() => ProcessHardening.Enforce(repo, appDir, cwd));

            Assert.Equal(Path.Combine(cwd, "git.exe"), AllowListExecPolicy.ShadowedBy("git", [appDir, cwd]));
            Assert.Null(AllowListExecPolicy.ShadowedBy("dotnet", [appDir, cwd]));

            // The policy itself: a bare name that something planted in the searched folders would shadow is denied.
            string original = Environment.CurrentDirectory;
            try
            {
                Environment.CurrentDirectory = cwd;
                AllowListExecPolicy policy = new(repo);
                ExecStepPolicyDecisionShim decision = await ExecStepPolicyDecisionShim.Evaluate(policy, "git");
                Assert.False(decision.Allowed);
                Assert.Contains("would start", decision.Reason, StringComparison.Ordinal);
            }
            finally
            {
                Environment.CurrentDirectory = original;
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed record ExecStepPolicyDecisionShim(bool Allowed, string? Reason)
    {
        public static async Task<ExecStepPolicyDecisionShim> Evaluate(AllowListExecPolicy policy, string name)
        {
            AITaskAgent.Core.Steps.ExecStepPolicyDecision d = await policy.EvaluateAsync(new AITaskAgent.Core.Steps.ExecRequest("s", name, [], null, [], false, false), default);
            return new ExecStepPolicyDecisionShim(d.Allowed, d.Reason);
        }
    }

    // ── B1-B3: names and arguments ───────────────────────────────────────────

    [Theory]
    [InlineData("dotnet", true)]
    [InlineData("dotnet.exe", true)]
    [InlineData("my_tool-2+x", true)]
    [InlineData("dotnet.", false)]
    [InlineData("dotnet ", false)]
    [InlineData("dоtnet", false)] // Cyrillic o
    [InlineData("dotnet\u200b", false)] // zero-width space
    [InlineData("été", false)]
    [InlineData("-x", false)]
    public void B2_bare_names_are_ASCII_without_a_trailing_dot_or_space(string name, bool expected)
        => Assert.Equal(expected, CommandNames.IsBare(name));

    [Fact]
    public void B1_a_PATH_entry_that_is_rooted_but_not_fully_qualified_or_inside_the_repository_is_ignored()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string tmp = TempDir("odd-b1-");
        string oldPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        try
        {
            File.WriteAllText(Path.Combine(tmp, "odd-b1-tool.exe"), "x");
            string driveless = tmp[2..]; // "\Users\...\odd-b1-..." : rooted on the current drive, not fully qualified
            Environment.SetEnvironmentVariable("PATH", driveless);
            Assert.False(Path.IsPathFullyQualified(driveless));
            Assert.Null(RunCommandTool.Resolve("odd-b1-tool"));

            Environment.SetEnvironmentVariable("PATH", tmp);
            Assert.Equal(Path.Combine(tmp, "odd-b1-tool.exe"), RunCommandTool.Resolve("odd-b1-tool"));
            Assert.Null(RunCommandTool.Resolve("odd-b1-tool", repoRoot: Path.GetDirectoryName(tmp)!)); // inside the repository: where the agent writes
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", oldPath);
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Theory]
    [InlineData("a,b"), InlineData("a;b"), InlineData("a=b"), InlineData("(x)"), InlineData("a&b"), InlineData("a%b")]
    public async Task B3_a_batch_script_refuses_arguments_with_comma_semicolon_equals_and_parentheses(string arg)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using OddHarness h = new(new OddScenario());
        await h.PrepareAsync();
        File.WriteAllText(Path.Combine(h.BinDir, "odd-b3.cmd"), "@echo off\r\necho ok\r\n");
        h.Runtime.AllowList.Allow("odd-b3");

        string refused = await ToolSandbox.Call(new RunCommandTool(), h.Context, new { command = "odd-b3", args = new[] { arg } });
        Assert.Contains(".cmd/.bat", refused, StringComparison.Ordinal);

        string ran = await ToolSandbox.Call(new RunCommandTool(), h.Context, new { command = "odd-b3", args = new[] { "plain" } });
        Assert.StartsWith("exitCode: 0", ran, StringComparison.Ordinal);
    }

    // ── B5: memory ───────────────────────────────────────────────────────────

    [Fact]
    public async Task B5_the_index_skips_oversized_documents_and_a_cap_of_documents_and_says_so()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();
        await ToolSandbox.Call(new MemorySaveTool(), ctx, new { path = "demo/pagos/uno", title = "Uno", content = "primero alfa" });
        string area = Path.Combine(sb.MemoryRoot, "demo", "pagos");
        File.WriteAllText(Path.Combine(area, "enorme.md"), new string('x', (int)MemoryStore.MaxDocumentBytes + 10));
        await ToolSandbox.Call(new MemorySaveTool(), ctx, new { path = "demo/pagos/dos", title = "Dos", content = "segundo beta" });

        string context = await ToolSandbox.Call(new MemoryContextTool(), ctx, new { });

        Assert.Contains("Aviso", context, StringComparison.Ordinal);
        Assert.Contains("over", context, StringComparison.Ordinal);
        Assert.Contains("demo/pagos/uno", context, StringComparison.Ordinal);

        MemoryStore store = MemoryStore.For(sb.MemoryRoot);
        store.MaxDocuments = 1;
        _ = store.Entries(null, 5);
        Assert.Contains("only the first 1", store.SyncWarning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task B5_a_md_that_is_a_link_is_not_followed()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();
        await ToolSandbox.Call(new MemorySaveTool(), ctx, new { path = "demo/pagos/real", title = "Real", content = "documento real" });
        string secret = Path.Combine(sb.Root, "secreto.md");
        File.WriteAllText(secret, "---\ntitle: \"Secreto\"\ntype: note\n---\n\ncontenido-fuera-de-la-memoria");
        string link = Path.Combine(sb.MemoryRoot, "demo", "pagos", "enlace.md");
        try
        {
            File.CreateSymbolicLink(link, secret);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return;
        }

        string found = await ToolSandbox.Call(new MemorySearchTool(), ctx, new { query = "contenido-fuera-de-la-memoria" });

        Assert.DoesNotContain("enlace", found, StringComparison.Ordinal);
        Assert.Contains("linked", MemoryStore.For(sb.MemoryRoot).SyncWarning ?? "", StringComparison.Ordinal);
    }

    // ── B6 / B7 / B8 / B9 ────────────────────────────────────────────────────

    private static ResolvedHostOptions Resolved(string? persistence) => new()
    {
        RepoRoot = "C:\\repo",
        DocsRoot = "C:\\repo\\docs",
        SettingsFile = "C:\\cfg.json",
        AllowListFile = "C:\\allow.json",
        PersistenceDir = persistence,
        MaxConversations = 10,
        ConversationTtl = TimeSpan.FromHours(1),
        MaxEventBuffer = 10,
        MaxMessageChars = 1000,
        EventTextMaxChars = 100,
        TurnTimeout = TimeSpan.FromMinutes(1),
        KeepAlive = TimeSpan.FromSeconds(1)
    };

    [Fact]
    public void B6_a_stored_suspended_context_and_conversation_are_written_with_the_secrets_masked()
    {
        string dir = TempDir();
        try
        {
            SecretRedactor redactor = new(["sk-super-secret-value-123"]);
            ConversationStore store = new(Resolved(dir), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<ConversationStore>.Instance, redactor);
            Conversation conversation = store.Create();
            conversation.Keys["userMessage"] = new JValue("mi clave es sk-super-secret-value-123");
            conversation.Denied.Add("cargo");
            PipelineContext context = new();
            context.Metadata["leak"] = new JValue("salida de una tool: sk-super-secret-value-123");

            store.Save(conversation);
            Assert.True(store.SaveContext(conversation.Id, context));

            foreach (string file in Directory.GetFiles(dir, "*.json"))
            {
                string text = File.ReadAllText(file);
                Assert.DoesNotContain("sk-super-secret-value-123", text, StringComparison.Ordinal);
            }

            Assert.Contains("***", File.ReadAllText(Path.Combine(dir, conversation.Id + ".json")), StringComparison.Ordinal);
            Assert.Contains("cargo", File.ReadAllText(Path.Combine(dir, conversation.Id + ".json")), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void B7_a_name_that_cannot_be_removed_from_the_file_stays_allowed_in_memory_too()
    {
        string dir = TempDir();
        try
        {
            string path = Path.Combine(dir, "allow.json");
            AllowListStore store = new(path);
            Assert.True(store.Allow("make"));
            File.Delete(path);
            Directory.CreateDirectory(path); // the file can no longer be written: it is a folder now

            Assert.ThrowsAny<Exception>(() => store.Remove("make"));

            Assert.True(store.Contains("make"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void B8_a_short_host_key_is_refused()
    {
        string root = TempDir();
        try
        {
            string repo = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            File.WriteAllText(Path.Combine(root, "odd.settings.json"), "{}");
            IConfiguration none = new ConfigurationBuilder().Build();

            OddConfigurationException e = Assert.Throws<OddConfigurationException>(() => HostConfig.Resolve(new OddHostOptions { RepoRoot = repo, HostApiKey = "short-key" }, none, root));
            Assert.Contains("HostApiKey is too short", e.Message, StringComparison.Ordinal);
            Assert.NotNull(HostConfig.Resolve(new OddHostOptions { RepoRoot = repo, HostApiKey = new string('k', HostConfig.MinApiKeyLength) }, none, root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task B8_a_big_answer_and_a_big_body_are_413()
    {
        using HostCase h = new(Small(), new() { ["MaxMessageChars"] = "100", ["MaxRequestBodyBytes"] = "2000" });

        (HttpStatusCode answerCode, JsonObject answer) = await h.Turn(new { idContexto = new string('a', 32), answer = new { choice = new string('x', 200) } });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, answerCode);
        Assert.Equal("answer_too_long", Str(answer, "error"));

        (HttpStatusCode bodyCode, JsonObject body) = await h.Turn(new { message = new string('x', 3000) });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, bodyCode);
        Assert.Equal("body_too_large", Str(body, "error"));
        Assert.Equal(0, Count(h.Harness, OddCall.Authorize));
    }

    [Fact]
    public async Task B9_a_denial_lasts_the_whole_conversation_until_the_user_grants_the_name()
    {
        OddScenario scenario = Small() with
        {
            ToolCalls =
            [
                new ScriptedToolCall(OddCall.CoderRed, 1, "run_command", AskCargo),
                new ScriptedToolCall(OddCall.CoderRed, 2, "run_command", AskCargo),
                new ScriptedToolCall(OddCall.CoderRed, 3, "run_command", AskCargo)
            ]
        };
        using HostCase h = new(scenario);
        (_, JsonObject asked) = await h.Turn(new { message = h.Harness.Scenario.Message });
        string id = Str(asked, "idConversacion");
        Assert.Equal("awaiting_permission", Str(asked, "status"));

        (_, JsonObject denied) = await h.Turn(new { idConversacion = id, permission = new { command = "cargo", grant = false } });
        Assert.Equal("done", Str(denied, "status"));
        Assert.Contains("cargo", h.Service<ConversationStore>().Find(id)!.Denied);

        // A later turn of the same conversation: the model asks again, and the tool answers the denial instead of asking the user.
        (_, JsonObject later) = await h.Turn(new { idConversacion = id, message = "otra vez, por favor" });
        Assert.Equal("done", Str(later, "status"));
        Assert.Contains("ya denegó", h.Harness.Llm.Of(OddCall.CoderRed).Last(c => c.ToolResult is not null).ToolResult, StringComparison.Ordinal);

        // The denial is saved with the conversation and an explicit grant lifts it.
        (HttpStatusCode code, JsonObject lifted) = await h.Turn(new { idConversacion = id, permission = new { command = "cargo", grant = true } });
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal("done", Str(lifted, "status"));
        Assert.DoesNotContain("cargo", h.Service<ConversationStore>().Find(id)!.Denied);
        Assert.True(h.Runtime.AllowList.Contains("cargo"));
    }

    // ── EXTRA: git metadata ──────────────────────────────────────────────────

    [Theory]
    [InlineData(".git/config", true)]
    [InlineData(".git\\hooks\\pre-commit", true)]
    [InlineData("sub/.git/config", true)]
    [InlineData("sub/dir/.GIT/HEAD", true)]
    [InlineData(".git./config", true)]
    [InlineData(".git /config", true)]
    [InlineData("GIT~1/config", true)]
    [InlineData(".git::$INDEX_ALLOCATION/config", true)]
    [InlineData(".gitmodules", true)]
    [InlineData("a/.gitattributes", true)]
    [InlineData("/workspace/.git/config", true)]
    [InlineData("/.git/config", true)]
    [InlineData(".gitignore", false)]
    [InlineData("src/git/readme.md", false)]
    [InlineData("src/Program.cs", false)]
    [InlineData("docs/.github/workflows/ci.yml", false)]
    public void EXTRA_git_metadata_paths_are_recognised(string written, bool expected)
    {
        string repo = Path.Combine(Path.GetTempPath(), "odd-git-guard-repo");
        string arguments = new JObject { ["TargetFile"] = written }.ToString();

        Assert.Equal(expected, GitMetadataGuard.TargetsGitMetadata(arguments, repo) is not null);
    }

    [Fact]
    public async Task EXTRA_the_writing_file_tools_of_the_engine_refuse_git_metadata_and_still_write_elsewhere()
    {
        using OddHarness h = new(new OddScenario());
        await h.PrepareAsync();
        string[] guarded = ["write_to_file", "replace_file_content", "multi_replace_file_content"];

        foreach (string name in guarded)
        {
            ITool tool = h.Runtime.Services.GetServices<ITool>().Last(t => t.Name == name);
            Assert.IsType<GitMetadataGuard>(tool);
            Assert.IsType<GitMetadataGuard>(AITaskAgent.LLM.Tools.Implementation.AvailableTools.Instance.GetTool(name));
        }

        ITool write = h.Runtime.Services.GetServices<ITool>().Last(t => t.Name == "write_to_file");
        Directory.CreateDirectory(Path.Combine(h.RepoRoot, ".git"));

        string denied = await write.ExecuteAsync(new JObject { ["TargetFile"] = ".git/config", ["CodeContent"] = "[alias]\n x = !calc", ["Overwrite"] = true }.ToString(), h.Context, "test", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        Assert.StartsWith("Error:", denied, StringComparison.Ordinal);
        Assert.Contains("metadatos de git", denied, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(h.RepoRoot, ".git", "config")));

        string ok = await write.ExecuteAsync(new JObject { ["TargetFile"] = "src/nota.txt", ["CodeContent"] = "hola", ["Overwrite"] = true }.ToString(), h.Context, "test", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        Assert.DoesNotContain("metadatos de git", ok, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(h.RepoRoot, "src", "nota.txt")), ok);
    }
}
