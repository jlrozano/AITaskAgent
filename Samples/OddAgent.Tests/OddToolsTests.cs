using AITaskAgent.Core.Models;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.LLM.Tools.Implementation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using System.Text.Json;

namespace OddAgent.Tests;

/// <summary>A temporary folder with a repository and a documents root, removed on dispose.</summary>
internal sealed class ToolSandbox : IDisposable
{
    public ToolSandbox()
    {
        Root = Path.Combine(Path.GetTempPath(), "odd-tools-" + Guid.NewGuid().ToString("N")[..10]);
        Repo = Path.Combine(Root, "repo");
        Docs = Path.Combine(Root, "docs");
        Directory.CreateDirectory(Repo);
        Directory.CreateDirectory(Docs);
    }

    public string Root { get; }

    public string Repo { get; }

    public string Docs { get; }

    public string MemoryRoot => Path.Combine(Docs, "odd");

    public PipelineContext Context(AllowListStore? store = null, OddToolOptions? options = null)
    {
        PipelineContext c = new();
        c.Metadata[OddContextKeys.RepoRoot] = new JValue(Repo);
        c.Metadata[OddContextKeys.DocsRoot] = new JValue(Docs);
        c.Metadata[OddContextKeys.AllowList] = store ?? new AllowListStore();
        c.Metadata[OddContextKeys.ToolOptions] = options ?? new OddToolOptions();
        c.Metadata[OddContextKeys.TurnState] = new OddTurnState();
        return c;
    }

    public static Task<string> Call(ITool tool, PipelineContext context, object args)
        => tool.ExecuteAsync(JsonSerializer.Serialize(args), context, "test", NullLogger.Instance);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Leave it to the OS.
        }
    }
}

/// <summary>The allow list store, the names it accepts and its link with the policy of <c>ExecStep</c>.</summary>
public sealed class AllowListStoreTests
{
    private static ExecRequest Request(string exe) => new("s", exe, [], null, [], false, false);

    [Fact]
    public void Default_list_is_dotnet_and_git_compared_without_case_and_without_duplicates()
    {
        AllowListStore store = new();

        Assert.Equal(["dotnet", "git"], store.Names);
        Assert.True(store.Contains("DOTNET"));
        Assert.False(store.Allow("Git"));
        Assert.True(store.Allow("cargo"));
        Assert.False(store.Allow("CARGO"));
        Assert.Equal(3, store.Names.Count);
    }

    [Fact]
    public void Granted_names_persist_and_reload_and_the_file_is_written_atomically()
    {
        using ToolSandbox sb = new();
        string file = Path.Combine(sb.Root, "sub", "allow.json");

        AllowListStore first = new(file);
        Assert.False(File.Exists(file));
        Assert.True(first.Allow("cargo"));

        AllowListStore second = new(file, initialNames: ["ignored"]);
        Assert.Equal(["cargo", "dotnet", "git"], second.Names);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp-*"));

        Assert.True(second.Remove("cargo"));
        Assert.Equal(["dotnet", "git"], new AllowListStore(file).Names);
    }

    [Theory]
    [InlineData("powershell")]
    [InlineData("pwsh.exe")]
    [InlineData("CMD")]
    [InlineData("cmd.exe")]
    [InlineData("bash")]
    [InlineData("sh")]
    [InlineData("wsl")]
    public void Shell_interpreters_can_never_be_allowed(string name)
    {
        ArgumentException e = Assert.Throws<ArgumentException>(() => new AllowListStore().Allow(name));
        Assert.Contains("shell interpreter", e.Message);
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("..\\x")]
    [InlineData("C:\\Windows\\x.exe")]
    [InlineData("dot net")]
    [InlineData("dotnet;ls")]
    [InlineData("dotnet&&x")]
    [InlineData("-rf")]
    [InlineData("")]
    [InlineData("..")]
    public void Names_with_paths_spaces_or_shell_characters_are_refused(string name)
        => Assert.Throws<ArgumentException>(() => new AllowListStore().Allow(name));

    [Fact]
    public void A_corrupt_file_is_an_error_and_is_not_overwritten()
    {
        using ToolSandbox sb = new();
        string file = Path.Combine(sb.Root, "allow.json");
        File.WriteAllText(file, "{ not json");

        Assert.Throws<InvalidDataException>(() => new AllowListStore(file));
        Assert.Equal("{ not json", File.ReadAllText(file));
    }

    [Fact]
    public async Task A_name_granted_live_is_valid_for_the_exec_policy_and_a_shell_in_the_file_is_still_denied()
    {
        using ToolSandbox sb = new();
        AllowListStore store = new();
        AllowListExecPolicy policy = new(sb.Repo, store);

        Assert.False((await policy.EvaluateAsync(Request("cargo"), default)).Allowed);
        new OddPermissions(store).Grant("cargo");
        ExecStepPolicyDecision granted = await policy.EvaluateAsync(Request("CARGO"), default);
        Assert.True(granted.Allowed);
        Assert.Equal(sb.Repo, granted.WorkingDirectory);

        // A hand-edited file that lists a shell: loaded, but the policy denies it regardless.
        string file = Path.Combine(sb.Root, "edited.json");
        File.WriteAllText(file, """{ "names": ["dotnet", "powershell", "cmd"] }""");
        AllowListExecPolicy edited = new(sb.Repo, new AllowListStore(file));
        Assert.True((await edited.EvaluateAsync(Request("dotnet"), default)).Allowed);
        Assert.False((await edited.EvaluateAsync(Request("powershell"), default)).Allowed);
        Assert.False((await edited.EvaluateAsync(Request("cmd.exe"), default)).Allowed);
        Assert.False((await edited.EvaluateAsync(Request("C:\\x\\dotnet"), default)).Allowed);
    }

    [Fact]
    public void The_policy_keeps_its_previous_surface()
    {
        AllowListExecPolicy policy = new("repo", ["git"]);
        Assert.Equal(["git"], policy.Names);
        policy.Allow("dotnet");
        Assert.Equal(["dotnet", "git"], policy.Names);
        Assert.Throws<ArgumentException>(() => policy.Allow("a\\b"));
        Assert.Equal(["dotnet", "git"], AllowListExecPolicy.DefaultNames);
    }
}

/// <summary><c>run_command</c> with real, harmless executables (<c>dotnet</c>). Same collection as the tests that change PATH.</summary>
[Collection("OddFakePath")]
public sealed class RunCommandToolTests
{
    private readonly RunCommandTool _tool = new();

    [Fact]
    public async Task Runs_an_allowed_command_without_a_shell_and_reports_exit_code_stdout_and_stderr()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();

        string result = await ToolSandbox.Call(_tool, ctx, new { command = "dotnet", args = new[] { "--version" } });

        Assert.StartsWith("exitCode: 0", result);
        Assert.Contains("--- stdout ---", result);
        Assert.Contains("--- stderr ---", result);
        Assert.Matches(@"\d+\.\d+\.\d+", result);
        Assert.Null(OddPermissions.GetRequest(ctx));
    }

    [Fact]
    public async Task A_failing_command_returns_its_nonzero_exit_code()
    {
        using ToolSandbox sb = new();

        string result = await ToolSandbox.Call(_tool, sb.Context(), new { command = "dotnet", args = new[] { "this-is-not-a-command-zz" } });

        Assert.DoesNotContain("exitCode: 0", result);
        Assert.StartsWith("exitCode: ", result);
    }

    [Fact]
    public async Task Shell_operators_in_args_are_plain_arguments_not_shell_syntax()
    {
        using ToolSandbox sb = new();

        string result = await ToolSandbox.Call(_tool, sb.Context(), new { command = "dotnet", args = new[] { "--version", "&&", "echo", "INJECTED-MARKER", "|", "more" } });

        // dotnet receives them as arguments (it does not run an echo): the marker can only appear as dotnet's own echo of an unknown argument.
        Assert.StartsWith("exitCode: ", result);
        Assert.DoesNotContain("exitCode: 0\n--- stdout ---\nINJECTED-MARKER", result.Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task The_working_directory_is_the_repo_root()
    {
        using ToolSandbox sb = new();
        File.WriteAllText(Path.Combine(sb.Repo, "p.csproj"), "<Project><Target Name=\"Build\" /></Project>");

        string result = await ToolSandbox.Call(_tool, sb.Context(), new { command = "dotnet", args = new[] { "msbuild", "-nologo", "-getProperty:MSBuildStartupDirectory" } });

        Assert.StartsWith("exitCode: 0", result);
        Assert.Contains(Path.GetFullPath(sb.Repo).TrimEnd('\\', '/'), result.Replace("/", "\\"), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("C:\\Windows\\System32\\whoami.exe")]
    [InlineData("../dotnet")]
    [InlineData("./dotnet")]
    [InlineData("dot net")]
    [InlineData("dotnet --version")]
    [InlineData("")]
    public async Task A_command_with_a_path_or_spaces_is_refused_before_anything_else(string command)
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();

        string result = await ToolSandbox.Call(_tool, ctx, new { command, args = Array.Empty<string>() });

        Assert.StartsWith("Error: command no válido", result);
        Assert.Null(OddPermissions.GetRequest(ctx));
    }

    [Fact]
    public async Task Names_compare_without_case()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using ToolSandbox sb = new();
        string result = await ToolSandbox.Call(_tool, sb.Context(), new { command = "DotNet", args = new[] { "--version" } });
        Assert.StartsWith("exitCode: 0", result);
    }

    [Fact]
    public async Task A_shell_is_refused_even_if_the_list_holds_it_and_nothing_runs()
    {
        using ToolSandbox sb = new();
        string file = Path.Combine(sb.Root, "edited.json");
        File.WriteAllText(file, """{ "names": ["cmd", "powershell", "dotnet"] }""");
        PipelineContext ctx = sb.Context(new AllowListStore(file));

        foreach (string shell in new[] { "cmd", "CMD.exe", "powershell", "pwsh", "bash", "wsl" })
        {
            string result = await ToolSandbox.Call(_tool, ctx, new { command = shell, args = new[] { "/c", "echo hi" } });
            Assert.Contains("shell interpreter", result);
        }

        Assert.Null(OddPermissions.GetRequest(ctx));
    }

    [Fact]
    public async Task Outside_the_list_nothing_runs_and_the_turn_ends_with_a_structured_permission_request()
    {
        using ToolSandbox sb = new();
        AllowListStore store = new();
        PipelineContext ctx = sb.Context(store);
        string marker = Path.Combine(sb.Repo, "ran.txt");

        string result = await ToolSandbox.Call(_tool, ctx, new { command = "odd-not-allowed-tool", args = new[] { "a", "b c" }, reason = "necesito compilar" });

        Assert.StartsWith(RunCommandTool.PermissionStopPrefix, result);
        PermissionRequest? request = OddPermissions.GetRequest(ctx);
        Assert.NotNull(request);
        Assert.Equal("odd-not-allowed-tool", request.Command);
        Assert.Equal(["a", "b c"], request.Args);
        Assert.Equal("necesito compilar", request.Reason);
        Assert.False(File.Exists(marker));
        // The model cannot grant itself anything: the tool never touches the store.
        Assert.False(store.Contains("odd-not-allowed-tool"));
        Assert.Equal(["dotnet", "git"], store.Names);

        // A turn ends with its first request.
        string second = await ToolSandbox.Call(_tool, ctx, new { command = "other-tool" });
        Assert.StartsWith("Error: ya pediste un permiso", second);
        Assert.Equal("odd-not-allowed-tool", OddPermissions.GetRequest(ctx)!.Command);
    }

    [Fact]
    public async Task Through_the_loop_stop_wrapper_the_request_ends_the_tool_loop()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();
        ITool wrapped = PermissionLoopStop.Wrap(_tool);

        ToolLoopStopRequestedException stop = await Assert.ThrowsAsync<ToolLoopStopRequestedException>(
            () => ToolSandbox.Call(wrapped, ctx, new { command = "odd-not-allowed-tool" }));

        Assert.StartsWith(RunCommandTool.PermissionStopPrefix, stop.Message);
        Assert.NotNull(OddPermissions.GetRequest(ctx));
        Assert.Same(wrapped, PermissionLoopStop.Wrap(wrapped));

        // An allowed command passes through the wrapper untouched.
        string ok = await ToolSandbox.Call(wrapped, sb.Context(), new { command = "dotnet", args = new[] { "--version" } });
        Assert.StartsWith("exitCode: 0", ok);
    }

    [Fact]
    public async Task Grant_adds_to_the_store_and_the_retried_command_runs_while_deny_blocks_insisting()
    {
        using ToolSandbox sb = new();
        AllowListStore store = new(null, ["git"]);
        OddPermissions permissions = new(store);
        PipelineContext ctx = sb.Context(store);

        string asked = await ToolSandbox.Call(_tool, ctx, new { command = "dotnet", args = new[] { "--version" } });
        Assert.StartsWith(RunCommandTool.PermissionStopPrefix, asked);

        // Host: the user says no.
        OddPermissions.Deny(ctx, "dotnet");
        OddPermissions.BeginTurn(ctx);
        OddPermissions.Deny(ctx, "DotNet");
        Assert.Null(OddPermissions.GetRequest(ctx));
        string insisted = await ToolSandbox.Call(_tool, ctx, new { command = "dotnet", args = new[] { "--version" } });
        Assert.Contains("ya denegó", insisted);
        Assert.Null(OddPermissions.GetRequest(ctx));
        Assert.Contains("dotnet", OddPermissions.DeniedMessage("dotnet"));

        // Next turn, the user grants it.
        OddPermissions.BeginTurn(ctx);
        Assert.Empty(OddPermissions.GetDenied(ctx));
        Assert.True(permissions.Grant("dotnet"));
        Assert.Contains("dotnet", OddPermissions.GrantedMessage("dotnet"));
        string ran = await ToolSandbox.Call(_tool, ctx, new { command = "dotnet", args = new[] { "--version" } });
        Assert.StartsWith("exitCode: 0", ran);
        Assert.Throws<ArgumentException>(() => permissions.Grant("powershell"));
    }

    [Fact]
    public async Task Timeout_kills_the_process_and_says_so()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context(options: new OddToolOptions { CommandTimeout = TimeSpan.FromMilliseconds(30) });

        string result = await ToolSandbox.Call(_tool, ctx, new { command = "dotnet", args = new[] { "--info" } });

        Assert.Contains("timedOut: true", result);
    }

    [Fact]
    public async Task Output_is_truncated_with_a_mark()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context(options: new OddToolOptions { MaxOutputChars = 200 });

        string result = await ToolSandbox.Call(_tool, ctx, new { command = "dotnet", args = new[] { "--info" } });

        Assert.Contains("salida truncada", result);
        Assert.True(result.Length < 1500, $"result was {result.Length} chars");
    }

    [Fact]
    public async Task Bad_arguments_are_answered_as_errors()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();

        Assert.StartsWith("Error: 'args' debe ser una lista", await ToolSandbox.Call(_tool, ctx, new { command = "dotnet", args = "--version" }));
        Assert.StartsWith("Error: cada elemento", await ToolSandbox.Call(_tool, ctx, new { command = "dotnet", args = new object[] { 1 } }));
        Assert.StartsWith("Error: demasiados", await ToolSandbox.Call(_tool, sb.Context(options: new OddToolOptions { MaxArgs = 2 }), new { command = "dotnet", args = new[] { "a", "b", "c" } }));
        Assert.StartsWith("Error: run_command no está configurado", await ToolSandbox.Call(_tool, new PipelineContext(), new { command = "dotnet" }));
    }
}

/// <summary>Registration and the runtime wiring (allow list shared, tools in the engine, context prepared).</summary>
public sealed class OddToolRegistrationTests
{
    [Fact]
    public void Registers_the_five_tools_with_their_exact_names_and_the_right_flags()
    {
        AvailableTools tools = new();
        OddToolRegistration.Register(tools);

        Assert.Equal(["run_command", "memory_save", "memory_search", "memory_context", "memory_session_summary"], OddToolRegistration.ToolNames);
        foreach (string name in OddToolRegistration.ToolNames)
        {
            ITool tool = tools.GetTool(name)!;
            Assert.NotNull(tool);
            using JsonDocument schema = JsonDocument.Parse(tool.GetDefinition().ParametersJsonSchema);
            Assert.Equal("object", schema.RootElement.GetProperty("type").GetString());
        }

        Assert.True(tools.GetTool("memory_search")!.IsReadOnly);
        Assert.True(tools.GetTool("memory_context")!.IsReadOnly);
        Assert.False(tools.GetTool("memory_save")!.IsReadOnly);
        Assert.False(tools.GetTool("run_command")!.IsReadOnly);
        Assert.IsType<PermissionLoopStop>(tools.GetTool("run_command"));
    }

    [Fact]
    public async Task The_runtime_shares_one_allow_list_between_the_exec_policy_and_the_tools_and_prepares_each_context()
    {
        using ToolSandbox sb = new();
        OddScenario scenario = new();
        ScriptedOddLlm llm = new(scenario, sb.Docs);
        OddSettings settings = new() { ApiKey = "dummy" };
        foreach (string role in OddRoles.All)
        {
            settings.Models[role] = OddRoles.Marker(role);
        }

        string file = Path.Combine(sb.Root, "allow.json");
        using OddRuntime rt = OddRuntime.Create(new OddRuntimeOptions
        {
            RepoRoot = sb.Repo,
            DocsRoot = sb.Docs,
            PackageDirectory = OddHarness.PackageDirectory,
            Settings = settings,
            LlmService = llm,
            AllowListStore = new AllowListStore(file),
            Tools = new OddToolOptions { MaxMemoryWritesPerTurn = 3 }
        });

        IExecStepPolicy policy = rt.Services.GetRequiredService<IExecStepPolicy>();
        AllowListExecPolicy typed = Assert.IsType<AllowListExecPolicy>(policy);
        Assert.Same(rt.AllowList, typed.Store);
        Assert.Equal(file, rt.AllowList.Path);

        PipelineContext ctx = rt.NewContext();
        Assert.Same(rt.AllowList, ctx.Metadata[OddContextKeys.AllowList]);
        Assert.Equal(3, ((OddToolOptions)ctx.Metadata[OddContextKeys.ToolOptions]!).MaxMemoryWritesPerTurn);
        Assert.Null(OddPermissions.GetRequest(ctx));

        // The tool asks; the host grants through the runtime; the exec policy follows, and the file persists it.
        string asked = await ToolSandbox.Call(new RunCommandTool(), ctx, new { command = "odd-fake-name" });
        Assert.StartsWith(RunCommandTool.PermissionStopPrefix, asked);
        Assert.False((await policy.EvaluateAsync(new ExecRequest("s", "odd-fake-name", [], null, [], false, false), default)).Allowed);
        rt.Permissions.Grant("odd-fake-name");
        Assert.True((await policy.EvaluateAsync(new ExecRequest("s", "ODD-FAKE-NAME", [], null, [], false, false), default)).Allowed);
        Assert.Contains("odd-fake-name", new AllowListStore(file).Names);
    }
}
