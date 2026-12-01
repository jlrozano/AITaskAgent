using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OddAgent.Cli;
using OddAgent.Host;

namespace OddAgent.Sim;

/// <summary>Knobs for tests; the command line has no equivalent.</summary>
/// <param name="Timeout">Replaces <c>--timeout-min</c> (a test cannot wait a minute).</param>
/// <param name="PollInterval">How often the bridge looks for a response file.</param>
internal sealed record SimHooks(TimeSpan? Timeout = null, TimeSpan? PollInterval = null);

/// <summary>Entry point of the simulator. The logic lives in <see cref="RunAsync"/> so tests can drive it.</summary>
public static class SimProgram
{
    /// <summary>The key the engine is created with: it only has to exist; no model is ever called, and it is not an environment variable.</summary>
    private const string UnusedKey = "odd-sim-unused-key-no-model";

    /// <summary>Process entry point.</summary>
    public static async Task<int> Main(string[] args)
    {
        // The log of a background run is read by an agent: UTF-8, not the console's code page.
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        using CancellationTokenSource cancel = new();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };

        return await RunAsync(args, Console.Out, Console.Error, harden: true, hooks: null, cancel.Token);
    }

    /// <summary>
    /// Parses and validates the command line and, only when it is complete and valid, creates the bridge and runs the conversation.
    /// <c>--help</c>, an unknown or missing argument and a rejected path print the help or the reason and return 2 before any folder is created
    /// and before any engine exists.
    /// </summary>
    /// <returns>0 all turns ended, 1 configuration error, 2 incorrect usage, 3 a turn failed.</returns>
    internal static async Task<int> RunAsync(IReadOnlyList<string> args, TextWriter output, TextWriter error, bool harden, SimHooks? hooks, CancellationToken cancellationToken)
    {
        SimParseResult parsed = SimArgs.Parse(args);
        if (!parsed.CanRun)
        {
            if (parsed.Error is not null)
            {
                await error.WriteLineAsync(parsed.Error);
                await error.WriteLineAsync();
            }

            await error.WriteLineAsync(SimArgs.Usage);
            return SimArgs.UsageExitCode;
        }

        SimOptions options = parsed.Options!;
        if (SimArgs.Validate(options, out IReadOnlyList<string> answers) is { } problem)
        {
            await error.WriteLineAsync(problem);
            return SimArgs.UsageExitCode;
        }

        // From here on things are created. The first thing a waiting agent needs is a status file that says what is going on.
        BridgePaths paths = new(options.Bridge);
        paths.Create();
        TraceLog trace = new(paths.Trace);
        BridgeStatus status = new(paths);
        status.Running(0);
        TimeSpan timeout = hooks?.Timeout ?? TimeSpan.FromMinutes(options.TimeoutMinutes);
        FileBridgeLlmService bridge = new(paths, status, trace, timeout, hooks?.PollInterval);
        StepTraceMiddleware middleware = new(trace);
        trace.Add("start", ("repo", options.Repo), ("docs", options.Docs), ("state", options.State), ("timeoutMinutes", timeout.TotalMinutes), ("grants", new Newtonsoft.Json.Linq.JArray(options.Grants)));

        CliServices services;
        try
        {
            // The host only checks that the settings file exists; the engine below is replaced and never reads it.
            Directory.CreateDirectory(options.State);
            string settingsFile = Path.Combine(options.State, "odd.settings.json");
            if (!File.Exists(settingsFile))
            {
                File.WriteAllText(settingsFile, "{}");
            }

            services = OddCliHost.Build(
                new CliOptions(options.Repo, options.Docs, settingsFile, options.State, MaxCostUsd: null, Quiet: true, options.Grants),
                collection => Configure(collection, bridge, middleware));
            if (harden)
            {
                OddCliHost.HardenProcess(services.Options);
            }
        }
        catch (Exception e) when (e is OddConfigurationException or InvalidOperationException or InvalidDataException)
        {
            status.Finish(failed: true, new Newtonsoft.Json.Linq.JObject(), e.Message);
            trace.Add("configuration-error", ("message", e.Message));
            middleware.Deactivate();
            await error.WriteLineAsync(e.Message);
            return 1;
        }

        try
        {
            using (services)
            {
                await output.WriteLineAsync($"Repositorio: {services.Options.RepoRoot}");
                await output.WriteLineAsync($"Documentos:  {services.Options.DocsRoot}");
                await output.WriteLineAsync($"Estado:      {options.State}");
                await output.WriteLineAsync($"Puente:      {paths.Root}");
                SimSession session = new(services, options, answers, bridge, status, trace, paths, output);
                return await session.RunAsync(cancellationToken);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Never leave the agent polling a status that will not change.
            status.Finish(failed: true, new Newtonsoft.Json.Linq.JObject(), "Error interno del simulador: " + e.GetType().Name + ": " + e.Message);
            trace.Add("internal-error", ("message", e.ToString()));
            await error.WriteLineAsync(e.ToString());
            return 1;
        }
        finally
        {
            middleware.Deactivate();
        }
    }

    private static void Configure(IServiceCollection services, FileBridgeLlmService bridge, StepTraceMiddleware middleware)
    {
        // A step of an ODD conversation can take far longer than the console's 15 minutes when a person answers every model call.
        services.PostConfigure<OddHostOptions>(o => o.TurnTimeoutMinutes = 3 * 24 * 60);

        // The one engine of the host, replaced by one whose model is the bridge. Models are the package's markers: they tell the roles apart in the requests.
        services.RemoveAll<OddRuntime>();
        services.AddSingleton(sp =>
        {
            ResolvedHostOptions resolved = sp.GetRequiredService<ResolvedHostOptions>();
            AllowListStore allowList;
            try
            {
                allowList = new AllowListStore(resolved.AllowListFile);
            }
            catch (InvalidDataException e)
            {
                throw new OddConfigurationException(e.Message);
            }

            // Every model call waits for a person (the agent) to answer: no engine limit on steps or on the run; the turn limit above is the only one.
            OddSettings settings = new() { ApiKey = UnusedKey, MaxCostUsd = 0, StepTimeoutMinutes = 0, PipelineTimeoutMinutes = 0 };
            foreach (string role in OddRoles.All)
            {
                settings.Models[role] = OddRoles.Marker(role);
            }

            return OddRuntime.Create(new OddRuntimeOptions
            {
                RepoRoot = resolved.RepoRoot,
                DocsRoot = resolved.DocsRoot,
                Settings = settings,
                LlmService = bridge,
                AllowListStore = allowList,
                Middlewares = [middleware]
            });
        });
    }
}
