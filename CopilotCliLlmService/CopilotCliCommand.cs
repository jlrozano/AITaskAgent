using System.Globalization;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Support;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.CopilotCli;

/// <summary>What to launch for one call of the Copilot CLI: argument list (never a command line string), environment, optional stdin and folders.</summary>
/// <param name="FileName">Absolute path of the native <c>copilot</c> executable (never a script).</param>
/// <param name="Arguments">The argument list, passed as <see cref="System.Diagnostics.ProcessStartInfo.ArgumentList"/>.</param>
/// <param name="Environment">The complete environment of the child: nothing else is inherited.</param>
/// <param name="StdinText">Text to write to standard input, or null when the whole prompt travels in <c>-p</c>.</param>
/// <param name="WorkingDirectory">The per-call <c>-C</c> folder; the service creates it empty.</param>
/// <param name="UsageFile">Where the CLI writes its usage JSON (<c>--usage-output-file</c>).</param>
public sealed record CopilotCliInvocation(
    string FileName,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    string? StdinText,
    string WorkingDirectory,
    string UsageFile);

/// <summary>What a successful call returned, read from the CLI's JSONL stdout and usage file.</summary>
/// <param name="Content">The answer: <c>data.content</c> of the last <c>assistant.message</c> without tool requests.</param>
/// <param name="Model">The model the CLI reported (<c>data.model</c> of that message).</param>
/// <param name="PromptTokens">Input tokens from the usage file, when present.</param>
/// <param name="CompletionTokens">Output tokens from the usage file, when present.</param>
/// <param name="AiCredits">AI credits consumed: <c>totalNanoAiu / 1e9</c> (derived; the file has no key named credits).</param>
/// <param name="Usage">The usage file as a JSON object, or null when it was missing or unreadable.</param>
public sealed record CopilotCliReply(string Content, string? Model, int? PromptTokens, int? CompletionTokens, decimal? AiCredits, JObject? Usage);

/// <summary>A typed failure of the Copilot provider. <see cref="Kind"/> is one of the <see cref="Kinds"/> values.</summary>
public sealed class CopilotCliException : Exception
{
    /// <summary>The failure kinds, as written in the message prefix <c>[copilot-cli:Kind]</c> and in <c>Exception.Data["CopilotCliErrorKind"]</c>.</summary>
    public static class Kinds
    {
        /// <summary>Settings, BaseUrl or argv prompt were rejected before any process was started.</summary>
        public const string InvalidSettings = "InvalidSettings";
        /// <summary>The executable named by BaseUrl does not exist.</summary>
        public const string CliNotFound = "CliNotFound";
        /// <summary>The per-call working folder could not be created or was not empty, or the process could not be started.</summary>
        public const string StartFailed = "StartFailed";
        /// <summary>The call did not finish within its time limit; the process tree was killed. Retriable.</summary>
        public const string Timeout = "Timeout";
        /// <summary>The CLI exited with a non-zero code and its output matched the authentication pattern.</summary>
        public const string AuthRequired = "AuthRequired";
        /// <summary>The CLI exited with a non-zero code, or its final result event reported a non-zero exit code.</summary>
        public const string ExitCode = "ExitCode";
        /// <summary>The output had no JSON event, no final result event, or no final assistant answer.</summary>
        public const string InvalidOutput = "InvalidOutput";
    }

    /// <summary>Key of <see cref="Exception.Data"/> that carries the kind on the <c>LlmProviderException</c> the service returns.</summary>
    public const string DataKey = "CopilotCliErrorKind";

    /// <summary>Creates the exception with its failure kind, message and optional inner exception.</summary>
    /// <param name="kind">One of the <see cref="Kinds"/> values.</param>
    /// <param name="message">The message; the provider writes it starting with <c>[copilot-cli:Kind]</c>.</param>
    /// <param name="inner">The exception that caused this one, or null.</param>
    public CopilotCliException(string kind, string message, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
    }

    /// <summary>The failure kind: one of the <see cref="Kinds"/> values.</summary>
    public string Kind { get; }
}

/// <summary>
/// Settings read from <c>LlmRequest.Options</c> (the <c>Inference.Options</c> of the provider and the profile).
/// </summary>
internal sealed record CopilotCliSettings(
    int MaxAiCredits,
    IReadOnlyList<string> PassEnv,
    IReadOnlyDictionary<string, string> Env,
    string? TempDirectory,
    string Transport)
{
    public const string MaxAiCreditsKey = "MaxAiCredits";
    public const string PassEnvKey = "PassEnv";
    public const string EnvKey = "Env";
    public const string TempDirectoryKey = "TempDirectory";
    public const string TransportKey = "Transport";

    /// <summary>The minimum the CLI accepts for <c>--max-ai-credits</c> (recorded in the spend ledger and the contract).</summary>
    public const int MinAiCredits = 30;

    public const string ArgvTransport = "argv";
    public const string StdinTransport = "stdin";

    /// <summary>The contract's transport decision: with <c>-p</c> the CLI ignores stdin, so the prompt travels in argv.</summary>
    public const string DefaultTransport = ArgvTransport;

    public static CopilotCliSettings From(LlmRequest request)
    {
        int credits = MinAiCredits;
        if (Token(request, MaxAiCreditsKey) is { } token && int.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int configured))
        {
            credits = Math.Max(configured, MinAiCredits);
        }

        Dictionary<string, string> env = new(StringComparer.OrdinalIgnoreCase);
        if (Token(request, EnvKey) is JObject pairs)
        {
            foreach (JProperty pair in pairs.Properties())
            {
                env[pair.Name] = pair.Value.ToString();
            }
        }

        string transport = Token(request, TransportKey)?.ToString().Trim().ToLowerInvariant() is { Length: > 0 } text ? text : DefaultTransport;
        if (transport is not (ArgvTransport or StdinTransport))
        {
            throw new CopilotCliException(CopilotCliException.Kinds.InvalidSettings, $"[copilot-cli:InvalidSettings] Transport '{transport}' is not valid: use '{ArgvTransport}' or '{StdinTransport}'.");
        }

        string? temp = Token(request, TempDirectoryKey)?.ToString() is { } t && !string.IsNullOrWhiteSpace(t) ? t.Trim() : null;
        return new CopilotCliSettings(credits, List(request, PassEnvKey), env, temp, transport);
    }

    private static JToken? Token(LlmRequest request, string key) =>
        request.Options.GetValue(key, StringComparison.OrdinalIgnoreCase) is { Type: not JTokenType.Null } token ? token : null;

    /// <summary>A list option written as a JSON array or as a comma/space separated string.</summary>
    private static List<string> List(LlmRequest request, string key) => Token(request, key) switch
    {
        null => [],
        JArray array => [.. array.Select(t => t.ToString().Trim()).Where(s => s.Length > 0)],
        { } other => [.. other.ToString().Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]
    };
}

/// <summary>
/// Pure builder of the Copilot CLI invocation and parser of its output. No process is started and no file is touched here, so
/// every rule is unit-tested without the CLI.
/// </summary>
public static class CopilotCliCommand
{
    /// <summary>Wording copied from the Claude Code provider (<c>ClaudeCodePrompt.JsonInstruction</c>).</summary>
    internal const string JsonInstruction =
        "Respond with one single valid JSON object and nothing else: no prose before or after it and no code fences.";

    internal const string DefaultSystemPrompt = "You are a careful assistant. Follow the user's instructions exactly.";

    /// <summary>The fixed <c>-p</c> text when the body travels on stdin.</summary>
    internal const string StdinInstruction =
        "Follow the system instructions and the conversation given on standard input exactly and answer with the final answer only.";

    /// <summary>
    /// Largest prompt (UTF-16 chars) sent in argv. CreateProcess caps the command line near 32 767 chars and quoting can double some of them;
    /// the maximum <c>-p</c> length the CLI accepts was not observed (contract, Transport decision), so a longer prompt is refused, never truncated.
    /// </summary>
    internal const int MaxArgvPromptChars = 24_000;

    /// <summary>Host variables the child may inherit (what the CLI needs to find its login and to cross a corporate proxy). Token variables are not here.</summary>
    internal static readonly string[] EnvironmentAllowlist =
    [
        "PATH", "PATHEXT", "SystemRoot", "SystemDrive", "windir", "ComSpec", "USERPROFILE", "HOME", "HOMEDRIVE", "HOMEPATH",
        "APPDATA", "LOCALAPPDATA", "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "CommonProgramFiles",
        "TEMP", "TMP", "USERNAME", "USERDOMAIN", "COMPUTERNAME", "COPILOT_HOME", "NODE_EXTRA_CA_CERTS", "SSL_CERT_FILE", "SSL_CERT_DIR",
        "HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY", "https_proxy", "http_proxy", "no_proxy"
    ];

    private static readonly string[] ScriptExtensions = [".cmd", ".bat", ".ps1", ".sh"];

    /// <summary>
    /// Builds the invocation recorded in the README.md of this project (sections "Argv used", "Environment" and
    /// "Transport decision"). There is no code path that grants tools: every tool kind is denied, no allow flag of any kind is ever written,
    /// and the per-call <c>-C</c> folder is always passed (the CLI accepts an empty value silently).
    /// </summary>
    /// <param name="request">The request; <see cref="LlmRequest.BaseUrl"/> is the absolute path of the native <c>copilot</c> executable.</param>
    /// <param name="callDirectory">Folder owned by this call: <c>work</c> (the <c>-C</c> folder) and <c>usage.json</c> live under it.</param>
    /// <param name="hostEnvironment">Reads a host environment variable (injected so tests need not change the process environment).</param>
    /// <exception cref="CopilotCliException">Kind <c>InvalidSettings</c>: bad BaseUrl, transport or an argv prompt that is too long.</exception>
    public static CopilotCliInvocation Build(LlmRequest request, string callDirectory, Func<string, string?> hostEnvironment)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(callDirectory);
        ArgumentNullException.ThrowIfNull(hostEnvironment);

        string executable = ResolveExecutable(request.BaseUrl);
        CopilotCliSettings settings = CopilotCliSettings.From(request);
        string prompt = BuildPrompt(request);

        string workDirectory = Path.Combine(callDirectory, "work");
        string usageFile = Path.Combine(callDirectory, "usage.json");

        string promptArgument;
        string? stdin = null;
        if (settings.Transport == CopilotCliSettings.StdinTransport)
        {
            promptArgument = StdinInstruction;
            stdin = prompt;
        }
        else
        {
            if (prompt.Length > MaxArgvPromptChars)
            {
                throw new CopilotCliException(
                    CopilotCliException.Kinds.InvalidSettings,
                    $"[copilot-cli:InvalidSettings] The prompt has {prompt.Length} characters; the argv transport accepts at most {MaxArgvPromptChars} " +
                    "(the Windows command line limit; the CLI ignores stdin with -p). Shorten the input instead of relying on truncation.");
            }

            promptArgument = prompt;
        }

        List<string> args =
        [
            "-p", promptArgument,
            "--output-format", "json",
            "--stream", "off",
            "--no-color",
            "--no-auto-update",
            "--no-ask-user",
            "--no-custom-instructions",
            "--disable-builtin-mcps",
            "--disallow-temp-dir",
            "--deny-tool=shell",
            "--deny-tool=write",
            "--deny-tool=read",
            "--deny-tool=url",
            "--deny-tool=memory",
            "--max-ai-credits", settings.MaxAiCredits.ToString(CultureInfo.InvariantCulture),
            "-C", workDirectory,
            "--usage-output-file", usageFile
        ];

        // No model means the CLI's own default: never pass "--model" with an empty value.
        if (!string.IsNullOrWhiteSpace(request.Model))
        {
            args.Add("--model");
            args.Add(request.Model);
        }

        return new CopilotCliInvocation(executable, args, BuildEnvironment(settings, hostEnvironment), stdin, workDirectory, usageFile);
    }

    private static string ResolveExecutable(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new CopilotCliException(
                CopilotCliException.Kinds.InvalidSettings,
                "[copilot-cli:InvalidSettings] The provider's BaseUrl must be the absolute path of the native copilot executable; it is empty.");
        }

        string path = baseUrl.Trim();
        if (!Path.IsPathFullyQualified(path))
        {
            throw new CopilotCliException(
                CopilotCliException.Kinds.InvalidSettings,
                $"[copilot-cli:InvalidSettings] BaseUrl '{path}' is not an absolute path to the native copilot executable (a URL or a relative path means nothing here).");
        }

        if (ScriptExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
        {
            throw new CopilotCliException(
                CopilotCliException.Kinds.InvalidSettings,
                $"[copilot-cli:InvalidSettings] '{path}' is a script: the arguments of a script would go through a shell. Point BaseUrl at the native copilot executable itself.");
        }

        return path;
    }

    private static Dictionary<string, string> BuildEnvironment(CopilotCliSettings settings, Func<string, string?> host)
    {
        Dictionary<string, string> env = new(StringComparer.OrdinalIgnoreCase);
        foreach (string name in EnvironmentAllowlist.Concat(settings.PassEnv))
        {
            if (!string.IsNullOrWhiteSpace(name) && host(name) is { } value)
            {
                env[name] = value;
            }
        }

        foreach ((string name, string value) in settings.Env)
        {
            env[name] = value;
        }

        env["COPILOT_AUTO_UPDATE"] = "false";
        return env;
    }

    /// <summary>System text, then the conversation as <c>role: content</c> blocks, then (when the request carries a schema) the JSON instruction and the schema.</summary>
    private static string BuildPrompt(LlmRequest request)
    {
        List<Message> history = request.Conversation.GetMessagesForRequest(
            maxTokens: request.SlidingWindowMaxTokens,
            useSlidingWindow: request.UseSlidingWindow);

        List<string> system = [];
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            system.Add(request.SystemPrompt.Trim());
        }

        List<string> turns = [];
        foreach (Message message in history)
        {
            if (string.IsNullOrWhiteSpace(message.Content))
            {
                continue;
            }

            if (message.Role == LlmConstants.MessageRoles.System)
            {
                if (!system.Contains(message.Content.Trim(), StringComparer.Ordinal))
                {
                    system.Add(message.Content.Trim());
                }
            }
            else
            {
                turns.Add($"{message.Role}: {message.Content.Trim()}");
            }
        }

        List<string> parts = [];
        parts.Add(system.Count > 0 ? string.Join("\n\n", system) : DefaultSystemPrompt);
        parts.AddRange(turns);

        if (request.ResponseFormat is { Type: ResponseFormatType.JsonObject } format)
        {
            string instruction = JsonInstruction;
            if (format.JsonSchema != null)
            {
                instruction += "\nIt must conform to this JSON Schema:\n" + format.JsonSchema.ToJson();
            }

            parts.Add(instruction);
        }

        return string.Join("\n\n", parts);
    }

    /// <summary>
    /// Parses stdout and the usage file following the contract's "Adapter parsing rule": JSONL, unknown event types and non-JSON lines ignored,
    /// a final <c>result</c> with <c>exitCode</c> 0 required, answer = last <c>assistant.message</c> whose <c>toolRequests</c> is empty.
    /// </summary>
    /// <exception cref="CopilotCliException">Kind <c>InvalidOutput</c> (no result event, or no answer) or <c>ExitCode</c> (the result reports a failure).</exception>
    public static CopilotCliReply Parse(string stdout, string? usageJson)
    {
        JObject? result = null;
        JObject? answer = null;
        bool anyEvent = false;
        foreach (string raw in (stdout ?? string.Empty).Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || !TryParseObject(line, out JObject? evt))
            {
                continue;
            }

            anyEvent = true;
            string? type = evt!.Value<string>("type");
            if (type == "result")
            {
                result = evt;
            }
            else if (type == "assistant.message" && evt["data"] is JObject data
                && data["toolRequests"] is null or JArray { Count: 0 }
                && !string.IsNullOrEmpty(data.Value<string>("content")))
            {
                answer = data;
            }
        }

        if (!anyEvent)
        {
            throw new CopilotCliException(CopilotCliException.Kinds.InvalidOutput, "[copilot-cli:InvalidOutput] The CLI printed no JSON event on stdout.");
        }

        if (result == null)
        {
            throw new CopilotCliException(CopilotCliException.Kinds.InvalidOutput, "[copilot-cli:InvalidOutput] The output has no final 'result' event (truncated or crashed run).");
        }

        int exitCode = result.Value<int?>("exitCode") ?? -1;
        if (exitCode != 0)
        {
            throw new CopilotCliException(CopilotCliException.Kinds.ExitCode, $"[copilot-cli:ExitCode] The CLI's result event reports exitCode {exitCode}.");
        }

        if (answer == null)
        {
            throw new CopilotCliException(CopilotCliException.Kinds.InvalidOutput, "[copilot-cli:InvalidOutput] The run finished without a final assistant message (no answer).");
        }

        string? model = answer.Value<string>("model");
        JObject? usage = TryParseObject(usageJson, out JObject? parsed) ? parsed : null;
        (int? prompt, int? completion) = Tokens(usage, model);
        return new CopilotCliReply(answer.Value<string>("content")!, model, prompt, completion, Credits(usage), usage);
    }

    private static bool TryParseObject(string? json, out JObject? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            value = JToken.Parse(json) as JObject;
            return value != null;
        }
        catch (JsonReaderException)
        {
            return false;
        }
    }

    /// <summary>AI credits = <c>totalNanoAiu / 1e9</c> (the usage file has no key named credits; derived, see the contract).</summary>
    private static decimal? Credits(JObject? usage) =>
        usage?["totalNanoAiu"] is { Type: JTokenType.Integer or JTokenType.Float } nano ? nano.Value<decimal>() / 1_000_000_000m : null;

    private static (int? Prompt, int? Completion) Tokens(JObject? usage, string? model)
    {
        if (usage?["modelMetrics"] is not JObject metrics)
        {
            return (null, null);
        }

        JObject? entry = model != null && metrics[model] is JObject exact ? exact : metrics.Properties().Select(p => p.Value).OfType<JObject>().FirstOrDefault();
        return entry?["usage"] is JObject u ? (u.Value<int?>("inputTokens"), u.Value<int?>("outputTokens")) : (null, null);
    }
}
