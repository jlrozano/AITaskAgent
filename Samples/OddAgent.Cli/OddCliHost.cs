using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OddAgent.Host;

namespace OddAgent.Cli;

/// <summary>
/// Builds the HTTP host's services in process, with no web server: the generic <see cref="IHost"/> is built (never started, so no Kestrel, no port, no
/// janitor) and <c>AddOddHost</c> registers the very same <see cref="TurnService"/>, <see cref="ConversationStore"/>, options and runtime the HTTP host uses.
/// The conversation logic (permissions, suspended runs, continuity, cost caps, persistence) is therefore not duplicated.
/// </summary>
public static class OddCliHost
{
    /// <summary>A turn that runs longer than this is cancelled and answers <c>failed</c>, unless <c>--turn-timeout</c> says otherwise.</summary>
    public const int DefaultTurnTimeoutMinutes = CliArgs.DefaultTurnTimeoutMinutes;

    /// <summary>The configuration the host's <c>OddHost</c> section gets from the command line.</summary>
    public static Dictionary<string, string?> Configuration(CliOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new Dictionary<string, string?>
        {
            ["OddHost:RepoRoot"] = options.Repo,
            ["OddHost:DocsRoot"] = options.Docs,
            ["OddHost:SettingsFile"] = options.SettingsFile,
            ["OddHost:AllowListFile"] = Path.Combine(options.State, "odd.allowlist.json"),
            ["OddHost:PersistenceDir"] = Path.Combine(options.State, "persist"),
            ["OddHost:TurnTimeoutMinutes"] = options.EffectiveTurnTimeoutMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
    }

    /// <summary>
    /// Creates the folders the host expects to exist (documents, state) and builds the services. Nothing is started and no model is called.
    /// </summary>
    /// <param name="options">The command line.</param>
    /// <param name="configure">Replaces registrations (tests inject a scripted engine here).</param>
    /// <exception cref="OddConfigurationException">The configuration is not valid (listed all at once), or the settings are (for example the key's variable is missing).</exception>
    public static CliServices Build(CliOptions options, Action<IServiceCollection>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Directory.Exists(options.Repo))
        {
            throw new OddConfigurationException($"--repo '{options.Repo}' is not an existing folder.");
        }

        Directory.CreateDirectory(options.Docs);
        Directory.CreateDirectory(options.State);

        HostApplicationBuilder builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = options.State
        });
        builder.Configuration.AddInMemoryCollection(Configuration(options));
        builder.Services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        builder.Services.AddOddHost(builder.Configuration);

        if (options.MaxCostUsd is { } maxCost)
        {
            // Same construction as HostSetup, with the cap of the command line over the one of the settings file.
            builder.Services.RemoveAll<OddRuntime>();
            builder.Services.AddSingleton(sp =>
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

                OddSettings settings = OddSettings.Load(resolved.SettingsFile);
                settings.MaxCostUsd = maxCost;
                return OddRuntime.Create(new OddRuntimeOptions
                {
                    RepoRoot = resolved.RepoRoot,
                    DocsRoot = resolved.DocsRoot,
                    Settings = settings,
                    AllowListStore = allowList
                });
            });
        }

        configure?.Invoke(builder.Services);

        IHost host = builder.Build();

        // Fail here, with a readable message, before anything is asked of the model: configuration, settings, engine, stored state.
        ResolvedHostOptions resolvedOptions = host.Services.GetRequiredService<ResolvedHostOptions>();
        host.Services.GetRequiredService<OddRuntime>();
        host.Services.GetRequiredService<ConversationStore>();
        return new CliServices(host, resolvedOptions);
    }

    /// <summary>
    /// What the host does for the web process (see <c>HostSetup.HardenProcess</c>): the current directory moves out of the repository and the process refuses
    /// to go on when a <c>dotnet.exe</c> or <c>git.exe</c> sits where Windows would find it before <c>PATH</c>.
    /// </summary>
    /// <exception cref="InvalidOperationException">An executable in the repository would shadow <c>dotnet</c> or <c>git</c>.</exception>
    public static void HardenProcess(ResolvedHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        string safe = ProcessHardening.MoveCurrentDirectoryOutside(options.RepoRoot, Path.GetDirectoryName(options.SettingsFile)!);
        ProcessHardening.Enforce(options.RepoRoot, AppContext.BaseDirectory, safe);
    }
}

/// <summary>The services of one console session. Disposing it disposes the runtime the host created.</summary>
public sealed class CliServices(IHost host, ResolvedHostOptions options) : IDisposable
{
    /// <summary>The resolved host options (absolute paths).</summary>
    public ResolvedHostOptions Options { get; } = options;

    /// <summary>The turn service of the HTTP host.</summary>
    public TurnService Turns => host.Services.GetRequiredService<TurnService>();

    /// <summary>The conversations.</summary>
    public ConversationStore Store => host.Services.GetRequiredService<ConversationStore>();

    /// <summary>The engine.</summary>
    public OddRuntime Runtime => host.Services.GetRequiredService<OddRuntime>();

    /// <inheritdoc/>
    public void Dispose() => host.Dispose();
}
