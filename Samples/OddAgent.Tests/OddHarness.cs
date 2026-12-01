using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.Steps;
using AITaskAgent.YAML.Execution;
using Newtonsoft.Json.Linq;

namespace OddAgent.Tests;

/// <summary>An <see cref="IExecStepPolicy"/> that records every command and confines the working directory to the temporary repository.</summary>
internal sealed class RecordingExecPolicy(string repoRoot) : IExecStepPolicy
{
    public List<ExecRequest> Requests { get; } = [];

    public Task<ExecStepPolicyDecision> EvaluateAsync(ExecRequest request, CancellationToken cancellationToken)
    {
        lock (Requests)
        {
            Requests.Add(request);
        }

        // The package only needs these two tools; anything else would be a bug in the workflow.
        return Task.FromResult(request.Executable is "dotnet" or "git"
            ? ExecStepPolicyDecision.AllowIn(repoRoot)
            : ExecStepPolicyDecision.Deny($"'{request.Executable}' is not a tool of this package"));
    }
}

/// <summary>One call the real <c>ExecStep</c> made to the fake <c>dotnet</c>/<c>git</c> (read from the fake's calls.log).</summary>
internal sealed record FakeToolCall(string Tool, string Args, string Cwd, int Rule, int Call);

/// <summary>
/// Runs <c>Samples/OddAgent/workflow/workflow.yaml</c> in process with the real engine: the YAML factory and step registry of the framework,
/// the real <c>ScriptStep</c> worker (with <c>host.file</c> granted over the temporary repository, as <c>manifest.json</c> requests),
/// the real <c>ExecStep</c> (it starts a fake <c>dotnet</c>/<c>git</c> found first in <c>PATH</c>) and a scripted model. The package's own
/// <c>config.json</c>, schemas and prompts are used as they are.
/// </summary>
/// <remarks>
/// PATH is process-wide, so the tests that use this class must not run in parallel (one xunit collection).
/// The engine itself is <see cref="OddRuntime"/> (library); this class adds the fake tools on PATH, the scripted model and the scenario state.
/// </remarks>
internal sealed class OddHarness : IDisposable
{
    private readonly string _oldPath;

    public OddHarness(OddScenario scenario, Action<OddSettings>? configureSettings = null, string? packageDirectory = null)
    {
        Scenario = scenario;
        Root = Path.Combine(Path.GetTempPath(), "odd-harness-" + Guid.NewGuid().ToString("N")[..10]);
        RepoRoot = Path.Combine(Root, "repo");
        DocsRoot = Path.Combine(RepoRoot, "docs");
        BinDir = Path.Combine(Root, "bin");
        Directory.CreateDirectory(DocsRoot);
        Directory.CreateDirectory(BinDir);

        InstallFakeTools();
        File.WriteAllText(Path.Combine(BinDir, "script.json"), scenario.FakeToolScript().ToString());

        _oldPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        Environment.SetEnvironmentVariable("PATH", BinDir + Path.PathSeparator + _oldPath);

        Llm = new ScriptedOddLlm(scenario, DocsRoot);
        ExecPolicy = new RecordingExecPolicy(RepoRoot);

        // The reusable engine of the library; the harness only injects what it needs to observe: the scripted model, the recording policy
        // and the roles' model markers (the scripted model tells the roles apart by them), which the settings name explicitly.
        OddSettings settings = new() { ApiKey = "dummy", MaxCostUsd = scenario.MaxCostUsd };
        foreach (string role in OddRoles.All)
        {
            settings.Models[role] = OddRoles.Marker(role);
        }

        configureSettings?.Invoke(settings);
        Runtime = OddRuntime.Create(new OddRuntimeOptions
        {
            RepoRoot = RepoRoot,
            DocsRoot = DocsRoot,
            PackageDirectory = packageDirectory ?? PackageDirectory,
            Settings = settings,
            LlmService = Llm,
            ExecPolicy = ExecPolicy
        });
        Requested = Runtime.GrantedHostFunctions;
    }

    /// <summary>The engine under test: the library's <see cref="OddRuntime"/>.</summary>
    public OddRuntime Runtime { get; }

    public OddScenario Scenario { get; }

    public string Root { get; }

    public string RepoRoot { get; }

    public string DocsRoot { get; }

    public string BinDir { get; }

    public ScriptedOddLlm Llm { get; }

    public RecordingExecPolicy ExecPolicy { get; }

    /// <summary>The host functions <c>manifest.json</c> asks for (<c>requires.hostFunctions</c>).</summary>
    public IReadOnlyList<string> Requested { get; }

    public PipelineContext Context { get; private set; } = null!;

    public YamlPipeline Pipeline { get; private set; } = null!;

    /// <summary>The package folder copied next to the tests (<c>workflow/**</c> of OddAgent.csproj).</summary>
    public static string PackageDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "workflow");

    /// <summary>Loads the package's workflow with the real factory and builds the run's context.</summary>
    public async Task PrepareAsync()
    {
        await Task.CompletedTask;
        Pipeline = Runtime.Pipeline;
        Context = Runtime.NewContext(Scenario.AutoCommit);

        if (Scenario.Resume)
        {
            // A task of a previous turn: T1 done, the rest open. The document is the state; the conversation is gone.
            JObject plan = Scenario.PlanJson();
            plan["size"] = "large";
            plan["riskItems"] = new JArray(3);
            plan["tasks"] = Scenario.TaskList(Math.Max(3, Scenario.Tasks));
            plan["specs"] = Scenario.SpecList(Math.Max(3, Scenario.Tasks));
            string text = Scenario.DocText(plan, "petición anterior", withLog: true, Scenario.CrLfDoc ? "\r\n" : "\n")
                .Replace("- [ ] T1", "- [x] T1", StringComparison.Ordinal);
            string path = Path.Combine(DocsRoot, "tasks", Scenario.DocName + ".md");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            Context.Metadata[OddContextKeys.TaskDoc] = new JValue(path);
        }
    }

    /// <summary>
    /// The context of the next turn of the same conversation, the way a host (and the Designer's <c>SessionMemory</c>) does it: a NEW context,
    /// because <c>PipelineContext.StepResults</c> caches every finished step and a second run on the same context would replay the first;
    /// it carries the JSON keys the workflow stored with <c>context.set</c> (plan, done, awaitingPermission, userMessage...) and drops the
    /// framework's own (<c>__*</c>, <c>TokensUsed</c>, <c>CostUsd</c>), nulls and live objects. The turn state is fresh.
    /// </summary>
    public PipelineContext NextTurn()
    {
        PipelineContext previous = Context;
        PipelineContext next = Runtime.NewContext(Scenario.AutoCommit);
        foreach (KeyValuePair<string, object?> entry in previous.Metadata)
        {
            if (entry.Key.StartsWith("__", StringComparison.Ordinal) || entry.Key is "TokensUsed" or "CostUsd"
                || entry.Value is not JToken { Type: not JTokenType.Null } token)
            {
                continue;
            }

            next.Metadata[entry.Key] = token;
        }

        Context = next;
        return next;
    }

    /// <summary>A pipeline from YAML text with the harness engine (for the one-script checks).</summary>
    public YamlPipeline Create(string yaml) => Runtime.CreatePipeline(yaml);

    /// <summary>A fresh run context of the harness engine.</summary>
    public PipelineContext NewContext() => Runtime.NewContext();

    /// <summary>Runs a turn with the user's message (a resume of a suspended run passes the answer instead).</summary>
    public Task<IStepResult> RunAsync(JToken? input = null)
        => Runtime.RunAsync(input ?? new JObject { ["message"] = Scenario.Message }, Context);

    /// <summary>Everything the real <c>ExecStep</c> asked the fake <c>dotnet</c>/<c>git</c>, in order.</summary>
    public IReadOnlyList<FakeToolCall> FakeCalls()
    {
        string log = Path.Combine(BinDir, "calls.log");
        if (!File.Exists(log))
        {
            return [];
        }

        return [.. File.ReadAllLines(log).Where(l => l.Length > 0).Select(l =>
        {
            JObject o = JObject.Parse(l);
            return new FakeToolCall((string)o["tool"]!, (string)o["args"]!, (string)o["cwd"]!, (int)o["rule"]!, (int)o["call"]!);
        })];
    }

    /// <summary>
    /// A key of the context. A task that ended complete is cleared by <c>finish</c> (taskDoc, plan, done, evidence...) and leaves a snapshot in <c>lastTask</c>
    /// until the next turn begins: when the key is gone, this reads it from there, so the assertions about a finished task keep reading what it did.
    /// </summary>
    public JToken? Meta(string key)
    {
        if (Context.Metadata.TryGetValue(key, out object? value) && value != null && value is not JToken { Type: JTokenType.Null })
        {
            return value as JToken ?? JToken.FromObject(value);
        }

        return Context.Metadata.TryGetValue("lastTask", out object? last) && last is JObject snapshot && snapshot[key] is { Type: not JTokenType.Null } fromSnapshot ? fromSnapshot : null;
    }

    private void InstallFakeTools()
    {
        string source = AppContext.BaseDirectory;
        string[] files = ["OddAgent.FakeTool.exe", "OddAgent.FakeTool.dll", "OddAgent.FakeTool.runtimeconfig.json"];
        foreach (string file in files)
        {
            Assert.True(File.Exists(Path.Combine(source, file)), $"The fake tool file {file} did not travel to the test output (ProjectReference to OddAgent.FakeTool).");
        }

        foreach (string file in files.Skip(1).Append("OddAgent.FakeTool.deps.json"))
        {
            if (File.Exists(Path.Combine(source, file)))
            {
                File.Copy(Path.Combine(source, file), Path.Combine(BinDir, file));
            }
        }

        File.Copy(Path.Combine(source, files[0]), Path.Combine(BinDir, "dotnet.exe"));
        File.Copy(Path.Combine(source, files[0]), Path.Combine(BinDir, "git.exe"));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("PATH", _oldPath);
        Runtime.Dispose();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A worker or the fake still holding a file: the temp folder is left for the OS.
        }
    }
}
