namespace OddAgent.Cli;

/// <summary>Entry point of the console. The logic lives in <see cref="RunAsync"/> so tests can drive it with their own input, output and engine.</summary>
public static class OddCliProgram
{
    /// <summary>Process entry point.</summary>
    public static async Task<int> Main(string[] args)
    {
        using CancellationTokenSource cancel = new();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };

        bool color = !Console.IsOutputRedirected
            && Environment.GetEnvironmentVariable("NO_COLOR") is null
            && (Environment.GetEnvironmentVariable("WT_SESSION") is not null || Environment.GetEnvironmentVariable("TERM") is not null);
        return await RunAsync(args, Console.In, Console.Out, Console.Error, interactive: !Console.IsInputRedirected, color, harden: true, configure: null, cancel.Token);
    }

    /// <summary>
    /// Parses the command line and, only when it is complete and valid, builds the services and runs the conversation.
    /// <c>--help</c>, an unknown or missing argument print the help and return 2 before anything else happens: no host is built, no file is read, no model is called.
    /// </summary>
    /// <returns>0 normal end, 1 configuration error, 2 incorrect usage.</returns>
    public static async Task<int> RunAsync(
        IReadOnlyList<string> args, TextReader input, TextWriter output, TextWriter error, bool interactive, bool color, bool harden,
        Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? configure, CancellationToken cancellationToken)
    {
        CliParseResult parsed = CliArgs.Parse(args);
        if (!parsed.CanRun)
        {
            if (parsed.Error is not null)
            {
                await error.WriteLineAsync(parsed.Error);
                await error.WriteLineAsync();
            }

            await error.WriteLineAsync(CliArgs.Usage);
            return CliArgs.UsageExitCode;
        }

        CliOptions options = parsed.Options!;
        CliServices services;
        try
        {
            services = OddCliHost.Build(options, configure);
            if (harden)
            {
                OddCliHost.HardenProcess(services.Options);
            }
        }
        catch (Exception e) when (e is OddConfigurationException or InvalidOperationException or InvalidDataException)
        {
            await error.WriteLineAsync(e.Message);
            return 1;
        }

        using (services)
        {
            await output.WriteLineAsync($"Repositorio: {services.Options.RepoRoot}");
            await output.WriteLineAsync($"Documentos:  {services.Options.DocsRoot}");
            await output.WriteLineAsync($"Estado:      {options.State}");
            if (services.Runtime.Options.Settings.TurnTimeoutWarning(TimeSpan.FromMinutes(options.EffectiveTurnTimeoutMinutes)) is { } timeoutWarning)
            {
                await error.WriteLineAsync("Aviso: " + timeoutWarning);
            }

            ChatLoop loop = new(services.Turns, services.Store, new ChatIo(input, output, interactive, options.Quiet, options.Grants, color));
            return await loop.RunAsync(cancellationToken);
        }
    }
}
