using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OddAgent.Sim;

/// <summary>What the command line asks for. Only built from a command line that parsed completely.</summary>
/// <param name="Repo">The repository the agent works on (absolute).</param>
/// <param name="Bridge">Folder of the file bridge: requests, responses, turns, status.json, trace.jsonl (absolute).</param>
/// <param name="Docs">The documents repository (absolute).</param>
/// <param name="State">Folder of the persisted state and the allow list (absolute).</param>
/// <param name="Messages">One conversation turn per message, in order.</param>
/// <param name="Grants">Command names granted automatically when the agent asks for them; everything else is denied.</param>
/// <param name="TimeoutMinutes">How long a model call waits for its response file.</param>
/// <param name="AutoAnswerFile">JSON file with answers for the questions the agent asks when no message is left (absolute); null when not given.</param>
public sealed record SimOptions(
    string Repo, string Bridge, string Docs, string State, IReadOnlyList<string> Messages, IReadOnlyList<string> Grants, int TimeoutMinutes, string? AutoAnswerFile)
{
    /// <summary>Default wait for a response file, in minutes.</summary>
    public const int DefaultTimeoutMinutes = 45;
}

/// <summary>Outcome of <see cref="SimArgs.Parse"/>: either options to run with or the reason nothing must run.</summary>
/// <param name="Options">Set only when the command line is complete.</param>
/// <param name="Error">Why the command line is not valid (null for a plain help request).</param>
/// <param name="Help">True when help was asked for.</param>
public sealed record SimParseResult(SimOptions? Options, string? Error, bool Help)
{
    /// <summary>True when the command line parsed; it still has to pass <see cref="SimArgs.Validate"/>.</summary>
    public bool CanRun => Options is not null;
}

/// <summary>
/// Command line of the simulator. An argument it does not know, a missing value or <c>--help</c> never run anything: the caller prints
/// <see cref="Usage"/> and exits with code 2 before a single folder is created (a mistyped flag must never start a run).
/// </summary>
public static class SimArgs
{
    /// <summary>Exit code for a command line that must not run.</summary>
    public const int UsageExitCode = 2;

    /// <summary>The framework's own checkout: never the repository under analysis.</summary>
    public const string FrameworkRoot = @"C:\GeminiCli\AITask\AITaskAgent";

    /// <summary>The help text.</summary>
    public const string Usage = """
        OddAgent.Sim: el flujo ODD con el motor real y un agente que hace de modelo (sin API, sin claves, sin coste).

        Uso:
          OddAgent.Sim --repo <ruta> --bridge <carpeta> --docs <ruta> --state <ruta> --message "<texto>" [--message ...] [opciones]

        Obligatorios:
          --repo <ruta>        Repositorio sobre el que trabaja el agente. Nunca el del framework (AITaskAgent).
          --bridge <carpeta>   Carpeta del puente (requests/, responses/, turns/, status.json, trace.jsonl). Debe no existir o estar vacia.
          --docs <ruta>        Repositorio de documentos (memoria en <docs>/odd). Fuera del repositorio analizado.
          --state <ruta>       Estado persistente y lista blanca de comandos. Fuera del repositorio analizado.
          --message <texto>    Un turno de la conversacion; repetible: cada uno es el siguiente turno de la MISMA conversacion.

        Opciones:
          --grant <nombre>     Concede ese comando fuera de la lista blanca cuando el agente lo pide; repetible. Sin --grant se deniega. Los interpretes se rechazan.
          --timeout-min <N>    Minutos que una llamada al modelo espera su respuesta (por defecto 45). Al caducar el turno falla.
          --auto-answer <json> Fichero JSON (lista de textos o { "answers": [...] }): respuestas para cuando el agente pregunta (awaiting_user, suspended)
                               y ya no quedan --message. Se usan en orden.
          --help, -h           Muestra esta ayuda y sale con codigo 2 sin ejecutar nada.

        No se llama a ningun modelo real: cada llamada del flujo a un modelo se escribe en <bridge>/requests/req-NNNN.json (y .md) y se espera
        <bridge>/responses/res-NNNN.json. Protocolo completo: docs/odd-agent/SIMULACION.md.
        Codigos de salida: 0 todos los turnos terminaron, 1 error de configuracion, 2 uso incorrecto o --help, 3 un turno fallo (failed, cost_limit o tiempo).
        """;

    /// <summary>Parses the command line. Pure: reads no files, touches no environment, starts nothing.</summary>
    public static SimParseResult Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? repo = null;
        string? bridge = null;
        string? docs = null;
        string? state = null;
        string? auto = null;
        int timeout = SimOptions.DefaultTimeoutMinutes;
        List<string> messages = [];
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
                    return new SimParseResult(null, null, Help: true);
                case "--repo" or "--bridge" or "--docs" or "--state" or "--message" or "--grant" or "--timeout-min" or "--auto-answer":
                    string? value = inline ?? (i + 1 < args.Count ? args[++i] : null);
                    if (string.IsNullOrWhiteSpace(value) || (inline is null && name != "--message" && value.StartsWith("--", StringComparison.Ordinal)))
                    {
                        return Fail($"Falta el valor de {name}.");
                    }

                    switch (name)
                    {
                        case "--repo":
                            repo = value;
                            break;
                        case "--bridge":
                            bridge = value;
                            break;
                        case "--docs":
                            docs = value;
                            break;
                        case "--state":
                            state = value;
                            break;
                        case "--message":
                            messages.Add(value.Trim());
                            break;
                        case "--auto-answer":
                            auto = value;
                            break;
                        case "--grant":
                            if (CommandNames.Problem(value) is { } problem)
                            {
                                return Fail($"--grant '{value}' no es valido: {problem}.");
                            }

                            grants.Add(value.Trim());
                            break;
                        default:
                            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out timeout) || timeout < 1)
                            {
                                return Fail($"--timeout-min debe ser un entero mayor que 0, no '{value}'.");
                            }

                            break;
                    }

                    break;
                default:
                    return Fail($"Argumento desconocido: '{raw}'.");
            }
        }

        foreach ((string option, string? given) in new[] { ("--repo", repo), ("--bridge", bridge), ("--docs", docs), ("--state", state) })
        {
            if (string.IsNullOrWhiteSpace(given))
            {
                return Fail($"Falta {option} <ruta> (obligatorio).");
            }
        }

        if (messages.Count == 0)
        {
            return Fail("Falta al menos un --message \"<texto>\" (obligatorio).");
        }

        return new SimParseResult(
            new SimOptions(
                Path.GetFullPath(repo!), Path.GetFullPath(bridge!), Path.GetFullPath(docs!), Path.GetFullPath(state!),
                messages, grants, timeout, auto is null ? null : Path.GetFullPath(auto)),
            null,
            Help: false);
    }

    /// <summary>
    /// The checks that read the disk but create nothing: the repository exists and is not the framework's, docs, state and bridge are outside it, the bridge is
    /// new, the auto-answer file is readable. Returns the problem, or null when the run may start.
    /// </summary>
    /// <param name="options">The parsed command line.</param>
    /// <param name="answers">The auto answers read from <see cref="SimOptions.AutoAnswerFile"/> (empty when none).</param>
    public static string? Validate(SimOptions options, out IReadOnlyList<string> answers)
    {
        ArgumentNullException.ThrowIfNull(options);
        answers = [];
        if (!Directory.Exists(options.Repo))
        {
            return $"--repo '{options.Repo}' no es una carpeta existente.";
        }

        if (FrameworkProblem(options.Repo) is { } framework)
        {
            return framework;
        }

        foreach ((string name, string path) in new[] { ("--bridge", options.Bridge), ("--docs", options.Docs), ("--state", options.State) })
        {
            if (PathReal.IsUnder(path, options.Repo))
            {
                return $"{name} '{path}' esta dentro del repositorio analizado '{options.Repo}': el agente podria reescribirla. Ponla fuera.";
            }
        }

        if (new[] { options.Bridge, options.Docs, options.State }.Select(Normalize).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 3)
        {
            return "--bridge, --docs y --state deben ser tres carpetas distintas.";
        }

        if (Directory.Exists(options.Bridge) && Directory.EnumerateFileSystemEntries(options.Bridge).Any())
        {
            return $"--bridge '{options.Bridge}' no esta vacia: una respuesta vieja contestaria a una peticion nueva. Usa una carpeta nueva.";
        }

        if (options.AutoAnswerFile is { } file)
        {
            try
            {
                answers = ReadAnswers(file);
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
            {
                return $"--auto-answer '{file}' no se puede leer como lista de textos: {e.Message}";
            }
        }

        return null;
    }

    /// <summary>The reason a folder cannot be the repository under analysis because it is the framework's, or null.</summary>
    public static string? FrameworkProblem(string repo)
    {
        foreach (string marker in new[] { "AITaskAgent.sln", "AITaskAgent.slnx" })
        {
            if (File.Exists(Path.Combine(repo, marker)))
            {
                return $"--repo '{repo}' contiene {marker}: es el repositorio del framework, no un repositorio de prueba.";
            }
        }

        if (PathReal.IsUnder(repo, FrameworkRoot) || PathReal.IsUnder(FrameworkRoot, repo))
        {
            return $"--repo '{repo}' es el repositorio del framework ({FrameworkRoot}), esta dentro de el o lo contiene: usa una copia de prueba fuera.";
        }

        return null;
    }

    private static IReadOnlyList<string> ReadAnswers(string file)
    {
        JsonNode? root = JsonNode.Parse(File.ReadAllText(file));
        JsonNode? list = root is JsonObject o ? o["answers"] : root;
        if (list is not JsonArray array)
        {
            throw new InvalidOperationException("se esperaba una lista de textos o { \"answers\": [...] }");
        }

        return [.. array.Select(n => n is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s)
            ? s.Trim()
            : throw new InvalidOperationException("cada respuesta debe ser un texto no vacio"))];
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static SimParseResult Fail(string error) => new(null, error, Help: false);
}
