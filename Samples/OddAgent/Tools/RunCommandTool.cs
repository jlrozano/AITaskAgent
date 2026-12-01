using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using AITaskAgent.LLM.Tools.Base;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace OddAgent;

/// <summary>
/// <c>run_command</c>: runs an executable of the allow list in the repository root and returns its exit code, stdout and stderr.
/// </summary>
/// <remarks>
/// Hard rules:
/// <list type="bullet">
/// <item>No shell: <c>ProcessStartInfo.ArgumentList</c> with <c>UseShellExecute = false</c>; there are no pipes, redirections or <c>&amp;&amp;</c>.
/// Shell interpreters (<see cref="CommandNames.Blocked"/>) are refused even if they are in the list.</item>
/// <item><c>command</c> is a bare name. It is resolved by this tool through <c>PATH</c> only (on Windows <c>.exe</c>, <c>.cmd</c>, <c>.bat</c>, <c>.com</c>; relative
/// <c>PATH</c> entries and the working directory are ignored), never from a path the model gives. A <c>.cmd</c>/<c>.bat</c> goes through
/// the OS command processor, so arguments with <c>&amp; | &lt; &gt; ^ % ! "</c> or line breaks are refused for those.</item>
/// <item>The working directory is the context's <c>repoRoot</c>, fixed.</item>
/// <item>The allow list holds executable NAMES, not commands with arguments: allowing <c>dotnet</c> allows whatever <c>dotnet</c> can do
/// (explicit decision of the user). The model cannot change the list: outside it the tool does not run anything, it asks the user
/// (<see cref="PermissionRequest"/>, see <see cref="OddPermissions"/>) and the turn ends.</item>
/// <item>Time (<see cref="OddToolOptions.CommandTimeout"/>, the process tree is killed) and output (<see cref="OddToolOptions.MaxOutputChars"/>, marked when cut) are bounded.</item>
/// </list>
/// Register it wrapped (<see cref="PermissionLoopStop"/>, what <see cref="OddToolRegistration"/> does) so that the permission request ends the tool loop.
/// </remarks>
public sealed class RunCommandTool : LlmTool
{
    /// <summary>Tool name for the workflow YAML.</summary>
    public const string ToolName = "run_command";

    /// <summary>Prefix of the result that asks for permission (the wrapper turns it into the loop stop).</summary>
    public const string PermissionStopPrefix = "Permiso solicitado al usuario: ";

    /// <inheritdoc/>
    public override string Name => ToolName;

    /// <inheritdoc/>
    public override string Description =>
        "Ejecuta un comando del repositorio SIN shell: 'command' es solo el nombre del ejecutable (p. ej. dotnet, git; sin ruta ni espacios) y 'args' la lista de argumentos, " +
        "uno por elemento. No hay tuberías, redirecciones ni '&&': lanza un comando por llamada. Se ejecuta siempre en la raíz del repositorio, con tiempo y salida acotados. " +
        "Devuelve el código de salida, stdout y stderr. Si el comando no está permitido, no se ejecuta: se pide permiso al usuario y tu turno termina; no insistas si lo deniega. " +
        "Permitir un nombre (p. ej. dotnet) permite todo lo que ese programa pueda hacer.";

    /// <inheritdoc/>
    protected override BinaryData ParametersSchema => BinaryData.FromString("""
    {
      "type": "object",
      "properties": {
        "command": { "type": "string", "description": "Nombre del ejecutable, sin ruta ni espacios (p. ej. dotnet)." },
        "args": { "type": "array", "items": { "type": "string" }, "description": "Argumentos, uno por elemento (sin comillas de shell)." },
        "reason": { "type": "string", "description": "Para qué lo necesitas; se muestra al usuario si hay que pedir permiso." }
      },
      "required": ["command"]
    }
    """);

    /// <inheritdoc/>
    protected override async Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
    {
        if (OddToolContext.AllowList(context) is not { } allowList || OddPermissions.StringOf(context, OddContextKeys.RepoRoot) is not { Length: > 0 } repoRoot)
        {
            return "Error: run_command no está configurado en este contexto (falta la lista blanca o repoRoot).";
        }

        OddToolOptions options = OddToolContext.Options(context);
        string command;
        string? reason;
        List<string> args = [];
        try
        {
            using JsonDocument doc = JsonDocument.Parse(argumentsJson);
            JsonElement root = doc.RootElement;
            command = root.TryGetProperty("command", out JsonElement c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : "";
            reason = root.TryGetProperty("reason", out JsonElement r) && r.ValueKind == JsonValueKind.String ? Clip(r.GetString(), 500) : null;
            if (root.TryGetProperty("args", out JsonElement a) && a.ValueKind != JsonValueKind.Null)
            {
                if (a.ValueKind != JsonValueKind.Array)
                {
                    return "Error: 'args' debe ser una lista de strings.";
                }

                foreach (JsonElement item in a.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                    {
                        return "Error: cada elemento de 'args' debe ser un string.";
                    }

                    args.Add(item.GetString()!);
                }
            }
        }
        catch (JsonException e)
        {
            return $"Error: argumentos no válidos ({e.Message}).";
        }

        if (CommandNames.Problem(command) is { } problem)
        {
            return $"Error: command no válido: {problem}.";
        }

        if (args.Count > options.MaxArgs || args.Any(x => x.Contains('\0')))
        {
            return $"Error: demasiados argumentos (máx. {options.MaxArgs}) o con caracteres nulos.";
        }

        OddTurnState turn = OddPermissions.TurnState(context);
        if (turn.IsDenied(command))
        {
            return $"Error: el usuario ya denegó '{command}' en esta conversación. No insistas; busca otra vía.";
        }

        if (!allowList.Contains(command))
        {
            // The tool never touches the list: it records the request and the wrapper ends the loop.
            PermissionRequest request = new(command, args, reason, DateTimeOffset.UtcNow);
            if (!turn.Ask(request))
            {
                return "Error: ya pediste un permiso en este turno; el turno termina con esa petición.";
            }

            // The live state is invisible to a ScriptStep (it only reads JSON values): leave a serializable mirror for the workflow.
            context.Metadata[OddContextKeys.PendingPermission] = new JObject
            {
                ["command"] = request.Command,
                ["args"] = new JArray(request.Args),
                ["reason"] = request.Reason,
                ["requestedAt"] = request.RequestedAt.ToString("O")
            };

            return PermissionStopPrefix + $"'{command}' no está en la lista de comandos permitidos. El turno termina aquí; si el usuario lo concede, se te avisará y podrás repetirlo.";
        }

        string? resolved = Resolve(command, repoRoot);
        if (resolved is null)
        {
            return $"Error: '{command}' está permitido pero no se encuentra en el PATH.";
        }

        if (IsBatch(resolved) && args.Any(x => x.IndexOfAny(BatchForbiddenChars) >= 0))
        {
            return $"Error: '{command}' es un script .cmd/.bat y pasa por el intérprete del sistema; los argumentos con & | < > ^ % ! \" , ; = ( ) o saltos de línea no se admiten.";
        }

        return await RunAsync(resolved, args, repoRoot, options, cancellationToken);
    }

    private static readonly char[] BatchForbiddenChars = ['&', '|', '<', '>', '^', '%', '!', '"', '\n', '\r', ',', ';', '=', '(', ')'];

    private static async Task<string> RunAsync(string file, List<string> args, string cwd, OddToolOptions options, CancellationToken cancellationToken)
    {
        ProcessStartInfo info = new(file)
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        // The child gets a minimal environment (never the API key or the host's settings) and lives in a job object that dies with this call.
        ChildEnvironment.Apply(info);
        using ChildProcessJob job = ChildProcessJob.Create();
        using Process process = new() { StartInfo = info };
        int half = Math.Max(100, options.MaxOutputChars / 2);
        Capture stdout = new(half);
        Capture stderr = new(half);
        try
        {
            process.Start();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return $"Error: no se pudo iniciar '{Path.GetFileName(file)}': {e.Message}";
        }

        job.Assign(process);
        process.StandardInput.Close();
        Task outTask = stdout.PumpAsync(process.StandardOutput);
        Task errTask = stderr.PumpAsync(process.StandardError);

        using CancellationTokenSource timeout = new(options.CommandTimeout);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        bool timedOut = false;
        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = timeout.IsCancellationRequested;
            ChildProcessJob.KillTree(process);
            if (!timedOut)
            {
                job.Dispose();
                throw;
            }
        }

        // Whatever the command left alive dies with the job (a normal exit included); then the pipes close and the readers end.
        job.Dispose();
        Task pumps = Task.WhenAll(outTask, errTask);
        bool cut = await Task.WhenAny(pumps, Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None)) != pumps;

        StringBuilder result = new();
        result.AppendLine(timedOut
            ? $"exitCode: (killed) timedOut: true (límite {options.CommandTimeout.TotalSeconds:0}s)"
            : $"exitCode: {process.ExitCode}");
        result.AppendLine("--- stdout ---").AppendLine(stdout.Text());
        result.AppendLine("--- stderr ---").AppendLine(stderr.Text());
        if (cut)
        {
            result.AppendLine("[... salida cortada: un proceso hijo seguía con la tubería abierta tras 5 s de gracia; puede faltar salida ...]");
        }

        return result.ToString().TrimEnd();
    }

    private static bool IsBatch(string path)
        => path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

    /// <summary>Finds the executable through <c>PATH</c> only (absolute entries; never the working directory).</summary>
    internal static string? Resolve(string name, string? repoRoot = null)
    {
        string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ".com"] : [""];
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = dir.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(trimmed) || (repoRoot is not null && IsUnder(trimmed, repoRoot)))
            {
                // Relative entries resolve against the working directory; entries inside the repository are where the agent writes.
                continue;
            }

            foreach (string extension in extensions)
            {
                string candidate = Path.Combine(trimmed, name + extension);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static bool IsUnder(string path, string root)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return full.Equals(top, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(top + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string? Clip(string? text, int max) => text is null ? null : text.Length <= max ? text : text[..max];

    /// <summary>Reads a stream keeping only the first <c>limit</c> characters (it keeps draining so the process never blocks on a full pipe).</summary>
    private sealed class Capture(int limit)
    {
        private readonly StringBuilder _text = new();
        private long _total;

        public async Task PumpAsync(StreamReader reader)
        {
            char[] buffer = new char[4096];
            int read;
            while ((read = await reader.ReadAsync(buffer)) > 0)
            {
                lock (_text)
                {
                    _total += read;
                    int room = limit - _text.Length;
                    if (room > 0)
                    {
                        _text.Append(buffer, 0, Math.Min(room, read));
                    }
                }
            }
        }

        public string Text()
        {
            lock (_text)
            {
                return _total > limit ? _text + $"\n[... salida truncada: {_total - limit} caracteres más ...]" : _text.ToString();
            }
        }
    }
}

/// <summary>
/// Wraps <c>run_command</c> (as <c>AskUserLoopStop</c> does with <c>ask_user</c>): a permission request ends the tool loop with
/// <see cref="ToolLoopStopRequestedException"/>. It stays outside the <see cref="LlmTool"/> so its events say the call went well.
/// </summary>
public sealed class PermissionLoopStop(ITool inner) : ITool
{
    /// <inheritdoc/>
    public string Name => inner.Name;

    /// <inheritdoc/>
    public string Description => inner.Description;

    /// <inheritdoc/>
    public string? UsageGuidelines => inner.UsageGuidelines;

    /// <inheritdoc/>
    public bool IsReadOnly => inner.IsReadOnly;

    /// <inheritdoc/>
    public ToolDefinition GetDefinition() => inner.GetDefinition();

    /// <inheritdoc/>
    public async Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, ILogger logger, CancellationToken cancellationToken = default)
    {
        string result = await inner.ExecuteAsync(argumentsJson, context, stepName, logger, cancellationToken);
        if (result.StartsWith(RunCommandTool.PermissionStopPrefix, StringComparison.Ordinal))
        {
            throw new ToolLoopStopRequestedException(result);
        }

        return result;
    }

    /// <summary>The wrapped tool (idempotent).</summary>
    public static ITool Wrap(ITool tool) => tool as PermissionLoopStop ?? new PermissionLoopStop(tool);
}

/// <summary>What the tools read from the context (see <see cref="OddRuntime.PrepareContext"/>).</summary>
internal static class OddToolContext
{
    public static AllowListStore? AllowList(PipelineContext context)
        => context.Metadata.TryGetValue(OddContextKeys.AllowList, out object? v) ? v as AllowListStore : null;

    public static OddToolOptions Options(PipelineContext context)
        => context.Metadata.TryGetValue(OddContextKeys.ToolOptions, out object? v) && v is OddToolOptions o ? o : new OddToolOptions();
}
