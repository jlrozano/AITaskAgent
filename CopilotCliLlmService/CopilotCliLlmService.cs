using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NJsonSchema;

namespace AITaskAgent.CopilotCli;

/// <summary>
/// <see cref="ILlmService"/> over the native GitHub Copilot CLI used as a program: every call runs
/// <c>copilot -p</c> with the argv, environment and parsing recorded in the README.md of this project, in a fresh empty
/// working folder, with every tool kind denied.
/// </summary>
/// <remarks>
/// <para>
/// <b>Failures</b> are results, not exceptions (the framework's custom provider guide): <see cref="LlmResult.Failure"/> carrying an
/// <see cref="LlmProviderException"/> whose message starts with <c>[copilot-cli:Kind]</c> and whose <c>Data["CopilotCliErrorKind"]</c> is the kind
/// (see <see cref="CopilotCliException.Kinds"/>). The one exception is caller cancellation, which kills the process tree and rethrows
/// <see cref="OperationCanceledException"/>. A provider timeout kills the tree and returns kind <c>Timeout</c> (retriable; the provider does not retry:
/// every attempt is a paid call, so retry and fallback stay with the step).
/// </para>
/// <para>
/// <b>Authentication failure</b> was not observed in the live calls (both used the stored login), so the text matched by <see cref="AuthPattern"/> is a
/// stand-in documented in the contract; a non-zero exit that does not match is typed <c>ExitCode</c>.
/// </para>
/// </remarks>
public class CopilotCliLlmService : ILlmService
{
    /// <summary>Provider name of this service, the <c>ServiceType</c> value <c>copilot-cli</c>.</summary>
    public const string ServiceName = "copilot-cli";

    /// <summary>Default per-attempt limit in seconds (a one-line prompt takes about 11 s; start-up dominates).</summary>
    internal const int DefaultTimeoutSeconds = 120;

    /// <summary>Largest stdout kept (a recorded run printed well under 100 KB); the rest is read and discarded so the child never blocks.</summary>
    internal const int MaxStdoutChars = 1024 * 1024;

    /// <summary>Largest stderr kept.</summary>
    internal const int MaxStderrChars = 256 * 1024;

    /// <summary>
    /// Context window reported to the framework. The CLI does not report one in the recorded output, so this is a conservative constant, not a measurement.
    /// </summary>
    internal const int AssumedContextTokens = 128_000;

    /// <summary>Text of a refusal for missing authentication. Not observed with the real CLI (contract: "not observed"); matches the fake's stand-in and common phrasings.</summary>
    internal static readonly Regex AuthPattern = new(
        @"not authenticated|not logged in|log ?in required|authentication (failed|required|error)|unauthorized|copilot login|gh auth login|no valid authentication",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(2));

    private readonly ILogger _logger;
    private readonly Func<string, string?> _getEnvironmentVariable;

    /// <summary>Creates the service; its calls write their log messages to <paramref name="logger"/>.</summary>
    /// <param name="logger">Receives the service's log messages.</param>
    public CopilotCliLlmService(ILogger<CopilotCliLlmService> logger)
        : this((ILogger)logger, null)
    {
    }

    internal CopilotCliLlmService(ILogger? logger, Func<string, string?>? getEnvironmentVariable)
    {
        _logger = logger ?? NullLogger.Instance;
        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
    }

    /// <inheritdoc />
    public virtual string Name => ServiceName;

    /// <summary>What the calls of this instance that reached the model consumed (AI credits are the spend unit of Copilot; there is no USD price).</summary>
    public CopilotCliUsageMeter Meter { get; } = new();

    /// <inheritdoc />
    public int EstimateTokenCount(string text) => (int)Math.Ceiling(text.Length / 4.0);

    /// <inheritdoc />
    public int GetMaxContextTokens(string? model = null) => AssumedContextTokens;

    /// <summary>
    /// The properties of a <c>copilot-cli</c> provider: <c>BaseUrl</c> is the absolute path of the native <c>copilot</c> executable (not a URL), there is
    /// no API key (the stored login of the CLI is used) and the options are exactly the ones <see cref="CopilotCliSettings"/> reads.
    /// </summary>
    public virtual LlmProviderDescription Describe()
    {
        IReadOnlyList<string> shared = LlmProviderSchema.ProviderAndProfile;
        JsonSchema schema = LlmProviderSchema.Create(
                "GitHub Copilot CLI used as a program (copilot -p): no endpoint and no API key, the stored login of the installed program is used. " +
                "Every tool kind is denied and each call runs in a fresh empty folder. Any Inference.Options key not listed here is ignored.",
                additionalOptions: false)
            .WithTitle("GitHub Copilot CLI")
            .AddBaseUrl(
                "Absolute path of the native copilot executable (not a URL, not a .cmd/.bat/.ps1/.sh shim); " +
                "for the npm install it is under the global root: @github/copilot/node_modules/@github/copilot-win32-x64/copilot.exe.",
                required: true)
            .AddInference(nameof(LlmInferenceSettings.RequestTimeoutSeconds), DefaultTimeoutSeconds,
                "Per-attempt limit, in seconds, of a call; 0 or less, or more than 86400: no limit.")
            .AddInference(nameof(LlmInferenceSettings.JsonSupport),
                description: "On: a step's result schema goes to the service, which writes it as an instruction at the end of the prompt. Off: the framework writes it into the system prompt.");

        schema.AddOption(CopilotCliSettings.MaxAiCreditsKey, JsonObjectType.Integer,
            $"--max-ai-credits per call. The CLI accepts {CopilotCliSettings.MinAiCredits} at the minimum: a lower value is raised to it.", shared, CopilotCliSettings.MinAiCredits);
        schema.AddOption(CopilotCliSettings.PassEnvKey, JsonObjectType.Array,
            "Names of environment variables of the host that are also passed to the process (the child inherits only an allowlist; token variables only when named here). " +
            "A JSON array, or a comma separated string.", shared);
        schema.AddOption(CopilotCliSettings.EnvKey, JsonObjectType.Object, "Extra environment variables of the process (name: value). Never credentials.", shared)
            .AdditionalPropertiesSchema = new JsonSchema { Type = JsonObjectType.String };
        schema.AddOption(CopilotCliSettings.TempDirectoryKey, JsonObjectType.String,
            "Folder under which each call gets its own folder (the empty -C working folder and the usage file). Absent: studio-copilot under the system temp folder.", shared);
        schema.AddOption(CopilotCliSettings.TransportKey, JsonObjectType.String,
            "argv: the whole prompt travels in -p (the recorded behaviour of the CLI: with -p it ignores stdin, so stdin does not work with the real CLI). " +
            "stdin: the body goes to standard input and -p carries a fixed instruction (kept for CLIs that read it).",
            shared, CopilotCliSettings.DefaultTransport, [CopilotCliSettings.ArgvTransport, CopilotCliSettings.StdinTransport]);

        return new LlmProviderDescription(schema, CanListModels: false, AllowsCustomModel: true);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // The CLI is run with --stream off: one final chunk with the whole answer (the custom provider guide allows it).
        LlmResult result = await InvokeAsync(request, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            throw result.Error ?? new LlmProviderException("[copilot-cli] The call failed without an error.", null, false);
        }

        yield return new LlmStreamChunk
        {
            Delta = result.Content,
            IsComplete = true,
            FinishReason = result.FinishReason ?? FinishReason.Stop,
            TokensUsed = result.TokensUsed,
            PromptTokens = result.PromptTokens,
            CompletionTokens = result.CompletionTokens,
            NativeChunk = result.NativeResponse
        };
    }

    /// <inheritdoc />
    public async Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string? callDirectory = null;
        try
        {
            CopilotCliSettings settings = CopilotCliSettings.From(request);
            string root = settings.TempDirectory ?? Path.Combine(Path.GetTempPath(), "studio-copilot");
            callDirectory = Path.Combine(root, Guid.NewGuid().ToString("N"));

            CopilotCliInvocation invocation = CopilotCliCommand.Build(request, callDirectory, _getEnvironmentVariable);
            WarnAboutDroppedAttachments(request);
            if (!File.Exists(invocation.FileName))
            {
                throw new CopilotCliException(
                    CopilotCliException.Kinds.CliNotFound,
                    $"[copilot-cli:CliNotFound] The Copilot executable '{invocation.FileName}' does not exist. Set the provider's BaseUrl to the absolute path of the native copilot executable.");
            }

            PrepareWorkFolder(invocation);

            int timeoutSeconds = request.RequestTimeoutSeconds ?? DefaultTimeoutSeconds;
            TimeSpan? timeout = timeoutSeconds is > 0 and <= 86_400 ? TimeSpan.FromSeconds(timeoutSeconds) : null;
            ProcessOutcome outcome = await RunAsync(invocation, timeout, cancellationToken).ConfigureAwait(false);

            if (outcome.TimedOut)
            {
                return Fail(
                    CopilotCliException.Kinds.Timeout,
                    $"[copilot-cli:Timeout] The Copilot CLI did not finish within {timeoutSeconds} s; the process tree was killed.",
                    new TimeoutException($"No result within {timeoutSeconds} s."),
                    retriable: true);
            }

            if (outcome.ExitCode != 0)
            {
                string combined = outcome.Stderr + "\n" + outcome.Stdout;
                bool auth = IsAuthFailure(combined);
                string kind = auth ? CopilotCliException.Kinds.AuthRequired : CopilotCliException.Kinds.ExitCode;
                return Fail(
                    kind,
                    $"[copilot-cli:{kind}] The Copilot CLI exited with code {outcome.ExitCode}" +
                    (auth ? " and asked for authentication (sign in with the CLI, or pass a token variable by name in PassEnv)." : ".") +
                    " stderr tail: " + Tail(outcome.Stderr, 500),
                    null,
                    retriable: false);
            }

            string? usageJson = await ReadUsageAsync(invocation.UsageFile).ConfigureAwait(false);
            CopilotCliReply reply = CopilotCliCommand.Parse(outcome.Stdout, usageJson);

            if (reply.Usage == null)
            {
                _logger.LogWarning("copilot-cli: the call returned an answer but no readable usage file; credits are unknown");
            }

            _logger.LogInformation("copilot-cli call finished: model {Model}, {Credits} AI credits", reply.Model ?? "(not reported)", reply.AiCredits?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a");

            Meter.Record(reply);
            int? total = reply.PromptTokens is null && reply.CompletionTokens is null ? null : (reply.PromptTokens ?? 0) + (reply.CompletionTokens ?? 0);
            return LlmResult.Success(
                [new LlmResponse { Content = reply.Content, FinishReason = FinishReason.Stop }],
                tokensUsed: total,
                promptTokens: reply.PromptTokens,
                completionTokens: reply.CompletionTokens,
                costUsd: null,
                model: reply.Model,
                nativeResponse: reply.Usage);
        }
        catch (OperationCanceledException)
        {
            // The caller cancelled: the tree was already killed in RunAsync; cancellation is the caller's decision, not a provider failure.
            throw;
        }
        catch (CopilotCliException ex)
        {
            return Fail(ex.Kind, ex.Message, ex, retriable: false);
        }
        finally
        {
            DeleteQuietly(callDirectory);
        }
    }

    private static void PrepareWorkFolder(CopilotCliInvocation invocation)
    {
        try
        {
            Directory.CreateDirectory(invocation.WorkingDirectory);
            if (Directory.EnumerateFileSystemEntries(invocation.WorkingDirectory).Any())
            {
                throw new CopilotCliException(
                    CopilotCliException.Kinds.StartFailed,
                    $"[copilot-cli:StartFailed] The per-call working folder '{invocation.WorkingDirectory}' is not empty; a call must start in an empty folder.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CopilotCliException(CopilotCliException.Kinds.StartFailed, $"[copilot-cli:StartFailed] Could not create the working folder '{invocation.WorkingDirectory}': {ex.Message}", ex);
        }
    }

    private static LlmResult Fail(string kind, string message, Exception? inner, bool retriable)
    {
        LlmProviderException error = new(message, inner, retriable);
        error.Data[CopilotCliException.DataKey] = kind;
        return LlmResult.Failure(error, retriable);
    }

    internal static bool IsAuthFailure(string text)
    {
        try
        {
            return AuthPattern.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// The prompt carries text only: the CLI has no way to receive a file here (its read tool is denied), so attachments are
    /// not sent. A warning says so instead of failing the call, so a conversation that once had an image keeps working.
    /// </summary>
    private void WarnAboutDroppedAttachments(LlmRequest request)
    {
        int count = request.Conversation
            .GetMessagesForRequest(maxTokens: request.SlidingWindowMaxTokens, useSlidingWindow: request.UseSlidingWindow)
            .Sum(m => m.Attachments?.Count ?? 0);
        if (count > 0)
        {
            _logger.LogWarning(
                "copilot-cli: the request carries {Count} attachment(s); this provider sends text only, so they are not sent to the model",
                count);
        }
    }

    private static string Tail(string text, int max)
    {
        string trimmed = text.Trim();
        return trimmed.Length <= max ? trimmed : "..." + trimmed[^max..];
    }

    private static async Task<string?> ReadUsageAsync(string usageFile)
    {
        try
        {
            return File.Exists(usageFile) ? await File.ReadAllTextAsync(usageFile).ConfigureAwait(false) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void DeleteQuietly(string? directory)
    {
        if (directory == null)
        {
            return;
        }

        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort: the folder lives under the temp directory
        }
    }

    private sealed record ProcessOutcome(int ExitCode, string Stdout, string Stderr, bool TimedOut);

    /// <summary>
    /// Runs the invocation: no shell, <see cref="ProcessStartInfo.ArgumentList"/>, a cleared environment filled with the invocation's, the deadline linked to the
    /// caller's token. On deadline the process tree is killed and the outcome says so; on caller cancellation it is killed and the cancellation is rethrown.
    /// </summary>
    private static async Task<ProcessOutcome> RunAsync(CopilotCliInvocation invocation, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        using Process process = Start(invocation);
        try
        {
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (timeout is { } limit)
            {
                deadline.CancelAfter(limit);
            }

            Task<string> stdout = ReadCappedAsync(process.StandardOutput, MaxStdoutChars);
            Task<string> stderr = ReadCappedAsync(process.StandardError, MaxStderrChars);

            try
            {
                try
                {
                    if (invocation.StdinText != null)
                    {
                        await process.StandardInput.WriteAsync(invocation.StdinText.AsMemory(), deadline.Token).ConfigureAwait(false);
                    }

                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // the process closed stdin before reading it (it failed early): its exit code and stderr explain why
                }

                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                return new ProcessOutcome(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false), TimedOut: false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                Kill(process);
                await DrainAsync(process, stdout, stderr).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                return new ProcessOutcome(-1, string.Empty, string.Empty, TimedOut: true);
            }
        }
        finally
        {
            Kill(process);
        }
    }

    private static Process Start(CopilotCliInvocation invocation)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = invocation.FileName,
            WorkingDirectory = invocation.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (string argument in invocation.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        // Not inherited: only the environment the builder produced.
        startInfo.Environment.Clear();
        foreach ((string name, string value) in invocation.Environment)
        {
            startInfo.Environment[name] = value;
        }

        Process process = new() { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            process.Dispose();
            throw new CopilotCliException(CopilotCliException.Kinds.StartFailed, $"[copilot-cli:StartFailed] Could not start '{invocation.FileName}': {ex.Message}", ex);
        }

        return process;
    }

    /// <summary>Kills the whole tree the process started (a CLI may spawn helpers); a process that is already gone is not an error.</summary>
    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // already gone
        }
    }

    /// <summary>After a kill, waits (bounded) for the process and its pipes to finish so no reader is left running.</summary>
    private static async Task DrainAsync(Process process, Task<string> stdout, Task<string> stderr)
    {
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // a grandchild still holds a pipe; the readers end when it exits
        }
        catch (InvalidOperationException)
        {
            // process already disposed or never started
        }
    }

    /// <summary>Reads to the end, keeping at most <paramref name="maxChars"/> characters and discarding the rest so the child never blocks on a full pipe.</summary>
    private static async Task<string> ReadCappedAsync(StreamReader reader, int maxChars)
    {
        StringBuilder text = new();
        char[] buffer = new char[8192];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
            {
                int room = maxChars - text.Length;
                if (room > 0)
                {
                    text.Append(buffer, 0, Math.Min(read, room));
                }
            }
        }
        catch (IOException)
        {
            // the pipe was closed under the reader (process killed)
        }
        catch (ObjectDisposedException)
        {
            // the process object was disposed while the reader was draining after a kill
        }

        return text.ToString();
    }
}

/// <summary>
/// Calls, tokens and AI credits of the calls that reached the model, summed per service instance. A call that failed, timed out or was cancelled records
/// nothing: a cancelled call reports no usage, so its cost is only bounded by <c>MaxAiCredits</c>.
/// </summary>
public sealed class CopilotCliUsageMeter
{
    private readonly object _gate = new();
    private int _calls;
    private decimal _aiCredits;
    private long _promptTokens;
    private long _completionTokens;
    private decimal? _lastAiCredits;
    private string? _lastModel;

    /// <summary>Number of calls recorded: those that reached the model and returned an answer.</summary>
    public int Calls { get { lock (_gate) { return _calls; } } }

    /// <summary>Total AI credits of the recorded calls; a call without a usage file adds nothing.</summary>
    public decimal AiCredits { get { lock (_gate) { return _aiCredits; } } }

    /// <summary>Total input tokens of the recorded calls that reported them.</summary>
    public long PromptTokens { get { lock (_gate) { return _promptTokens; } } }

    /// <summary>Total output tokens of the recorded calls that reported them.</summary>
    public long CompletionTokens { get { lock (_gate) { return _completionTokens; } } }

    /// <summary>AI credits reported by the most recent successful call; null when none yet or when its usage file was missing.</summary>
    public decimal? LastAiCredits { get { lock (_gate) { return _lastAiCredits; } } }

    /// <summary>Model reported by the most recent successful call.</summary>
    public string? LastModel { get { lock (_gate) { return _lastModel; } } }

    internal void Record(CopilotCliReply reply)
    {
        lock (_gate)
        {
            _calls++;
            _aiCredits += reply.AiCredits ?? 0m;
            _promptTokens += reply.PromptTokens ?? 0;
            _completionTokens += reply.CompletionTokens ?? 0;
            _lastAiCredits = reply.AiCredits;
            _lastModel = reply.Model;
        }
    }
}
