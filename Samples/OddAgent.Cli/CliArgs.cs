using System.Globalization;

namespace OddAgent.Cli;

/// <summary>What the command line asks for. Only built from a command line that parsed completely.</summary>
/// <param name="Repo">The repository the agent works on (absolute).</param>
/// <param name="Docs">The documents repository (absolute); never null after parsing (default: a sibling folder of the repository).</param>
/// <param name="Settings">The <c>odd.settings.json</c> (absolute); null when not given (then <c>&lt;state&gt;/odd.settings.json</c>).</param>
/// <param name="State">Folder of the persisted state and the allow list (absolute); must be outside the repository.</param>
/// <param name="MaxCostUsd">Overrides the cost cap of the settings; null keeps it.</param>
/// <param name="Quiet">Hide the progress lines.</param>
/// <param name="Grants">Command names granted automatically when stdin is not a terminal.</param>
/// <param name="TurnTimeoutMinutes">Per-turn limit in minutes (<see cref="CliArgs.DefaultTurnTimeoutMinutes"/> when not given); 0 means no limit.</param>
public sealed record CliOptions(
    string Repo, string Docs, string? Settings, string State, decimal? MaxCostUsd, bool Quiet, IReadOnlyList<string> Grants,
    int TurnTimeoutMinutes = CliArgs.DefaultTurnTimeoutMinutes)
{
    /// <summary>The settings file to load.</summary>
    public string SettingsFile => Settings ?? Path.Combine(State, "odd.settings.json");

    /// <summary>
    /// The limit the host gets: <see cref="TurnTimeoutMinutes"/>, or <see cref="CliArgs.MaxTurnTimeoutMinutes"/> (14 days, the largest the engine accepts) for 0,
    /// because the host requires a positive value. The engine's own <c>pipelineTimeoutMinutes</c> still applies.
    /// </summary>
    public int EffectiveTurnTimeoutMinutes => TurnTimeoutMinutes == 0 ? CliArgs.MaxTurnTimeoutMinutes : TurnTimeoutMinutes;
}

/// <summary>Outcome of <see cref="CliArgs.Parse"/>: either options to run with or the reason nothing must run.</summary>
/// <param name="Options">Set only when the command line is complete and valid.</param>
/// <param name="Error">Why the command line is not valid (null for a plain help request).</param>
/// <param name="Help">True when help was asked for.</param>
public sealed record CliParseResult(CliOptions? Options, string? Error, bool Help)
{
    /// <summary>True when the program may run; false means print the help and exit with code 2 without touching anything.</summary>
    public bool CanRun => Options is not null;
}

/// <summary>
/// Command line of the console. An argument it does not know, a missing value, a missing <c>--repo</c> or <c>--help</c> never run anything:
/// the caller prints <see cref="Usage"/> and exits with code 2 (a mistyped flag must never start a paid run).
/// </summary>
public static class CliArgs
{
    /// <summary>Exit code for a command line that must not run.</summary>
    public const int UsageExitCode = 2;

    /// <summary>Default per-turn limit of the console in minutes (a real change with tests and a regression takes tens of minutes).</summary>
    public const int DefaultTurnTimeoutMinutes = 60;

    /// <summary>Largest accepted <c>--turn-timeout</c> in minutes: 14 days, the same ceiling the engine's limits have.</summary>
    public const int MaxTurnTimeoutMinutes = 14 * 24 * 60;

    /// <summary>The help text.</summary>
    public const string Usage = """
        OddAgent.Cli: conversacion de consola con el agente ODD sobre un repositorio.

        Uso:
          OddAgent.Cli --repo <ruta> [opciones]

        Opciones:
          --repo <ruta>        Repositorio sobre el que trabaja el agente (obligatorio).
          --docs <ruta>        Repositorio de documentos (memoria en <docs>/odd). Por defecto <repo>.odd-docs, hermana del repositorio.
          --settings <fichero> odd.settings.json (proveedor, modelos por rol, tope de coste). Por defecto <state>/odd.settings.json.
          --state <carpeta>    Estado persistente y lista blanca de comandos. Por defecto <repo>.odd-state. Debe quedar fuera del repositorio.
          --max-cost <usd>     Sobrescribe el tope de coste por ejecucion del fichero de settings (decimal > 0).
          --turn-timeout <min> Limite de un turno en minutos (entero >= 0; por defecto 60; 0 = sin limite propio, lo acota pipelineTimeoutMinutes del settings).
          --grant <nombre>     Modo no interactivo (stdin redirigido): concede ese comando; repetible. Los interpretes (cmd, powershell, bash...) se rechazan.
          --quiet              Oculta las lineas de progreso (pasos, tools, respuestas del modelo).
          --help, -h           Muestra esta ayuda y sale con codigo 2 sin ejecutar nada.

        La clave del proveedor se lee de la variable de entorno que nombra el fichero de settings (por defecto ODD_LLM_API_KEY); nunca de un fichero.
        En la conversacion: /salir termina. Con stdin redirigido se lee un mensaje por linea; los permisos se deniegan salvo --grant.
        Codigos de salida: 0 normal, 1 error de configuracion, 2 uso incorrecto o --help.
        """;

    /// <summary>Parses the command line. Pure: reads no files, touches no environment, starts nothing.</summary>
    public static CliParseResult Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? repo = null;
        string? docs = null;
        string? settings = null;
        string? state = null;
        decimal? maxCost = null;
        int turnTimeout = DefaultTurnTimeoutMinutes;
        bool quiet = false;
        List<string> grants = [];

        for (int i = 0; i < args.Count; i++)
        {
            string raw = args[i];
            string name = raw;
            string? inline = null;
            if (raw.StartsWith("--", StringComparison.Ordinal) && raw.IndexOf('=', StringComparison.Ordinal) is var eq and > 0)
            {
                name = raw[..eq];
                inline = raw[(eq + 1)..];
            }

            switch (name)
            {
                case "--help" or "-h" or "-?" or "/?":
                    return new CliParseResult(null, null, Help: true);
                case "--quiet":
                    if (inline is not null)
                    {
                        return Fail("--quiet no admite valor.");
                    }

                    quiet = true;
                    break;
                case "--repo" or "--docs" or "--settings" or "--state" or "--max-cost" or "--grant" or "--turn-timeout":
                    string? value = inline ?? (i + 1 < args.Count ? args[++i] : null);
                    if (string.IsNullOrWhiteSpace(value) || (inline is null && value.StartsWith("--", StringComparison.Ordinal)))
                    {
                        return Fail($"Falta el valor de {name}.");
                    }

                    switch (name)
                    {
                        case "--repo":
                            repo = value;
                            break;
                        case "--docs":
                            docs = value;
                            break;
                        case "--settings":
                            settings = value;
                            break;
                        case "--state":
                            state = value;
                            break;
                        case "--grant":
                            if (CommandNames.Problem(value) is { } problem)
                            {
                                return Fail($"--grant '{value}' no es valido: {problem}.");
                            }

                            grants.Add(value.Trim());
                            break;
                        case "--turn-timeout":
                            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) || minutes > MaxTurnTimeoutMinutes)
                            {
                                return Fail($"--turn-timeout debe ser un entero de minutos entre 0 y {MaxTurnTimeoutMinutes} (0 = sin limite), no '{value}'.");
                            }

                            turnTimeout = minutes;
                            break;
                        default:
                            if (!decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal cost) || cost <= 0)
                            {
                                return Fail($"--max-cost debe ser un decimal mayor que 0 en USD (por ejemplo 3 o 2.5), no '{value}'.");
                            }

                            maxCost = cost;
                            break;
                    }

                    break;
                default:
                    return Fail($"Argumento desconocido: '{raw}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(repo))
        {
            return Fail("Falta --repo <ruta> (obligatorio).");
        }

        string repoFull = Path.GetFullPath(repo);
        string trimmed = repoFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return new CliParseResult(
            new CliOptions(
                repoFull,
                Path.GetFullPath(docs ?? trimmed + ".odd-docs"),
                settings is null ? null : Path.GetFullPath(settings),
                Path.GetFullPath(state ?? trimmed + ".odd-state"),
                maxCost,
                quiet,
                grants,
                turnTimeout),
            null,
            Help: false);
    }

    private static CliParseResult Fail(string error) => new(null, error, Help: false);
}
