using System.Diagnostics;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using AITaskAgent.CopilotCli;

namespace AITaskAgent.CopilotCli.Tests;

/// <summary>Configuration and observation helpers for the Copilot provider probes.</summary>
internal static class CopilotKit
{
    public const string ProviderPath = $"{ProbeKit.Llm}:Providers:Copilot";

    /// <summary>Process name of the fake <c>copilot</c> (assembly name of FakeCopilot).</summary>
    public const string FakeProcessName = "copilot-fake";

    public static string FakeCopilotExe => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "copilot-fake.exe" : "copilot-fake");

    /// <summary>Provider <c>Copilot</c> (service type <c>copilot-cli</c>) pointing at the fake CLI, with no profile.</summary>
    public static Dictionary<string, string?> CopilotProviderSettings(string logFile, string tempDir, int requestTimeoutSeconds = 30) => new()
    {
        [$"{ProviderPath}:ServiceType"] = CopilotCliLlmService.ServiceName,
        [$"{ProviderPath}:BaseUrl"] = FakeCopilotExe,
        [$"{ProviderPath}:Inference:RequestTimeoutSeconds"] = requestTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
        [$"{ProviderPath}:Inference:Options:Env:FAKE_COPILOT_LOG"] = logFile,
        [$"{ProviderPath}:Inference:Options:PassEnv:0"] = "DOTNET_ROOT",
        [$"{ProviderPath}:Inference:Options:PassEnv:1"] = "DOTNET_ROOT(x86)",
        [$"{ProviderPath}:Inference:Options:PassEnv:2"] = "DOTNET_HOST_PATH",
        [$"{ProviderPath}:Inference:Options:TempDirectory"] = tempDir
    };

    /// <summary>The provider above plus profile <c>Analyst</c> bound to it (model <c>auto</c>) and the DefaultProfile the environment requires.</summary>
    public static Dictionary<string, string?> CopilotFakeSettings(string logFile, string tempDir, int requestTimeoutSeconds = 30)
    {
        Dictionary<string, string?> settings = CopilotProviderSettings(logFile, tempDir, requestTimeoutSeconds);
        settings[$"{ProbeKit.Llm}:DefaultProfile"] = "Analyst";
        settings[$"{ProbeKit.Llm}:Profiles:Analyst:Provider"] = "Copilot";
        settings[$"{ProbeKit.Llm}:Profiles:Analyst:Model"] = "auto";
        return settings;
    }

    /// <summary>Host with the Copilot provider.</summary>
    public static ServiceProvider Build(IDictionary<string, string?> settings) => ProbeKit.Build(settings, s => s.AddCopilotCliLlmService());

    /// <summary>The <c>CopilotCliErrorKind</c> of the <see cref="LlmProviderException"/> found in the error's exception chain, or null.</summary>
    public static string? ErrorKind(IStepResult result)
    {
        for (Exception? current = result.Error?.OriginalException; current != null; current = current.InnerException)
        {
            if (current is LlmProviderException provider)
            {
                return provider.Data[CopilotCliException.DataKey]?.ToString();
            }
        }

        return null;
    }

    /// <summary>One JSON object per call the fake logged (empty when it never ran).</summary>
    public static List<JObject> ReadLog(string logFile)
    {
        if (!File.Exists(logFile))
        {
            return [];
        }

        using FileStream stream = new(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using StreamReader reader = new(stream);
        return [.. reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JObject.Parse(l))];
    }

    /// <summary>Pids the fake wrote to <c>&lt;log&gt;.pids</c>, one per process it started.</summary>
    public static List<int> Pids(string logFile)
    {
        string path = logFile + ".pids";
        if (!File.Exists(path))
        {
            return [];
        }

        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using StreamReader reader = new(stream);
        return [.. reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => int.Parse(l.Trim(), System.Globalization.CultureInfo.InvariantCulture))];
    }

    private static bool Alive(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            return !process.HasExited && process.ProcessName.Equals(FakeProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>No fake process that wrote its pid to the log's pid file is still running after <paramref name="waitMs"/> (polled).</summary>
    public static void AssertNoFakeAlive(string logFile, int waitMs)
    {
        Stopwatch watch = Stopwatch.StartNew();
        List<int> alive;
        while ((alive = [.. Pids(logFile).Where(Alive)]).Count > 0 && watch.ElapsedMilliseconds < waitMs)
        {
            Thread.Sleep(100);
        }

        Assert.True(alive.Count == 0, $"{FakeProcessName} still running after {waitMs} ms: {string.Join(", ", alive)}");
    }
}

/// <summary>
/// Offline proofs of the <c>copilot-cli</c> provider through the framework composition: a profile (Analyst) bound by configuration to the
/// provider, a YAML LlmStep, and FakeCopilot standing in for the CLI. Nothing here calls a real model.
/// </summary>
[Trait("Category", "Offline")]
[Trait("Probe", "CopilotProvider")]
public sealed class CopilotProviderProbeTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    private const string VerdictSchema = """
        {
          "$schema": "http://json-schema.org/draft-07/schema#",
          "type": "object",
          "properties": {
            "verdict": { "type": "string", "enum": ["ok", "fail"] },
            "count": { "type": "integer" }
          },
          "required": ["verdict", "count"],
          "additionalProperties": false
        }
        """;

    private const string Canary = "FAKE_COPILOT_CANARY";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "studio-probe-" + Guid.NewGuid().ToString("N")[..10]);

    private readonly Xunit.Abstractions.ITestOutputHelper _output = output;

    private string Dir
    {
        get
        {
            Directory.CreateDirectory(_dir);
            return _dir;
        }
    }

    private string TempRoot => Path.Combine(Dir, "tmp");

    private string LogFile => Path.Combine(Dir, "fake.log");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string Yaml(string marker, bool structured = true) => $"""
        name: copilot-probe
        steps:
          - id: ask
            type: LlmStep
            profileName: Analyst
            {(structured ? "outputSchema: ProbeVerdict" : "")}
            maxRetries: 1
            userPrompt: '{marker}'
        """;

    private async Task<IStepResult> RunAsync(string marker, int requestTimeoutSeconds = 30, bool structured = true, Action<Dictionary<string, string?>>? tweak = null, CancellationToken ct = default)
    {
        Dictionary<string, string?> settings = CopilotKit.CopilotFakeSettings(LogFile, TempRoot, requestTimeoutSeconds);
        tweak?.Invoke(settings);
        await using var provider = CopilotKit.Build(settings);
        await ProbeKit.RegisterSchemaAsync(provider, "ProbeVerdict", VerdictSchema);
        return await ProbeKit.RunYamlAsync(provider, Yaml(marker, structured), new JObject(), ct);
    }

    [Fact]
    public async Task Structured_result_through_the_Analyst_profile_is_schema_valid()
    {
        IStepResult result = await RunAsync("""[[fake:text:{"verdict":"ok","count":2}]]""");

        Assert.False(result.HasError, result.Error?.Message);
        JToken value = Assert.IsAssignableFrom<JToken>(result.Value);
        Assert.Equal("ok", value.Value<string>("verdict"));
        Assert.Equal(2, value.Value<int>("count"));
        Assert.Single(CopilotKit.ReadLog(LogFile));
        // the per-call folder under TempDirectory is removed when the call ends
        Assert.True(!Directory.Exists(TempRoot) || Directory.GetFileSystemEntries(TempRoot).Length == 0, "per-call folders must be deleted");
        Assert.IsAssignableFrom<LlmStepResult>(result);
    }

    [Fact]
    public async Task A_non_conforming_answer_is_rejected_with_the_schema_violations()
    {
        IStepResult result = await RunAsync("""[[fake:text:{"wrong":1}]]""");

        Assert.True(result.HasError);
        string message = result.Error!.Message;
        _output.WriteLine("schema rejection message: " + message);
        Assert.Contains("PropertyRequired", message);
        Assert.Contains("NoAdditionalPropertiesAllowed", message);
        Assert.Contains("#/wrong", message);
    }

    [Fact]
    public async Task Provider_timeout_fails_as_Timeout_and_leaves_no_process()
    {
        Stopwatch watch = Stopwatch.StartNew();
        IStepResult result = await RunAsync("[[fake:timeout]]", requestTimeoutSeconds: 3, structured: false);
        watch.Stop();

        Assert.True(result.HasError);
        Assert.Equal("Timeout", CopilotKit.ErrorKind(result));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(40), $"took {watch.Elapsed}");
        Assert.NotEmpty(CopilotKit.Pids(LogFile));
        CopilotKit.AssertNoFakeAlive(LogFile, 5000);
    }

    [Fact]
    public async Task Caller_cancellation_surfaces_as_cancellation_and_leaves_no_process()
    {
        using CancellationTokenSource cts = new();
        bool started = false;
        Task cancelWhenStarted = Task.Run(async () =>
        {
            Stopwatch wait = Stopwatch.StartNew();
            while (CopilotKit.Pids(LogFile).Count == 0 && wait.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(50);
            }

            started = CopilotKit.Pids(LogFile).Count > 0;
            await Task.Delay(1000);
            await cts.CancelAsync();
        });

        bool cancelled = false;
        try
        {
            IStepResult result = await RunAsync("[[fake:timeout]]", structured: false, ct: cts.Token);
            cancelled = result.HasError && FindInChain<OperationCanceledException>(result.Error?.OriginalException) != null;
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        await cancelWhenStarted;
        Assert.True(started, "the fake copilot never started, so the orphan check below would prove nothing");
        Assert.True(cancelled, "cancellation must surface as OperationCanceledException (thrown or as the error's OriginalException)");
        CopilotKit.AssertNoFakeAlive(LogFile, 5000);
    }

    [Fact]
    public async Task Auth_failure_is_typed_AuthRequired()
    {
        IStepResult result = await RunAsync("[[fake:auth]]", structured: false);

        Assert.True(result.HasError);
        Assert.Equal("AuthRequired", CopilotKit.ErrorKind(result));
    }

    [Fact]
    public async Task A_crash_is_typed_ExitCode()
    {
        IStepResult result = await RunAsync("[[fake:crash]]", structured: false);

        Assert.True(result.HasError);
        Assert.Equal("ExitCode", CopilotKit.ErrorKind(result));
        Assert.Contains("fake copilot crashed", result.Error!.Message);
    }

    [Fact]
    public async Task Non_JSON_output_is_typed_InvalidOutput()
    {
        IStepResult result = await RunAsync("[[fake:invalid]]", structured: false);

        Assert.True(result.HasError);
        Assert.Equal("InvalidOutput", CopilotKit.ErrorKind(result));
    }

    [Fact]
    public async Task A_missing_executable_is_typed_CliNotFound_before_any_start()
    {
        string missing = Path.Combine(Dir, "no-such-copilot.exe");
        IStepResult result = await RunAsync("[[fake:text:ok]]", structured: false, tweak: s => s[$"{CopilotKit.ProviderPath}:BaseUrl"] = missing);

        Assert.True(result.HasError);
        Assert.Equal("CliNotFound", CopilotKit.ErrorKind(result));
        Assert.Empty(CopilotKit.ReadLog(LogFile));
    }

    [Fact]
    public async Task A_script_BaseUrl_is_refused_as_InvalidSettings_before_any_start()
    {
        string script = Path.Combine(Dir, "copilot.cmd");
        await File.WriteAllTextAsync(script, "@echo off\r\necho should never run\r\n");

        IStepResult result = await RunAsync("[[fake:text:ok]]", structured: false, tweak: s => s[$"{CopilotKit.ProviderPath}:BaseUrl"] = script);

        Assert.True(result.HasError);
        Assert.Equal("InvalidSettings", CopilotKit.ErrorKind(result));
        Assert.Empty(CopilotKit.ReadLog(LogFile));
    }

    [Fact]
    public async Task An_unlisted_host_variable_does_not_reach_the_child_unless_named_in_PassEnv()
    {
        string? previous = Environment.GetEnvironmentVariable(Canary);
        Environment.SetEnvironmentVariable(Canary, "canary-value");
        try
        {
            IStepResult unlisted = await RunAsync("[[fake:text:ok]]", structured: false);
            Assert.False(unlisted.HasError, unlisted.Error?.Message);
            List<JObject> first = CopilotKit.ReadLog(LogFile);
            Assert.Single(first);
            Assert.False(first[0].Value<bool>("canarySeen"), "an unlisted host variable must not reach the child");

            File.Delete(LogFile);
            IStepResult named = await RunAsync("[[fake:text:ok]]", structured: false, tweak: s => s[$"{CopilotKit.ProviderPath}:Inference:Options:PassEnv:3"] = Canary);
            Assert.False(named.HasError, named.Error?.Message);
            List<JObject> second = CopilotKit.ReadLog(LogFile);
            Assert.Single(second);
            Assert.True(second[0].Value<bool>("canarySeen"), "named in PassEnv: the child must see the variable");
        }
        finally
        {
            Environment.SetEnvironmentVariable(Canary, previous);
        }
    }

    [Fact]
    public async Task The_fake_receives_every_deny_rule_no_allow_flag_and_a_distinct_empty_working_folder_per_call()
    {
        for (int i = 0; i < 2; i++)
        {
            IStepResult result = await RunAsync("[[fake:text:ok]]", structured: false);
            Assert.False(result.HasError, result.Error?.Message);
        }

        List<JObject> calls = CopilotKit.ReadLog(LogFile);
        Assert.Equal(2, calls.Count);
        foreach (JObject call in calls)
        {
            string[] args = [.. call["args"]!.Select(a => a.ToString())];
            foreach (string kind in new[] { "shell", "write", "read", "url", "memory" })
            {
                Assert.Contains($"--deny-tool={kind}", args);
            }

            Assert.DoesNotContain(args, a => a.StartsWith("--allow", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(args, a => a.Equals("--yolo", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("--disallow-temp-dir", args);
            Assert.Contains("--no-auto-update", args);
            Assert.Equal("auto", args[Array.IndexOf(args, "--model") + 1]);
            Assert.Equal("30", args[Array.IndexOf(args, "--max-ai-credits") + 1]);

            string work = call.Value<string>("workDir")!;
            Assert.False(string.IsNullOrWhiteSpace(work));
            Assert.Equal(0, call.Value<int>("workDirEntries"));
            Assert.Equal(Path.GetFullPath(work), Path.GetFullPath(call.Value<string>("cwd")!).TrimEnd('\\'));
            Assert.StartsWith(Path.GetFullPath(TempRoot), Path.GetFullPath(work), StringComparison.OrdinalIgnoreCase);
        }

        Assert.NotEqual(calls[0].Value<string>("workDir"), calls[1].Value<string>("workDir"));
    }

    [Fact]
    public async Task Attachments_the_provider_cannot_send_are_reported_with_a_warning_and_the_call_still_runs()
    {
        // They used to be dropped in silence: the model answered as if it had seen nothing, and nothing said why.
        var logger = new WarningRecorder();
        var service = new CopilotCliLlmService(logger, name => Environment.GetEnvironmentVariable(name));
        var conversation = new ConversationContext();
        conversation.AddUserMessage("[[fake:text:hello]]",
            [new MessageAttachment { Kind = AttachmentKind.Image, MediaType = "image/png", DataBase64 = "iVBORw0KGgo=" }]);
        LlmRequest request = new()
        {
            Conversation = conversation,
            Model = "auto",
            BaseUrl = CopilotKit.FakeCopilotExe,
            Options = JObject.FromObject(new
            {
                Env = new Dictionary<string, string> { ["FAKE_COPILOT_LOG"] = LogFile },
                PassEnv = new[] { "DOTNET_ROOT", "DOTNET_ROOT(x86)", "DOTNET_HOST_PATH" },
                TempDirectory = TempRoot
            })
        };

        LlmResult result = await service.InvokeAsync(request);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Contains(logger.Warnings, w => w.Contains("1 attachment(s)", StringComparison.Ordinal));
    }

    private sealed class WarningRecorder : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                lock (Warnings) Warnings.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public async Task The_service_returns_model_tokens_and_the_usage_credits_in_NativeResponse()
    {
        Dictionary<string, string?> settings = CopilotKit.CopilotFakeSettings(LogFile, TempRoot);
        await using var provider = CopilotKit.Build(settings);
        CopilotCliLlmService service = provider.GetServices<ILlmService>().OfType<CopilotCliLlmService>().Single();
        LlmRequest request = new()
        {
            Conversation = new ConversationContext().AddUserMessage("[[fake:text:hello]]"),
            Model = "auto",
            BaseUrl = CopilotKit.FakeCopilotExe,
            Options = JObject.FromObject(new
            {
                Env = new Dictionary<string, string> { ["FAKE_COPILOT_LOG"] = LogFile },
                PassEnv = new[] { "DOTNET_ROOT", "DOTNET_ROOT(x86)", "DOTNET_HOST_PATH" },
                TempDirectory = TempRoot
            })
        };

        LlmResult result = await service.InvokeAsync(request);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("hello", result.Content);
        Assert.Equal("claude-sonnet-5.5", result.Model);
        Assert.Equal(10, result.PromptTokens);
        Assert.Equal(5, result.CompletionTokens);
        Assert.Equal(15, result.TokensUsed);
        Assert.Null(result.CostUsd);
        JObject usage = Assert.IsType<JObject>(result.NativeResponse);
        Assert.Equal(1_000_000_000L, usage.Value<long>("totalNanoAiu"));
        Assert.Equal(1, service.Meter.Calls);
        Assert.Equal(1m, service.Meter.AiCredits);
        Assert.Equal(1m, service.Meter.LastAiCredits);
        Assert.Equal("claude-sonnet-5.5", service.Meter.LastModel);

        List<LlmStreamChunk> chunks = [];
        await foreach (LlmStreamChunk chunk in service.InvokeStreamingAsync(request))
        {
            chunks.Add(chunk);
        }

        LlmStreamChunk only = Assert.Single(chunks);
        Assert.True(only.IsComplete);
        Assert.Equal("hello", only.Delta);
    }

    [Fact]
    public async Task The_service_is_registered_once_at_the_head_and_describes_its_options()
    {
        ServiceCollection services = new();
        services.AddSingleton("placeholder");
        services.AddCopilotCliLlmService().AddCopilotCliLlmService();

        Assert.Single(services, d => d.ServiceType == typeof(CopilotCliLlmService));
        Assert.Equal(typeof(ILlmService), services[0].ServiceType);

        CopilotCliLlmService service = new(NullLogger<CopilotCliLlmService>.Instance);
        Assert.Equal("copilot-cli", service.Name);
        LlmProviderDescription description = service.Describe();
        string schemaJson = description.Schema.ToJson();
        foreach (string option in new[] { "MaxAiCredits", "PassEnv", "Env", "TempDirectory", "Transport", "BaseUrl", "RequestTimeoutSeconds" })
        {
            Assert.Contains(option, schemaJson, StringComparison.Ordinal);
        }

        await Task.CompletedTask;
    }

    private static T? FindInChain<T>(Exception? exception) where T : Exception
    {
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            if (current is T match)
            {
                return match;
            }
        }

        return null;
    }
}
