using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OddAgent.Cli;
using System.Text.Json.Nodes;

namespace OddAgent.Tests;

/// <summary>Command line of the console: what runs and, above all, what must NOT run.</summary>
public sealed class OddCliArgsTests
{
    private static CliOptions Ok(params string[] args)
    {
        CliParseResult result = CliArgs.Parse(args);
        Assert.True(result.CanRun, result.Error);
        return result.Options!;
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("--repo|C:\\r|--help")]
    public void Help_never_runs_and_asks_for_the_usage(string commandLine)
    {
        CliParseResult result = CliArgs.Parse(commandLine.Split('|'));

        Assert.False(result.CanRun);
        Assert.True(result.Help);
        Assert.Null(result.Error);
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("--repo|C:\\r|--bogus|x")]
    [InlineData("C:\\r")]
    [InlineData("--repo")]
    [InlineData("--repo|--quiet")]
    [InlineData("--quiet")]
    [InlineData("--max-cost|abc|--repo|C:\\r")]
    [InlineData("--max-cost|0|--repo|C:\\r")]
    [InlineData("--max-cost|-1|--repo|C:\\r")]
    [InlineData("--quiet=yes|--repo|C:\\r")]
    [InlineData("--turn-timeout|abc|--repo|C:\\r")]
    [InlineData("--turn-timeout|-5|--repo|C:\\r")]
    [InlineData("--turn-timeout|1.5|--repo|C:\\r")]
    [InlineData("--turn-timeout|20161|--repo|C:\\r")]
    [InlineData("--turn-timeout|99999999999|--repo|C:\\r")]
    [InlineData("--repo|C:\\r|--turn-timeout")]
    [InlineData("--grant|powershell|--repo|C:\\r")]
    [InlineData("--grant|cmd.exe|--repo|C:\\r")]
    [InlineData("--grant|C:\\x\\node|--repo|C:\\r")]
    public void An_unknown_missing_or_invalid_argument_never_runs_and_says_why(string commandLine)
    {
        CliParseResult result = CliArgs.Parse(commandLine.Split('|'));

        Assert.False(result.CanRun);
        Assert.False(result.Help);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Fact]
    public void No_arguments_at_all_is_a_usage_error_not_a_run()
    {
        CliParseResult result = CliArgs.Parse([]);

        Assert.False(result.CanRun);
        Assert.Contains("--repo", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_complete_command_line_parses_every_option_and_both_value_syntaxes()
    {
        CliOptions options = Ok("--repo", "C:\\work\\app", "--docs=C:\\work\\docs", "--settings", "C:\\cfg\\odd.settings.json", "--state", "C:\\cfg\\state",
            "--max-cost", "2.5", "--quiet", "--grant", "rustc", "--grant=cargo");

        Assert.Equal("C:\\work\\app", options.Repo);
        Assert.Equal("C:\\work\\docs", options.Docs);
        Assert.Equal("C:\\cfg\\odd.settings.json", options.SettingsFile);
        Assert.Equal("C:\\cfg\\state", options.State);
        Assert.Equal(2.5m, options.MaxCostUsd);
        Assert.True(options.Quiet);
        Assert.Equal(["rustc", "cargo"], options.Grants);
    }

    [Fact]
    public void Defaults_put_docs_and_state_in_folders_next_to_the_repository_and_the_settings_in_the_state()
    {
        CliOptions options = Ok("--repo", "C:\\work\\app\\");

        Assert.Equal("C:\\work\\app.odd-docs", options.Docs);
        Assert.Equal("C:\\work\\app.odd-state", options.State);
        Assert.Equal("C:\\work\\app.odd-state\\odd.settings.json", options.SettingsFile);
        Assert.Null(options.MaxCostUsd);
        Assert.False(options.Quiet);
        Assert.Empty(options.Grants);
    }

    [Fact]
    public void The_host_configuration_comes_from_the_command_line_with_a_fifteen_minute_turn_limit()
    {
        CliOptions options = Ok("--repo", "C:\\work\\app", "--settings", "C:\\cfg\\s.json", "--state", "C:\\cfg\\state");

        Dictionary<string, string?> config = OddCliHost.Configuration(options);

        Assert.Equal("C:\\work\\app", config["OddHost:RepoRoot"]);
        Assert.Equal("C:\\cfg\\s.json", config["OddHost:SettingsFile"]);
        Assert.Equal("C:\\cfg\\state\\odd.allowlist.json", config["OddHost:AllowListFile"]);
        Assert.Equal("C:\\cfg\\state\\persist", config["OddHost:PersistenceDir"]);
        Assert.Equal("60", config["OddHost:TurnTimeoutMinutes"]);
    }

    [Fact]
    public void The_turn_timeout_defaults_to_sixty_minutes_and_takes_the_value_of_the_flag_in_both_syntaxes()
    {
        Assert.Equal(60, Ok("--repo", "C:\\r").TurnTimeoutMinutes);
        Assert.Equal(5, Ok("--repo", "C:\\r", "--turn-timeout", "5").TurnTimeoutMinutes);
        Assert.Equal(90, Ok("--repo", "C:\\r", "--turn-timeout=90").TurnTimeoutMinutes);
        Assert.Equal("5", OddCliHost.Configuration(Ok("--repo", "C:\\r", "--turn-timeout", "5"))["OddHost:TurnTimeoutMinutes"]);
        Assert.Contains("--turn-timeout", CliArgs.Usage, StringComparison.Ordinal);
    }

    [Fact]
    public void A_zero_turn_timeout_means_no_limit_of_its_own_and_gives_the_host_the_largest_value()
    {
        CliOptions options = Ok("--repo", "C:\\r", "--turn-timeout", "0");

        Assert.Equal(0, options.TurnTimeoutMinutes);
        Assert.Equal(CliArgs.MaxTurnTimeoutMinutes, options.EffectiveTurnTimeoutMinutes);
        Assert.Equal(CliArgs.MaxTurnTimeoutMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture), OddCliHost.Configuration(options)["OddHost:TurnTimeoutMinutes"]);
    }

    [Fact]
    public void The_turn_timeout_warning_uses_the_value_of_the_flag()
    {
        OddSettings settings = new() { PipelineTimeoutMinutes = 60 };

        Assert.Null(settings.TurnTimeoutWarning(TimeSpan.FromMinutes(Ok("--repo", "C:\\r").EffectiveTurnTimeoutMinutes)));
        Assert.Null(settings.TurnTimeoutWarning(TimeSpan.FromMinutes(Ok("--repo", "C:\\r", "--turn-timeout", "30").EffectiveTurnTimeoutMinutes)));
        Assert.NotNull(settings.TurnTimeoutWarning(TimeSpan.FromMinutes(Ok("--repo", "C:\\r", "--turn-timeout", "120").EffectiveTurnTimeoutMinutes)));
        Assert.NotNull(settings.TurnTimeoutWarning(TimeSpan.FromMinutes(Ok("--repo", "C:\\r", "--turn-timeout", "0").EffectiveTurnTimeoutMinutes)));
    }

    [Fact]
    public void Option_labels_come_from_strings_or_from_objects_with_a_label()
    {
        Assert.Equal(["a", "b"], ChatLoop.OptionLabels(JsonNode.Parse("""["a","b"]""")));
        Assert.Equal(["Rechazar", "Abono"], ChatLoop.OptionLabels(JsonNode.Parse("""[{"label":"Rechazar","x":1},{"choice":"Abono"}]""")));
        Assert.Equal(["x"], ChatLoop.OptionLabels(JsonNode.Parse("""{"options":["x"]}""")));
        Assert.Empty(ChatLoop.OptionLabels(JsonNode.Parse("""{"foo":1}""")));
        Assert.Empty(ChatLoop.OptionLabels(null));
    }
}

/// <summary>The console loop over the real host services (TurnService, conversations) with the harness engine: scripted model, fake dotnet/git.</summary>
[Collection("OddFakePath")]
public sealed class OddCliLoopTests
{
    private static OddScenario Small() => new() { NeedsFanOut = false };

    private static OddScenario AsksForCargo() => new()
    {
        NeedsFanOut = false,
        ToolCalls = [new ScriptedToolCall(OddCall.CoderRed, 1, "run_command", """{"command":"cargo","args":["--version"],"reason":"ver la versión de cargo"}""")]
    };

    private static OddScenario Decision() => new() { Size = "large", Risk = "high", NeedsDecision = true, Tasks = 3 };

    private sealed record CliRun(int Exit, string Output, string Error, OddHarness Harness);

    /// <summary>Runs <c>OddCliProgram.RunAsync</c> end to end (argument parsing included) over a harness; the returned harness is already disposed only by the caller.</summary>
    private static async Task<CliRun> RunAsync(OddHarness harness, string stdin, bool interactive, params string[] extraArgs)
    {
        string settings = Path.Combine(harness.Root, "odd.settings.json");
        File.WriteAllText(settings, "{}");
        string[] args =
        [
            "--repo", harness.RepoRoot, "--docs", harness.DocsRoot, "--settings", settings, "--state", Path.Combine(harness.Root, "state"),
            .. extraArgs
        ];

        using StringReader input = new(stdin);
        StringWriter output = new();
        StringWriter error = new();
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        int exit = await OddCliProgram.RunAsync(args, input, output, error, interactive, color: false, harden: false,
            services => { services.RemoveAll<OddRuntime>(); services.AddSingleton(harness.Runtime); }, timeout.Token);
        return new CliRun(exit, output.ToString(), error.ToString(), harness);
    }

    [Fact]
    public async Task A_turn_that_finishes_prints_the_report_the_cost_and_the_progress_lines()
    {
        using OddHarness h = new(Small() with { CostPerCallUsd = 0.01m });

        CliRun run = await RunAsync(h, h.Scenario.Message + "\n/salir\n", interactive: false);

        Assert.Equal(0, run.Exit);
        Assert.Contains("Verificado", run.Output, StringComparison.Ordinal);
        Assert.Matches(@"\[coste: turno 0\.\d{4} USD, acumulado 0\.\d{4} USD\]", run.Output);
        Assert.Contains(". paso: Leyendo la petición", run.Output, StringComparison.Ordinal);
        Assert.Contains("modelo ", run.Output, StringComparison.Ordinal);
        Assert.Single(h.Llm.Of(OddCall.Authorize));
    }

    [Fact]
    public async Task Quiet_hides_the_progress_lines_but_keeps_the_answer_and_the_cost()
    {
        using OddHarness h = new(Small() with { CostPerCallUsd = 0.01m });

        CliRun run = await RunAsync(h, h.Scenario.Message + "\n", interactive: false, "--quiet");

        Assert.Equal(0, run.Exit);
        Assert.DoesNotContain(". paso:", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("modelo ", run.Output, StringComparison.Ordinal);
        Assert.Contains("Verificado", run.Output, StringComparison.Ordinal);
        Assert.Contains("[coste:", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_question_from_the_agent_is_shown_and_the_next_line_is_the_answer()
    {
        using OddHarness h = new(Small() with { Intent = "ambiguous", FollowUpIntent = "readonly" });

        CliRun run = await RunAsync(h, "mejora esto\nsolo explícamelo\n", interactive: false, "--quiet");

        Assert.Equal(0, run.Exit);
        Assert.Contains("El agente pregunta: " + OddScenario.AmbiguousQuestion, run.Output, StringComparison.Ordinal);
        // The whole console goes in the message: xUnit cuts the strings of Assert.Contains, and this has to be read from a CI log.
        Assert.True(run.Output.Contains(OddScenario.ReadonlyAnswer, StringComparison.Ordinal), run.Output + run.Error);
        Assert.Equal(2, h.Llm.Of(OddCall.Authorize).Count);
        Assert.Contains("solo explícamelo", h.Llm.Of(OddCall.Authorize)[1].User, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_permission_request_shows_command_args_reason_and_risk_and_an_s_grants_it()
    {
        using OddHarness h = new(AsksForCargo());

        CliRun run = await RunAsync(h, h.Scenario.Message + "\ns\n", interactive: true, "--quiet");

        Assert.Equal(0, run.Exit);
        Assert.Contains("comando: cargo", run.Output, StringComparison.Ordinal);
        Assert.Contains("args:    --version", run.Output, StringComparison.Ordinal);
        Assert.Contains("motivo:  ver la versión de cargo", run.Output, StringComparison.Ordinal);
        Assert.Contains("riesgo:  high", run.Output, StringComparison.Ordinal);
        Assert.Contains("-> concedido.", run.Output, StringComparison.Ordinal);
        Assert.Contains("Verificado", run.Output, StringComparison.Ordinal);
        Assert.True(h.Runtime.AllowList.Contains("cargo"));
        Assert.Contains(OddPermissions.GrantedMessage("cargo"), h.Llm.Of(OddCall.CoderRed)[1].User, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_permission_request_answered_n_or_with_an_empty_line_is_denied_and_the_allow_list_is_untouched()
    {
        foreach (string answer in new[] { "n", "" })
        {
            using OddHarness h = new(AsksForCargo());

            CliRun run = await RunAsync(h, h.Scenario.Message + "\n" + answer + "\n", interactive: true, "--quiet");

            Assert.Equal(0, run.Exit);
            Assert.Contains("-> denegado.", run.Output, StringComparison.Ordinal);
            Assert.False(h.Runtime.AllowList.Contains("cargo"));
            Assert.Contains(OddPermissions.DeniedMessage("cargo"), h.Llm.Of(OddCall.CoderRed)[1].User, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Non_interactive_mode_denies_a_permission_unless_it_is_granted_by_name()
    {
        using OddHarness denied = new(AsksForCargo());
        CliRun a = await RunAsync(denied, denied.Scenario.Message + "\n", interactive: false, "--quiet");
        Assert.Contains("-> denegado (modo no interactivo", a.Output, StringComparison.Ordinal);
        Assert.False(denied.Runtime.AllowList.Contains("cargo"));

        using OddHarness granted = new(AsksForCargo());
        CliRun b = await RunAsync(granted, granted.Scenario.Message + "\n", interactive: false, "--quiet", "--grant", "cargo");
        Assert.Contains("-> concedido (--grant).", b.Output, StringComparison.Ordinal);
        Assert.True(granted.Runtime.AllowList.Contains("cargo"));
        Assert.Contains("Verificado", b.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_suspended_run_shows_its_options_and_a_number_resumes_it_with_that_option()
    {
        using OddHarness h = new(Decision());

        CliRun run = await RunAsync(h, h.Scenario.Message + "\n1\n", interactive: false, "--quiet");

        Assert.Equal(0, run.Exit);
        Assert.Contains("El agente espera una decision: " + OddScenario.DecisionQuestion, run.Output, StringComparison.Ordinal);
        Assert.Contains("1) Rechazar", run.Output, StringComparison.Ordinal);
        Assert.Contains("Verificado", run.Output, StringComparison.Ordinal);
        Assert.Equal(3, h.Llm.Of(OddCall.CoderGreen).Count);
        Assert.Single(h.Llm.Of(OddCall.Plan)); // resumed, not repeated
    }

    [Fact]
    public async Task The_cost_limit_is_shown_and_the_conversation_goes_on()
    {
        using OddHarness h = new(Small() with { CostPerCallUsd = 1m, MaxCostUsd = 2.5m });

        CliRun run = await RunAsync(h, h.Scenario.Message + "\notra vez\n", interactive: false, "--quiet");

        Assert.Equal(0, run.Exit);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(run.Output, "Tope de coste alcanzado").Count);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(run.Output, @"\[coste:").Count);
    }

    [Fact]
    public async Task End_of_input_and_the_exit_word_end_the_session_with_code_0()
    {
        using OddHarness h = new(Small());

        CliRun exit = await RunAsync(h, "/salir\nesto no se lee\n", interactive: false);
        CliRun eof = await RunAsync(h, "", interactive: false);

        Assert.Equal(0, exit.Exit);
        Assert.Equal(0, eof.Exit);
        Assert.Empty(h.Llm.Calls);
    }

    [Fact]
    public async Task Help_and_unknown_arguments_exit_2_without_building_the_host_creating_folders_or_calling_the_model()
    {
        string root = Path.Combine(Path.GetTempPath(), "odd-cli-usage-" + Guid.NewGuid().ToString("N")[..8]);
        string repo = Path.Combine(root, "app");
        Directory.CreateDirectory(repo);
        try
        {
            string[][] cases = [["--help"], ["--repo", repo, "--help"], ["--repo", repo, "--bogus"], ["--repo", repo, "--max-cost"], ["--bogus"], []];
            foreach (string[] args in cases)
            {
                bool built = false;
                using StringReader input = new("hola\n");
                StringWriter output = new();
                StringWriter error = new();

                int exit = await OddCliProgram.RunAsync(args, input, output, error, interactive: false, color: false, harden: false, _ => built = true, CancellationToken.None);

                Assert.Equal(2, exit);
                Assert.False(built, "the host must not be built for a command line that does not run");
                Assert.Contains("Uso:", error.ToString(), StringComparison.Ordinal);
                Assert.Equal("", output.ToString());
                Assert.Equal("hola\n", input.ReadToEnd().Replace("\r\n", "\n"));
            }

            // Nothing was created next to the repository (docs and state default there).
            Assert.Equal([repo], Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task A_configuration_error_exits_1_with_the_message_and_never_reaches_the_model()
    {
        string root = Path.Combine(Path.GetTempPath(), "odd-cli-config-" + Guid.NewGuid().ToString("N")[..8]);
        string repo = Path.Combine(root, "app");
        Directory.CreateDirectory(repo);
        try
        {
            using StringReader input = new("hola\n");
            StringWriter output = new();
            StringWriter error = new();

            // The settings file does not exist: reported at start-up, before a conversation exists.
            int exit = await OddCliProgram.RunAsync(["--repo", repo, "--settings", Path.Combine(root, "no-such.json"), "--state", Path.Combine(root, "state")],
                input, output, error, interactive: false, color: false, harden: false, null, CancellationToken.None);

            Assert.Equal(1, exit);
            Assert.Contains("no-such.json", error.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("tu>", output.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task The_max_cost_option_overrides_the_cap_of_the_settings_file()
    {
        string root = Path.Combine(Path.GetTempPath(), "odd-cli-cap-" + Guid.NewGuid().ToString("N")[..8]);
        string repo = Path.Combine(root, "app");
        Directory.CreateDirectory(repo);
        const string KeyVar = "ODD_CLI_TEST_KEY";
        string? old = Environment.GetEnvironmentVariable(KeyVar);
        Environment.SetEnvironmentVariable(KeyVar, "dummy-not-a-secret");
        try
        {
            string settings = Path.Combine(root, "odd.settings.json");
            File.WriteAllText(settings, """
                { "serviceType": "openai", "baseUrl": "http://127.0.0.1:9/v1", "apiKeyEnvVar": "ODD_CLI_TEST_KEY", "defaultModel": "m", "allowSameVerifierModel": true, "maxCostUsd": 3,
                  "prices": { "m": { "inputPerMillion": 1, "outputPerMillion": 2 } } }
                """);
            CliParseResult parsed = CliArgs.Parse(["--repo", repo, "--settings", settings, "--state", Path.Combine(root, "state"), "--max-cost", "0.5"]);
            Assert.True(parsed.CanRun, parsed.Error);

            using CliServices services = OddCliHost.Build(parsed.Options!);

            Assert.Equal(0.5m, services.Runtime.Options.Settings.MaxCostUsd);
            await Task.CompletedTask;
        }
        finally
        {
            Environment.SetEnvironmentVariable(KeyVar, old);
            Directory.Delete(root, recursive: true);
        }
    }
}

/// <summary>Provider settings an Azure OpenAI deployment needs: api-version and inference options merged over the package's provider block.</summary>
public sealed class OddSettingsAzureTests
{
    private static JsonObject PackageConfig()
        => JsonNode.Parse(File.ReadAllText(Path.Combine(OddHarness.PackageDirectory, "config.json")))!.AsObject();

    private const string AzureJson = """
        {
          "serviceType": "azure-openai",
          "baseUrl": "https://example.cognitiveservices.azure.com/",
          "apiVersion": "2024-08-01-preview",
          "inference": { "UseMaxCompletionTokens": true, "RequestTimeoutSeconds": 300, "Options": { "reasoning_effort": "none" } },
          "defaultModel": "gpt-6-luna",
          "allowSameVerifierModel": true,
          "prices": { "gpt-6-luna": { "inputPerMillion": 0.1, "outputPerMillion": 0.5 } },
          "maxCostUsd": 3
        }
        """;

    [Fact]
    public void ApiVersion_and_inference_are_merged_into_the_provider_and_keep_what_the_package_had()
    {
        OddSettings settings = OddSettings.FromJson(AzureJson);
        settings.ApiKey = "dummy";

        JsonObject provider = settings.ApplyTo(PackageConfig(), null)["Providers"]!["Main"]!.AsObject();

        Assert.Equal("azure-openai", (string?)provider["ServiceType"]);
        Assert.Equal("2024-08-01-preview", (string?)provider["ApiVersion"]);
        Assert.True((bool)provider["Inference"]!["UseMaxCompletionTokens"]!);
        Assert.Equal(300, (int)provider["Inference"]!["RequestTimeoutSeconds"]!);
        Assert.Equal("none", (string?)provider["Inference"]!["Options"]!["reasoning_effort"]);
        Assert.True((bool)provider["Inference"]!["JsonSupport"]!); // from the package's own block
        Assert.Equal(0.2, (double)provider["Inference"]!["Temperature"]!, 3);
    }

    [Fact]
    public void Azure_without_an_api_version_is_a_configuration_error_at_start_up()
    {
        OddSettings settings = OddSettings.FromJson(AzureJson.Replace("\"apiVersion\": \"2024-08-01-preview\",", "", StringComparison.Ordinal));
        settings.ApiKey = "dummy";

        OddConfigurationException e = Assert.Throws<OddConfigurationException>(() => settings.ApplyTo(PackageConfig(), null));

        Assert.Contains("apiVersion", e.Message, StringComparison.Ordinal);
    }
}
