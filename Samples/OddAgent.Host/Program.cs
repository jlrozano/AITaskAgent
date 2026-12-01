using Microsoft.Extensions.Options;
using OddAgent;
using OddAgent.Host;

try
{
    WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

    // ODD_HOST_* variables override appsettings.json (ODD_HOST_RepoRoot -> OddHost:RepoRoot).
    builder.Configuration.AddInMemoryCollection(HostConfig.EnvironmentOverrides());
    builder.Services.AddOddHost(builder.Configuration);

    WebApplication app = builder.Build();

    // Fail at start-up, with a readable message, instead of at the first request: configuration, settings, engine, stored state.
    ResolvedHostOptions resolved = app.Services.GetRequiredService<ResolvedHostOptions>();
    OddRuntime runtime = app.Services.GetRequiredService<OddRuntime>();
    app.Services.GetRequiredService<ConversationStore>();

    // A turn limit longer than the engine's pipeline limit never acts (the engine cuts the turn first): say so at start-up.
    if (runtime.Options.Settings.TurnTimeoutWarning(resolved.TurnTimeout) is { } timeoutWarning)
    {
        app.Logger.LogWarning("{Warning}", timeoutWarning);
    }

    // The in-memory test host shares the process with the test runner: it must not change its working directory.
    if (!app.Environment.IsEnvironment("Testing"))
    {
        app.HardenProcess();
    }

    app.MapOddHost();
    app.Run();
    return 0;
}
catch (OddConfigurationException e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

/// <summary>Entry point; public so tests can start the host in memory (<c>WebApplicationFactory&lt;Program&gt;</c>).</summary>
public partial class Program;
