using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AITaskAgent.ClaudeCode;

/// <summary>
/// <see cref="ILlmService"/> over Claude Code used as a program: every call runs <c>claude -p</c> (stream-json output by default) with the prompt on
/// stdin and reads the result. It exists for the case of a user with a Claude Code subscription and no API key: the HTTP call becomes an executable,
/// nothing else of the framework changes.
/// </summary>
/// <remarks>
/// <para>
/// <b>Conversation</b>: AITask owns it. By default each call sends the system prompt and the whole history it is given, and Claude Code keeps no session
/// (<c>--no-session-persistence</c>). Two options save a session: <see cref="SessionMode.Conversation"/> keeps one per conversation and resumes it
/// (<c>--resume</c>) sending only the new messages, and <see cref="MaxTurnsPolicy.ResumeForAnswer"/> saves one per call so that, when it is stopped for
/// <c>MaxTurns</c>, one resumed run can ask for the answer (that file is deleted when the call ends, unless <c>KeepSessions</c>).
/// </para>
/// <para>
/// <b>Tool modes</b> (<see cref="ToolMode"/>): <c>Native</c> (the default) lets Claude Code run its own tool loop inside the call (Read/Grep/Glob and the
/// MCP servers of the configuration); AITask sees the final text and the usage only, the framework tools of the request are not callable (see
/// <see cref="FrameworkToolsPolicy"/>) and no tool call is returned. <c>Tags</c> runs Claude Code without tools and carries the framework tools as text
/// tags that the provider returns as tool calls. <c>InProcess</c> serves them as native tools of one live process per turn (see below). Cost and turns
/// are bounded from outside: <c>--max-turns</c>, the per-attempt timeout, <c>--max-budget-usd</c> and the concurrency limit. The request may also carry
/// Claude Code hooks, which run on the interactive transport. Attachments travel as files that Claude Code reads (<see cref="AttachmentsMode"/>).
/// </para>
/// <para>
/// <b>Tools in process</b> (<see cref="ToolMode.InProcess"/>): the framework tools of the request are native tools of Claude Code served from this
/// process over the control protocol of the Agent SDK. A call of the model comes back as <see cref="LlmResponse.ToolCalls"/> while the process waits,
/// alive, for the framework's loop to run it and invoke the provider again with the result: one Claude Code process per turn, as many invocations as
/// rounds of framework calls (see <see cref="ClaudeCodeLiveTurns"/> and <c>docs/claude-code/MODO-EN-PROCESO.md</c>).
/// </para>
/// <para>
/// <b>Streaming</b>: <see cref="InvokeStreamingAsync"/> runs the same core as <see cref="InvokeAsync"/> with <c>--include-partial-messages</c> and
/// delivers the text while it arrives (<see cref="ClaudeCodeStreamSink"/>): live when Claude Code has no tools of its own in play (in
/// <see cref="ToolMode.Tags"/>, up to the first tool tag), by message otherwise (the narration before a call of Claude Code's own tools as
/// <see cref="LlmStreamChunk.IsThinking"/>, the answer in the final chunk). The deltas that are not thinking always add up to the
/// <see cref="LlmResponse.Content"/> <see cref="InvokeAsync"/> would return; the final chunk carries the rest, the usage and the tool calls. A failure
/// before any text went out is retried as in <see cref="InvokeAsync"/>; after, it is thrown as the typed <see cref="LlmProviderException"/>.
/// <c>OutputMode: Json</c> prints no deltas: one chunk at the end, with a warning. See <c>docs/claude-code/STREAMING.md</c>.
/// </para>
/// <para>
/// <b>Failures</b> come back as <see cref="LlmResult.Failure"/> carrying a <see cref="LlmProviderException"/> whose message
/// starts with <c>[claude-code:kind]</c>; quota exhaustion is never retriable and blocks further calls for a cool-down.
/// </para>
/// </remarks>
public partial class ClaudeCodeLlmService : ILlmService
{
    /// <summary>The provider name, <c>claude-code</c>, under which the service is registered and resolved.</summary>
    public const string ServiceName = "claude-code";

    /// <summary>Key of <c>ConversationContext.Metadata</c> where <see cref="SessionMode.Conversation"/> keeps the session of the conversation (a string).</summary>
    public const string SessionMetadataKey = "claude-code.session";

    private readonly ILogger _logger;
    private readonly ClaudeCodeGateRegistry _gates;
    private readonly ConcurrentDictionary<string, int> _contextByModel = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _warnedToolSets = new();
    // One entry per session with a call running or waiting; an entry leaves the table when its last user releases it, so it cannot grow without bound.
    private readonly Dictionary<string, SessionLock> _sessionLocks = new(StringComparer.Ordinal);

    private sealed class SessionLock
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }
    private readonly Func<string, string?> _getEnvironmentVariable;

    /// <summary>Creates the service with a typed logger.</summary>
    /// <param name="logger">The logger of the calls.</param>
    public ClaudeCodeLlmService(ILogger<ClaudeCodeLlmService> logger)
        : this((ILogger)logger)
    {
    }

    /// <summary>Creates the service for a subclass. Without a logger nothing is logged.</summary>
    /// <param name="logger">The logger of the calls; null for none.</param>
    protected ClaudeCodeLlmService(ILogger? logger = null)
        : this(logger, null, null)
    {
    }

    internal ClaudeCodeLlmService(ILogger? logger, ClaudeCodeGateRegistry? gates, Func<string, string?>? getEnvironmentVariable)
    {
        _logger = logger ?? NullLogger.Instance;
        _gates = gates ?? ClaudeCodeGateRegistry.Shared;
        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
    }

    /// <inheritdoc />
    public virtual string Name => ServiceName;

    /// <summary>
    /// What a profile's <c>Model</c> can be without typing a full model id: the aliases of the Claude Code program
    /// (<c>haiku</c>, <c>opus</c>, <c>sonnet</c>), each resolved by the installed program to the latest model of that family.
    /// </summary>
    public static IReadOnlyList<LlmModelInfo> BuiltinModels => ClaudeCodeProviderSchema.Models;

    /// <summary>
    /// The properties of a <c>claude-code</c> provider: <c>BaseUrl</c> is optional (the path of the executable; by default
    /// <c>claude</c>, looked up in PATH), there is no API key, and the options are the ones <see cref="ClaudeCodeSettings.From"/>
    /// reads. The typed sampling properties (Temperature, TopP, Stop) are not there: Claude Code takes none of them.
    /// </summary>
    public virtual LlmProviderDescription Describe() => new(ClaudeCodeProviderSchema.Build(), CanListModels: true, AllowsCustomModel: true);

    /// <summary>
    /// <see cref="BuiltinModels"/>, as <see cref="LlmModelList.SourceBuiltin"/>: there is nothing to ask, so neither the
    /// executable nor any other value of the request is read and nothing is launched.
    /// </summary>
    public virtual Task<LlmModelList> ListModelsAsync(LlmModelListRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(new LlmModelList(BuiltinModels, LlmModelList.SourceBuiltin));

    /// <summary>Calls, turns and tokens of everything this instance ran (the quota a run consumed).</summary>
    public ClaudeCodeUsageMeter Meter { get; } = new();

    /// <inheritdoc />
    public int EstimateTokenCount(string text) => (int)Math.Ceiling(text.Length / 4.0);

    /// <summary>
    /// The context window last recorded for the model: each request stores its <c>ContextTokens</c> option (default
    /// <see cref="ClaudeCodeSettings.DefaultContextTokens"/>) when it starts, and an answer that reports the model's context window replaces it.
    /// Before any call for the model (or with no model given) it is the constant <see cref="ClaudeCodeSettings.DefaultContextTokens"/> (200,000).
    /// </summary>
    public int GetMaxContextTokens(string? model = null) =>
        model != null && _contextByModel.TryGetValue(model, out var ctx) ? ctx : ClaudeCodeSettings.DefaultContextTokens;

    /// <inheritdoc />
    public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default) =>
        InvokeCoreAsync(request, null, cancellationToken);

    /// <summary>
    /// The one core of a call: settings, session by conversation, live turn, hooks, attachments, retries, gate, quota and interpretation. With
    /// <paramref name="sink"/> (<see cref="InvokeStreamingAsync"/>) the same call also hands the deltas of the stream to it.
    /// </summary>
    private async Task<LlmResult> InvokeCoreAsync(LlmRequest request, ClaudeCodeStreamSink? sink, CancellationToken cancellationToken)
    {
        ClaudeCodeSettings settings;
        ClaudeCodePrompt.Built built;
        try
        {
            settings = ClaudeCodeSettings.From(request);
            built = ClaudeCodePrompt.Build(request, settings);
        }
        catch (ArgumentException ex)
        {
            return Fail(ClaudeCodeErrorKind.InvalidSettings, ex.Message, retriable: false);
        }
        catch (NotSupportedException ex)
        {
            return Fail(ClaudeCodeErrorKind.NotSupported, ex.Message, retriable: false);
        }

        if (!string.IsNullOrEmpty(request.Model))
            _contextByModel[request.Model] = settings.ContextTokens;

        if (sink != null)
        {
            if (settings.Output == OutputMode.Json)
            {
                if (_warnedToolSets.TryAdd("stream:json", true))
                    _logger.LogWarning("The profile streams (UseStreaming) and OutputMode is Json: Claude Code prints only the final result, so the answer arrives as one chunk at the end. Use OutputMode Stream to receive the text while it is written.");
                sink = null;
            }
            else
            {
                settings.PartialMessages = true;
            }
        }

        if (built.Attachments is { } attachments && ClaudeCodeCommand.NeedsReadTool(settings) && _logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation(
                "claude-code: the call carries {Count} attachment(s) that Claude Code reads by path; the Read tool is enabled for this call although Tools [{Tools}] does not have it{Tags} (the attachments folder is added with --add-dir).",
                attachments.Count, string.Join(",", settings.Tools),
                settings.ToolMode == ToolMode.Tags ? ", the one exception to ToolMode Tags running without tools" : "");

        if (settings.Isolation is IsolationMode.Safe or IsolationMode.None && settings.HasFileTools(built.Attachments != null) && _warnedToolSets.TryAdd("isolation:" + settings.Isolation, true))
            _logger.LogWarning(
                "Isolation is {Isolation} and the call has Claude Code file tools: Read, Grep and Glob can reach folders outside the working directory and AddDirs (the user's own permanent permission rules apply, measured with 2.1.325). Use Isolation Restricted or Auto to confine them.",
                settings.Isolation);

        if (settings.ToolMode == ToolMode.Tags && settings.IgnoredInTagsMode.Count > 0 && _warnedToolSets.TryAdd("tags:" + string.Join(",", settings.IgnoredInTagsMode), true))
            _logger.LogWarning(
                "ToolMode is Tags: the options of the native tool loop ({Ignored}) are ignored; Claude Code runs without tools and the tools of the request travel as text.",
                string.Join(", ", settings.IgnoredInTagsMode));

        if (settings.OutputForcedToStream && _warnedToolSets.TryAdd(settings.ToolMode == ToolMode.InProcess ? "inprocess:output" : "hooks:output", true))
            _logger.LogWarning("{What} needs OutputMode Stream (the control protocol travels on it): OutputMode Json is ignored.",
                settings.ToolMode == ToolMode.InProcess ? "ToolMode InProcess" : "A call with Claude Code hooks");

        if (settings.HasHooks && settings.ToolMode == ToolMode.Tags && ClaudeCodeHooks.From(request) is { } tagHooks
            && ClaudeCodeHookDispatcher.HasToolHooks(tagHooks) && _warnedToolSets.TryAdd("tags:hooks", true))
            _logger.LogWarning("ToolMode is Tags: Claude Code runs without tools, so the tool hooks of the request (PreToolUse, PostToolUse...) never fire; the other hooks do.");

        if (settings.OnMaxTurnsIgnored && _warnedToolSets.TryAdd("onmaxturns", true))
            _logger.LogWarning(
                "{Option} is ResumeForAnswer, which needs OutputMode Stream and ToolMode Native (not Tags nor InProcess): it is ignored and a stop for MaxTurns fails the call.",
                ClaudeCodeSettings.OnMaxTurnsKey);

        if (built.HadFrameworkTools && settings.ToolMode == ToolMode.Native)
        {
            var names = string.Join(", ", request.Tools!.Select(t => t.Name).Order(StringComparer.Ordinal));
            if (settings.FrameworkTools == FrameworkToolsPolicy.Reject)
                return Fail(ClaudeCodeErrorKind.NotSupported,
                    $"The request carries framework tools ({names}) and the claude-code provider cannot call them: Claude Code runs its own tool loop. " +
                    $"Give the profile a provider with a tool loop, drop the tools from the step, or set {ClaudeCodeSettings.FrameworkToolsKey} to Warn or Ignore.",
                    retriable: false);
            if (settings.FrameworkTools == FrameworkToolsPolicy.Warn && _warnedToolSets.TryAdd(names, true))
                _logger.LogWarning(
                    "The request carries framework tools ({Tools}) that the claude-code provider ignores: Claude Code uses its own tools and the MCP servers of the configuration. Expose them through McpServers if the step needs them.",
                    names);
        }

        // A live turn of ToolMode InProcess waits for this invocation: the results go to it when the conversation continues it; otherwise it is stopped.
        if (request.Conversation.Metadata.GetValueOrDefault(LiveTurnMetadataKey) is string liveKey
            && await TryContinueTurnAsync(liveKey, settings, built, request, sink, cancellationToken) is { } continued)
            return continued;

        if (settings.ToolMode == ToolMode.InProcess)
            return await StartTurnAsync(settings, built, request, sink, cancellationToken);

        // One call at a time per session: the decision reads the state the previous call writes.
        string? lockedId = null;
        try
        {
            ClaudeCodeSessionRun? session = null;
            if (settings.Session == SessionMode.Conversation && built.Turns != null)
            {
                SweepOldSessions(settings);
                if (ClaudeCodeSessionState.Parse(request.Conversation.Metadata.GetValueOrDefault(SessionMetadataKey)) is { } known)
                {
                    await EnterSessionAsync(known.Id, cancellationToken);
                    lockedId = known.Id;
                }

                // Read again once the lock is held: the call ahead may have just written it.
                var state = ClaudeCodeSessionState.Parse(request.Conversation.Metadata.GetValueOrDefault(SessionMetadataKey));
                session = ClaudeCodeSessionRun.Decide(state, built, settings.ToolMode == ToolMode.Tags, _logger);
            }

            var result = await RunWithRetriesAsync(settings, built, request, session, sink, cancellationToken);
            if (session != null)
            {
                if (result.IsSuccess)
                    request.Conversation.Metadata[SessionMetadataKey] = session.NextState().Serialize();
                // Also after a failure: the call may have left the file of a new session nobody will resume, which only the sweep can delete.
                RecordSession(settings, session.Id);
            }

            return settings.ToolMode == ToolMode.Tags && built.HadFrameworkTools && result.IsSuccess
                ? await ResolveTagsAsync(result, settings, built, request, sink, cancellationToken)
                : result;
        }
        finally
        {
            if (lockedId != null)
                ExitSession(lockedId);
        }
    }

    private async Task EnterSessionAsync(string id, CancellationToken cancellationToken)
    {
        SessionLock entry;
        lock (_sessionLocks)
        {
            if (!_sessionLocks.TryGetValue(id, out entry!))
                _sessionLocks[id] = entry = new SessionLock();
            entry.Users++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken);
        }
        catch
        {
            Leave(id, entry);
            throw;
        }
    }

    private void ExitSession(string id)
    {
        SessionLock? entry;
        lock (_sessionLocks)
            _sessionLocks.TryGetValue(id, out entry);
        if (entry == null)
            return;
        entry.Semaphore.Release();
        Leave(id, entry);
    }

    private void Leave(string id, SessionLock entry)
    {
        lock (_sessionLocks)
            if (--entry.Users == 0)
                _sessionLocks.Remove(id);
    }

    private Dictionary<string, string> SessionEnvironment(ClaudeCodeSettings settings)
    {
        var environment = new Dictionary<string, string>(settings.Env, StringComparer.OrdinalIgnoreCase);
        if (!environment.ContainsKey("CLAUDE_CONFIG_DIR") && _getEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } dir)
            environment["CLAUDE_CONFIG_DIR"] = dir;
        return environment;
    }

    /// <summary>Adds the session to the index of the sessions this service created (the only ones the retention sweep deletes). Never throws.</summary>
    private void RecordSession(ClaudeCodeSettings settings, string id)
    {
        if (settings.SessionRetentionHours <= 0)
            return;
        new ClaudeCodeSessionIndex(ClaudeCodeSessionIndex.TempRoot(settings.TempDirectory), _logger)
            .Touch(id, SessionEnvironment(settings).GetValueOrDefault("CLAUDE_CONFIG_DIR"));
    }

    private void SweepOldSessions(ClaudeCodeSettings settings)
    {
        try
        {
            new ClaudeCodeSessionIndex(ClaudeCodeSessionIndex.TempRoot(settings.TempDirectory), _logger)
                .SweepIfDue(TimeSpan.FromHours(settings.SessionRetentionHours), SessionEnvironment(settings));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "claude-code: the sweep of old sessions failed.");
        }
    }

    /// <summary>The executable a gate is for: the resolved path, so <c>claude</c> and its absolute path share limit and cool-down; the text as given when it cannot be resolved.</summary>
    private string GateKey(string cliPath)
    {
        try
        {
            return Path.GetFullPath(ClaudeCodeExecutable.Resolve(cliPath, _getEnvironmentVariable));
        }
        catch (Exception ex) when (ex is FileNotFoundException or ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return cliPath;
        }
    }

    /// <summary>
    /// How the text of an attempt streams (<see cref="ClaudeCodeStreamPlan"/>): by message when Claude Code has tools of its own in play (built-in tools,
    /// MCP servers, the Read of the attachments) or, in process, refuses the framework calls; live otherwise.
    /// </summary>
    internal static ClaudeCodeStreamPlan StreamPlan(ClaudeCodeSettings settings, bool hasAttachments, bool tagsWithTools, bool refusing)
    {
        var ownTools = settings.Tools.Count > 0 || hasAttachments || settings.McpServers.Count > 0 || !string.IsNullOrWhiteSpace(settings.McpConfig);
        var inProcess = settings.ToolMode == ToolMode.InProcess;
        return new ClaudeCodeStreamPlan(
            PerMessage: ownTools || (inProcess && refusing),
            Tags: tagsWithTools,
            FrameworkToolPrefix: inProcess && !refusing ? settings.InProcessToolPrefix : null);
    }

    private async Task<LlmResult> RunWithRetriesAsync(
        ClaudeCodeSettings settings, ClaudeCodePrompt.Built built, LlmRequest request, ClaudeCodeSessionRun? session, ClaudeCodeStreamSink? sink, CancellationToken cancellationToken)
    {
        var gate = _gates.For(GateKey(settings.CliPath), settings.MaxConcurrentRequests);
        var delay = settings.RetryInitialDelay;
        for (var attempt = 1; ; attempt++)
        {
            if (gate.QuotaBlock() is { } blocked)
                return blocked;

            LlmResult result;
            using (await gate.EnterAsync(cancellationToken))
            {
                // Entering may have waited behind a call that exhausted the quota.
                result = gate.QuotaBlock() ?? await AttemptAsync(settings, built, request, gate, session, sink, cancellationToken);
            }

            // A timeout is retriable for the framework, but not here: the run that was stopped already spent quota and the same
            // prompt would most likely spend it again. Once streamed text reached the caller, a new attempt would repeat it.
            if (result.IsSuccess || !result.IsRetriable || attempt >= settings.RetryMaxAttempts
                || result.Error?.Data["ClaudeCodeErrorKind"] as string == nameof(ClaudeCodeErrorKind.Timeout)
                || sink is { HasEmittedContent: true })
                return result;

            _logger.LogWarning("claude-code attempt {Attempt}/{Max} failed for model {Model}, retrying in {Delay} ms: {Reason}",
                attempt, settings.RetryMaxAttempts, request.Model, (int)delay.TotalMilliseconds, result.Error?.Message);
            await Task.Delay(delay, cancellationToken);
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, settings.RetryMaxDelay.TotalMilliseconds));
        }
    }

    /// <summary>
    /// <see cref="ToolMode.Tags"/>: reads the tool tags of the reply and returns them as tool calls. A reply with tags it cannot read is a warning and
    /// one more call that carries the problem; if the second reply is still not readable the calls that did parse are kept (or, with none, the text is the
    /// answer) and the problem is a warning again: a model that mangles a tag must not stop a run. When streaming and the text before the first tag
    /// already reached the caller (<paramref name="sink"/>), there is no second call: the first reply is used as if the second had failed.
    /// </summary>
    private async Task<LlmResult> ResolveTagsAsync(
        LlmResult first, ClaudeCodeSettings settings, ClaudeCodePrompt.Built built, LlmRequest request, ClaudeCodeStreamSink? sink, CancellationToken cancellationToken)
    {
        var parsed = ClaudeCodeToolTags.Parse(first.Content, request.Tools!);
        var result = first;
        if (parsed.Problems.Count > 0 && sink is { HasEmittedContent: true })
        {
            _logger.LogWarning(
                "claude-code (tags): the reply has tool tags that cannot be read ({Problems}) and its text before the first tag was already streamed; no second call (it would repeat that text), using what could be read.",
                string.Join("; ", parsed.Problems));
        }
        else if (parsed.Problems.Count > 0)
        {
            _logger.LogWarning("claude-code (tags): the reply has tool tags that cannot be read ({Problems}); asking once more.", string.Join("; ", parsed.Problems));
            // The session holds the reply that could not be read, not the one the framework will keep: it is dropped, the retry runs without session and the next call starts a new one.
            if (settings.Session == SessionMode.Conversation)
            {
                request.Conversation.Metadata.Remove(SessionMetadataKey);
                _logger.LogDebug("claude-code (tags): the session of the conversation is dropped because the first reply was not readable.");
            }

            var retryBuilt = built with { Prompt = ClaudeCodePrompt.WithRejectedTurn(built.Prompt, first.Content, ClaudeCodeToolTags.Correction(parsed.Problems)) };
            var second = await RunWithRetriesAsync(settings, retryBuilt, request, null, sink, cancellationToken);
            if (second.IsSuccess)
            {
                var again = ClaudeCodeToolTags.Parse(second.Content, request.Tools!);
                if (again.Problems.Count > 0)
                    _logger.LogWarning("claude-code (tags): the second reply still has tags that cannot be read ({Problems}); using what could be read.", string.Join("; ", again.Problems));
                // Keep the best of the two: the second reply unless it read fewer calls than the first and still had problems.
                if (again.Problems.Count == 0 || again.Calls.Count >= parsed.Calls.Count)
                    parsed = again;
                result = Merge(first, second);
            }
            else
            {
                _logger.LogWarning("claude-code (tags): the second call failed ({Error}); using what could be read of the first reply.", second.Error?.Message);
            }
        }

        var response = new LlmResponse
        {
            Content = parsed.Calls.Count > 0 ? parsed.Text : (parsed.Problems.Count > 0 ? result.Content.Trim() : parsed.Text),
            ToolCalls = parsed.Calls.Count > 0 ? [.. parsed.Calls] : null,
            FinishReason = parsed.Calls.Count > 0 ? FinishReason.ToolCalls : result.Candidates[0].FinishReason,
            RawFinishReason = result.Candidates[0].RawFinishReason
        };
        return LlmResult.Success(
            [response],
            tokensUsed: result.TokensUsed,
            promptTokens: result.PromptTokens,
            completionTokens: result.CompletionTokens,
            costUsd: result.CostUsd,
            model: result.Model,
            nativeResponse: result.NativeResponse,
            cachedPromptTokens: result.CachedPromptTokens);
    }

    /// <summary>The content of the later call with the usage of both: the quota both spent is what the caller sees.</summary>
    private static LlmResult Merge(LlmResult first, LlmResult second)
    {
        static int? Sum(int? a, int? b) => a == null && b == null ? null : (a ?? 0) + (b ?? 0);
        return LlmResult.Success(
            [second.Candidates[0]],
            tokensUsed: Sum(first.TokensUsed, second.TokensUsed),
            promptTokens: Sum(first.PromptTokens, second.PromptTokens),
            completionTokens: Sum(first.CompletionTokens, second.CompletionTokens),
            costUsd: first.CostUsd == null && second.CostUsd == null ? null : (first.CostUsd ?? 0) + (second.CostUsd ?? 0),
            model: second.Model ?? first.Model,
            nativeResponse: second.NativeResponse,
            cachedPromptTokens: Sum(first.CachedPromptTokens, second.CachedPromptTokens));
    }

    private async Task<LlmResult> AttemptAsync(
        ClaudeCodeSettings settings, ClaudeCodePrompt.Built built, LlmRequest request, ClaudeCodeGate gate, ClaudeCodeSessionRun? session, ClaudeCodeStreamSink? sink,
        CancellationToken cancellationToken)
    {
        // A session by conversation keeps its file (the next call resumes it); only ResumeForAnswer alone cleans up after itself.
        var sessionId = session?.Id ?? (settings.OnMaxTurns == MaxTurnsPolicy.ResumeForAnswer ? Guid.NewGuid().ToString() : null);
        Dictionary<string, string>? sessionEnvironment = null;
        try
        {
            if (TryBuild(settings, built, request, sessionId, resume: session?.Resumed ?? false, out var failure, session?.Resumed == true ? session.Prompt : null,
                    session?.Resumed == true ? session.SentTurns : null) is not { } command)
                return failure!;

            using (command)
            {
                sessionEnvironment = sessionId == null ? null : new Dictionary<string, string>(command.Environment, StringComparer.OrdinalIgnoreCase);
                if (_logger.IsEnabled(LogLevel.Information))
                    _logger.LogInformation(
                        "Invoking claude-code model {Model}: prompt {PromptChars} chars, system {SystemChars} chars, tools [{Tools}], mcp [{Mcp}], in-process tools {InProcessTools}, hooks {Hooks}, commands {Commands}, isolation {Isolation}, max turns {MaxTurns} (on max turns {OnMaxTurns}), prompt cache {PromptCache}, session {Session}",
                        settings.Model, (session?.Resumed == true ? session.Prompt : built.Prompt).Length, built.System.Length, string.Join(",", settings.Tools),
                        string.Join(",", settings.McpServers.Keys),
                        "none",
                        ClaudeCodeHooks.From(request)?.Hooks.Count ?? 0,
                        settings.AllowedCommands.Count, settings.EffectiveIsolationFor(built.Attachments != null),
                        settings.MaxTurns > 0 ? settings.MaxTurns.ToString(System.Globalization.CultureInfo.InvariantCulture) : "no cap",
                        settings.OnMaxTurns, command.PromptCacheApplied,
                        session == null ? "none" : $"{(session.Resumed ? "resumed" : "new")} {session.Id} ({session.Sent} messages sent)");
                if (settings.TracePrompt && _logger.IsEnabled(LogLevel.Trace))
                    _logger.LogTrace("claude-code prompt:\n[system]: {System}\n---\n{Prompt}", built.System, session?.Resumed == true ? session.Prompt : built.Prompt);

                var observer = request.Conversation?.Metadata.GetValueOrDefault(ClaudeCodeActivity.ObserverKey) as IClaudeCodeActivityObserver;
                var monitor = settings.Output == OutputMode.Stream ? new ClaudeCodeStreamMonitor(settings, observer) { Stream = sink } : null;
                sink?.Begin(StreamPlan(settings, built.Attachments != null, settings.ToolMode == ToolMode.Tags && built.HadFrameworkTools, refusing: false));
                var (outcome, startFailure) = await RunAsync(command, settings, monitor, HookDispatcher(request), cancellationToken);
                if (startFailure != null)
                    return startFailure;

                // Not a retry of RetryMaxAttempts: the call never reached the model.
                if (session is { Resumed: true } && !outcome!.Aborted && !outcome.TimedOut && SessionIsMissing(outcome, monitor))
                {
                    _logger.LogWarning("claude-code: the session {SessionId} of the conversation does not exist (deleted, or saved on another machine); starting a new one with the whole history.", session.Id);
                    session.RestartAsNew();
                    return await AttemptAsync(settings, built, request, gate, session, sink, cancellationToken);
                }

                // Never after streamed content (it only goes out live when Claude Code has no tools, so a stop for MaxTurns has none): the answer of
                // the resumed run would not continue it.
                if (sessionId != null && monitor != null && StoppedForMaxTurns(outcome!, monitor) && sink is not { HasEmittedContent: true })
                    return await ResumeForAnswerAsync(settings, built, request, gate, sessionId, session, outcome!, monitor, monitor.ObserverFailure == null ? observer : null, sink,
                        cancellationToken);

                return Interpret(outcome!, monitor, settings, request, gate, session, session?.Resumed ?? false);
            }
        }
        finally
        {
            if (sessionId != null && session == null)
                CleanUpSession(sessionId, sessionEnvironment, settings);
        }
    }

    /// <summary>Whether a resumed run failed because the CLI has no such session (the file was deleted, or it was saved on another machine).</summary>
    /// <remarks>
    /// Texts of 2.1.325, read from the binary (not from a real call): <c>No conversation found with session ID: {id}</c> when the id is unknown,
    /// and <c>Failed to resume session: {reason}</c> when the session exists but cannot be loaded; both leave a new session as the only way on.
    /// </remarks>
    private static bool SessionIsMissing(ProcessOutcome outcome, ClaudeCodeStreamMonitor? monitor) =>
        outcome.ExitCode != 0
        && ((monitor?.ResultLine ?? outcome.StandardOutput) + " " + outcome.StandardError) is var text
        && (text.Contains("No conversation found", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Failed to resume session", StringComparison.OrdinalIgnoreCase));

    private ClaudeCodeCommand? TryBuild(
        ClaudeCodeSettings settings, ClaudeCodePrompt.Built built, LlmRequest request, string? sessionId, bool resume, out LlmResult? failure, string? resumeStdin = null,
        IReadOnlyList<Message>? sentTurns = null)
    {
        failure = null;
        try
        {
            return ClaudeCodeCommand.Build(settings, built, request.MaxTokens, _getEnvironmentVariable, sessionId, resume, resumeStdin, sentTurns, _logger);
        }
        catch (FileNotFoundException ex)
        {
            failure = Fail(ClaudeCodeErrorKind.CliNotFound, ex.Message, retriable: false, ex);
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException)
        {
            failure = Fail(ClaudeCodeErrorKind.InvalidSettings, ex.Message, retriable: false, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failure = Fail(ClaudeCodeErrorKind.StartFailed, $"Could not prepare the call (temp files): {ex.Message}", retriable: false, ex);
        }

        return null;
    }

    /// <summary>The hooks of one run (a new dispatcher per process: the callback ids are the run's); null when the request carries none.</summary>
    private ClaudeCodeHookDispatcher? HookDispatcher(LlmRequest request) =>
        ClaudeCodeHooks.From(request) is { } hooks ? new ClaudeCodeHookDispatcher(hooks, _logger) : null;

    private async Task<(ProcessOutcome? Outcome, LlmResult? StartFailure)> RunAsync(
        ClaudeCodeCommand command, ClaudeCodeSettings settings, ClaudeCodeStreamMonitor? monitor, ClaudeCodeHookDispatcher? hooks, CancellationToken cancellationToken)
    {
        ProcessOutcome outcome;
        try
        {
            outcome = hooks == null
                ? await ClaudeCodeProcessRunner.RunAsync(command, settings.Timeout, cancellationToken, monitor == null ? null : monitor.OnLine)
                : await ClaudeCodeProcessRunner.RunInteractiveAsync(command, settings.Timeout, cancellationToken, monitor == null ? null : monitor.OnLine, hooks, _logger);
        }
        catch (ProcessStartFailedException ex)
        {
            Meter.RecordFailure(TimeSpan.Zero);
            return (null, Fail(ClaudeCodeErrorKind.StartFailed, ex.Message, retriable: false, ex));
        }

        if (monitor?.ObserverFailure is { } failure)
            _logger.LogWarning("claude-code: the activity observer threw and was dropped for this call: {Failure}", failure);
        if (hooks != null)
            _logger.LogInformation("claude-code (hooks): {Calls} hook callback(s) answered ({Failures} with no opinion after a failure or a time-out).",
                hooks.Calls, hooks.Failures);
        return (outcome, null);
    }

    /// <summary>
    /// Whether the run ended for MaxTurns: stopped by the monitor, or by the CLI's own <c>--max-turns</c> (a <c>result</c> with subtype
    /// <c>error_max_turns</c>; which of the two counts first depends on how the CLI counts turns). Either way the session is on disk and can be resumed.
    /// </summary>
    private static bool StoppedForMaxTurns(ProcessOutcome outcome, ClaudeCodeStreamMonitor monitor)
    {
        if (outcome.Aborted)
            return monitor.Abort == StreamAbort.MaxTurns;
        if (outcome.TimedOut || monitor.ResultLine == null)
            return false;
        try
        {
            return ClaudeCodeReply.Parse(monitor.ResultLine).Subtype == "error_max_turns";
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// <see cref="MaxTurnsPolicy.ResumeForAnswer"/>: the run stopped for MaxTurns (by the monitor, which prints no result, or by the CLI's
    /// <c>error_max_turns</c>, whose cost is not added either), so its usage is the one the stream showed; one
    /// <c>--resume</c> run with the same arguments (same tools: otherwise the cached prefix is not read back) asks for the answer, under a small cap
    /// of its own. It runs in the slot the call already holds, after checking the quota cool-down like any call.
    /// </summary>
    private async Task<LlmResult> ResumeForAnswerAsync(
        ClaudeCodeSettings settings, ClaudeCodePrompt.Built built, LlmRequest request, ClaudeCodeGate gate, string sessionId, ClaudeCodeSessionRun? session,
        ProcessOutcome stopped, ClaudeCodeStreamMonitor stoppedMonitor, IClaudeCodeActivityObserver? observer, ClaudeCodeStreamSink? sink,
        CancellationToken cancellationToken)
    {
        var cut = stoppedMonitor.StreamUsage;
        if (stoppedMonitor.RateLimit is { } rateLimit)
            Meter.RecordRateLimit(rateLimit);
        Meter.Record(stoppedMonitor.LastModel ?? request.Model, cut, null, stoppedMonitor.AssistantMessages, stopped.Elapsed, stoppedMonitor.ToolCallCount);
        _logger.LogWarning("claude-code: {Detail} Resuming the session once to ask for the answer with what was already read.",
            stoppedMonitor.AbortDetail ?? $"Claude Code stopped at its own --max-turns {settings.MaxTurns} (error_max_turns) after {stoppedMonitor.AssistantMessages} model round trips.");

        if (gate.QuotaBlock() is { } blocked)
            return blocked;

        if (TryBuild(settings, built, request, sessionId, resume: true, out var failure) is not { } command)
            return failure!;

        using (command)
        {
            var monitor = new ClaudeCodeStreamMonitor(settings, observer, ClaudeCodeSettings.ResumeMaxTurns) { Stream = sink };
            sink?.Begin(StreamPlan(settings, built.Attachments != null, tagsWithTools: false, refusing: false));
            // A new process: the hooks are registered again.
            var (outcome, startFailure) = await RunAsync(command, settings, monitor, HookDispatcher(request), cancellationToken);
            if (startFailure != null)
                return startFailure;

            var result = Interpret(outcome!, monitor, settings, request, gate, session, resumedRun: true);
            if (!result.IsSuccess)
                return result;

            // 2.1.325: the result of a resumed run accumulates the cost of the earlier RESUMED runs of the session, not of a run that was killed,
            // so the cost here is the resumed run's alone: the stopped run spent quota that has no reported price.
            _logger.LogInformation(
                "claude-code: answer obtained by resuming after MaxTurns. Tokens include the stopped run (prompt {Prompt}, output {Output}); the list cost {Cost} USD is the resumed run's only (the stopped run reports none) and understates the call.",
                cut.Prompt, cut.Output, result.CostUsd);
            return LlmResult.Success(
                [result.Candidates[0]],
                tokensUsed: (result.TokensUsed ?? 0) + cut.Total,
                promptTokens: (result.PromptTokens ?? 0) + cut.Prompt,
                completionTokens: (result.CompletionTokens ?? 0) + cut.Output,
                costUsd: result.CostUsd,
                model: result.Model,
                nativeResponse: result.NativeResponse,
                cachedPromptTokens: (result.CachedPromptTokens ?? 0) + cut.CacheRead);
        }
    }

    private void CleanUpSession(string sessionId, Dictionary<string, string>? environment, ClaudeCodeSettings settings)
    {
        if (settings.KeepSessions)
        {
            _logger.LogDebug("claude-code: session {SessionId} kept on disk (KeepSessions).", sessionId);
            return;
        }

        foreach (var problem in ClaudeCodeSessionFiles.Delete(sessionId, environment ?? new Dictionary<string, string>()))
            _logger.LogDebug("claude-code: could not delete the session file of {SessionId}: {Problem}", sessionId, problem);
    }

    /// <summary>
    /// Maps the outcome of a run. In a resumed run of a session (<paramref name="resumedRun"/>) the cost the CLI reports is cumulative over the
    /// session: the cost of this call is the difference with what the session had reported, never negative. For the last invocation of a live turn
    /// (<paramref name="turn"/>) the tokens are what the <c>result</c> adds to what the earlier invocations reported, and the meter records the whole turn.
    /// </summary>
    private LlmResult Interpret(ProcessOutcome outcome, ClaudeCodeStreamMonitor? monitor, ClaudeCodeSettings settings, LlmRequest request, ClaudeCodeGate gate,
        ClaudeCodeSessionRun? session = null, bool resumedRun = false, ClaudeCodeLiveTurn? turn = null)
    {
        var server = turn?.Server;
        if (monitor?.RateLimit is { } rateLimit)
        {
            Meter.RecordRateLimit(rateLimit);
            if (rateLimit.Status.Equals("allowed_warning", StringComparison.OrdinalIgnoreCase))
                _logger.LogWarning("claude-code: the subscription reports {RateLimit}", rateLimit);
        }

        if (outcome.HooksProblem is { } hooksProblem)
        {
            Meter.RecordFailure(outcome.Elapsed);
            return Fail(ClaudeCodeErrorKind.HooksNotApplied,
                $"{hooksProblem} The call was stopped before the prompt: it would have run without the hooks the host set.", retriable: false);
        }

        if (outcome.Aborted && server?.Runaway == true)
        {
            Meter.RecordFailure(outcome.Elapsed);
            return Fail(ClaudeCodeErrorKind.MaxTurns,
                $"The model kept calling framework tools after being told that no more are allowed ({server.Refused} calls refused, the cap is {ClaudeCodeInProcessServer.MaxRefusedCalls}); the call was stopped without an answer.",
                retriable: false);
        }

        if (outcome.Aborted && monitor != null)
        {
            Meter.RecordFailure(outcome.Elapsed);
            var detail = monitor.AbortDetail ?? "The call was stopped.";
            return monitor.Abort switch
            {
                StreamAbort.McpUnavailable => Fail(ClaudeCodeErrorKind.McpUnavailable, detail, retriable: false),
                StreamAbort.MaxTurns => Fail(ClaudeCodeErrorKind.MaxTurns, detail, retriable: false),
                _ => FailWithKind(ClaudeCodeErrorKind.QuotaExhausted, detail, retriable: false, gate, settings)
            };
        }

        if (outcome.TimedOut)
        {
            Meter.RecordFailure(outcome.Elapsed);
            var seconds = settings.Timeout?.TotalSeconds ?? 0;
            return Fail(ClaudeCodeErrorKind.Timeout,
                FormattableString.Invariant($"Claude Code did not finish within {seconds:0.###} s (RequestTimeoutSeconds) and was stopped. A run it did not finish still counts against the quota."),
                retriable: true);
        }

        ClaudeCodeReply? reply = null;
        string? parseProblem = null;
        try
        {
            reply = ClaudeCodeReply.Parse(monitor?.ResultLine ?? outcome.StandardOutput);
        }
        catch (FormatException ex)
        {
            parseProblem = ex.Message;
        }

        if (reply is { } r && (r.IsError || r.Subtype?.StartsWith("error", StringComparison.Ordinal) == true))
        {
            Meter.RecordFailure(outcome.Elapsed);
            var detail = string.IsNullOrWhiteSpace(r.Text) ? $"subtype {r.Subtype ?? "unknown"}" : ClaudeCodeReply.Shorten(r.Text, 600);
            var (kind, retriable) = ClaudeCodeErrors.Classify(r.Text, r.Subtype, r.ApiErrorStatus);
            return FailWithKind(kind, $"{detail} (subtype {r.Subtype ?? "n/a"}, turns {r.NumTurns?.ToString() ?? "n/a"}, exit code {outcome.ExitCode})", retriable, gate, settings);
        }

        if (outcome.ExitCode != 0 || reply == null)
        {
            Meter.RecordFailure(outcome.Elapsed);
            var stderr = ClaudeCodeReply.Shorten(outcome.StandardError, 600);
            if (outcome.ExitCode != 0)
            {
                // Not the whole stdout: in Stream it carries the files the model read and the rate_limit_event lines, whose text is not the failure.
                var (kind, retriable) = ClaudeCodeErrors.Classify(outcome.StandardError + " " + ClaudeCodeErrors.PertinentOutput(outcome.StandardOutput));
                return FailWithKind(
                    kind == ClaudeCodeErrorKind.Error ? ClaudeCodeErrorKind.ExitCode : kind,
                    $"claude exited with code {outcome.ExitCode}: {(stderr.Length > 0 ? stderr : ClaudeCodeReply.Shorten(outcome.StandardOutput, 300))}",
                    retriable, gate, settings);
            }

            return Fail(ClaudeCodeErrorKind.InvalidOutput, parseProblem ?? "Claude Code returned no result.", retriable: false);
        }

        if (string.IsNullOrWhiteSpace(reply.Text))
        {
            Meter.RecordFailure(outcome.Elapsed);
            return Fail(ClaudeCodeErrorKind.InvalidOutput,
                $"Claude Code finished without a text answer (subtype {reply.Subtype ?? "n/a"}, stop reason {reply.StopReason ?? "n/a"}, turns {reply.NumTurns?.ToString() ?? "n/a"}).",
                retriable: false);
        }

        var usage = reply.Usage;
        var model = reply.Model ?? request.Model;
        if (reply.ContextWindow is > 0 && !string.IsNullOrEmpty(model))
            _contextByModel[model] = reply.ContextWindow.Value;
        var cost = reply.CostUsd;
        if (session != null)
        {
            session.ReportedCost = reply.CostUsd;
            if (resumedRun && reply.CostUsd is { } reported)
            {
                // A session that was new when the call started has nothing before it; a resumed one has what the last call stored.
                var baseline = session.Resumed ? session.PriorCost : 0m;
                if (baseline is { } before)
                    cost = Math.Max(0m, reported - before);
                else
                    _logger.LogDebug("claude-code: the session reported a cumulative {Reported} USD and no earlier total was kept; the cost of this call is taken as reported.", reported);
            }
        }

        Meter.Record(model, usage, cost, reply.NumTurns, outcome.Elapsed, monitor?.ToolCallCount ?? 0);
        // The earlier invocations of a live turn already reported the tokens of their part.
        var part = turn == null ? usage : turn.TakeRemainder(usage);
        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation(
                "claude-code {Model} answered in {Seconds:0.0} s: turns {Turns}, prompt tokens {Prompt} (cache read {CacheRead}, cache write {CacheWrite}), output {Output}, list cost {Cost} USD, permission denials {Denials}, tool calls [{Tools}]",
                model, outcome.Elapsed.TotalSeconds, reply.NumTurns, usage.Prompt, usage.CacheRead, usage.CacheCreation, usage.Output, cost, reply.PermissionDenials,
                monitor?.ToolSummary() ?? "n/a (OutputMode Json)");
        if (monitor?.MisnamedCalls is { Count: > 0 } misnamed)
            _logger.LogWarning(
                "claude-code (in process): the model called {Count} framework tool(s) by their bare name ({Names}), which Claude Code rejects; each one cost a round trip. Name the tools with their prefix in the instructions ({Option}).",
                misnamed.Values.Sum(), string.Join(", ", misnamed.Keys), ClaudeCodeSettings.InProcessQualifyToolNamesKey);
        if (reply.PermissionDenials > 0)
            _logger.LogWarning("claude-code denied {Count} tool call(s) by permission: check AddDirs, AllowedTools and the MCP servers of the configuration.", reply.PermissionDenials);

        var finish = reply.StopReason == "max_tokens" ? FinishReason.Length : FinishReason.Stop;
        return LlmResult.Success(
            [new LlmResponse { Content = reply.Text, FinishReason = finish, RawFinishReason = reply.StopReason }],
            tokensUsed: part.Total,
            promptTokens: part.Prompt,
            completionTokens: part.Output,
            costUsd: cost,
            model: model,
            nativeResponse: reply.Raw,
            cachedPromptTokens: part.CacheRead);
    }

    private LlmResult FailWithKind(ClaudeCodeErrorKind kind, string detail, bool retriable, ClaudeCodeGate gate, ClaudeCodeSettings settings)
    {
        if (kind == ClaudeCodeErrorKind.QuotaExhausted)
            gate.BlockForQuota(settings.QuotaCooldown, detail);
        return Fail(kind, detail, retriable);
    }

    private LlmResult Fail(ClaudeCodeErrorKind kind, string detail, bool retriable, Exception? inner = null)
    {
        var exception = ClaudeCodeErrors.ToException(kind, detail, retriable, inner);
        _logger.LogError("claude-code call failed ({Kind}, retriable {Retriable}): {Detail}", kind, retriable, detail);
        return LlmResult.Failure(exception, retriable);
    }

    /// <summary>
    /// The call of <see cref="InvokeAsync"/> (the same core, with <c>--include-partial-messages</c>) delivered while it runs: the text as chunks
    /// (<see cref="ClaudeCodeStreamSink"/>), then one final chunk with the rest of the answer, the finish reason, the usage and, in <see cref="ToolMode.Tags"/>
    /// and <see cref="ToolMode.InProcess"/>, the tool calls. The deltas that are not <see cref="LlmStreamChunk.IsThinking"/> add up to the content
    /// <see cref="InvokeAsync"/> returns. A failure surfaces as the typed <see cref="LlmProviderException"/>; cancelling, or leaving the enumeration, kills
    /// the process as <see cref="InvokeAsync"/> does on cancellation.
    /// </summary>
    public async IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(
        LlmRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateUnbounded<LlmStreamChunk>(new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
        var sink = new ClaudeCodeStreamSink(channel.Writer, _logger);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var core = RunCoreAsync();
        LlmResult result;
        try
        {
            // Not ReadAllAsync: it keeps yielding what is buffered after a cancellation.
            while (await channel.Reader.WaitToReadAsync(cancellationToken))
            {
                while (channel.Reader.TryRead(out var chunk))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return chunk;
                }
            }

            result = await core;
        }
        finally
        {
            if (!core.IsCompleted)
            {
                // The caller cancelled or left the enumeration: the process is killed (the core's own cancellation path) before returning.
                await stop.CancelAsync();
                try
                {
                    await core;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "claude-code (streaming): the call ended with an exception after its caller stopped reading.");
                }
            }
        }

        if (!result.IsSuccess)
            throw result.Error ?? new LlmProviderException("claude-code call failed.", null, result.IsRetriable);

        // Only what is certainly a prefix of the content went out; the rest of it travels here.
        var content = result.Content ?? "";
        var emitted = sink.EmittedContent;
        var rest = content;
        if (emitted.Length > 0)
        {
            if (content.StartsWith(emitted, StringComparison.Ordinal))
            {
                rest = content[emitted.Length..];
            }
            else
            {
                rest = "";
                _logger.LogWarning(
                    "claude-code (streaming): the {Emitted} characters already streamed are not the start of the final answer ({Content} characters); the streamed text stands and the final chunk adds nothing.",
                    emitted.Length, content.Length);
            }
        }

        var (contentChunks, thinkingChunks) = sink.Chunks;
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("claude-code (streaming): {Content} content chunk(s) and {Thinking} thinking chunk(s) before the final one, which carries {Rest} of {Total} characters.",
                contentChunks, thinkingChunks, rest.Length, content.Length);

        // With tags, and in process, the calls are in the result (a tag can only be judged complete; a framework call is known whole when it arrives):
        // they travel as one update each.
        var calls = result.Candidates[0].ToolCalls;
        yield return new LlmStreamChunk
        {
            ToolCallUpdates = calls is { Count: > 0 }
                ? [.. calls.Select((c, i) => new ToolCallUpdate { Index = i, ToolCallId = c.Id, FunctionName = c.Name, FunctionArgumentsUpdate = c.Arguments })]
                : null,
            Delta = rest,
            IsComplete = true,
            FinishReason = result.FinishReason,
            RawFinishReason = result.Candidates[0].RawFinishReason,
            TokensUsed = result.TokensUsed,
            PromptTokens = result.PromptTokens,
            CompletionTokens = result.CompletionTokens,
            CachedPromptTokens = result.CachedPromptTokens,
            NativeChunk = result.NativeResponse
        };

        async Task<LlmResult> RunCoreAsync()
        {
            try
            {
                return await InvokeCoreAsync(request, sink, stop.Token);
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }
    }
}

/// <summary>Concurrency limit and quota cool-down of one executable.</summary>
internal sealed class ClaudeCodeGate(int limit, Func<DateTimeOffset>? now = null)
{
    private readonly SemaphoreSlim _slots = new(Math.Max(1, limit), Math.Max(1, limit));
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);
    private readonly Lock _lock = new();
    private DateTimeOffset _blockedUntil = DateTimeOffset.MinValue;
    private string _blockedDetail = "";

    public int Limit { get; } = Math.Max(1, limit);

    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        await _slots.WaitAsync(cancellationToken);
        return new Slot(_slots);
    }

    public void BlockForQuota(TimeSpan cooldown, string detail)
    {
        if (cooldown <= TimeSpan.Zero)
            return;
        lock (_lock)
        {
            _blockedUntil = _now() + cooldown;
            _blockedDetail = detail;
        }
    }

    /// <summary>A failure to return at once while the cool-down after a quota failure lasts; null when calls may go out.</summary>
    public LlmResult? QuotaBlock()
    {
        lock (_lock)
        {
            var remaining = _blockedUntil - _now();
            if (remaining <= TimeSpan.Zero)
                return null;
            var exception = ClaudeCodeErrors.ToException(
                ClaudeCodeErrorKind.QuotaExhausted,
                FormattableString.Invariant($"Claude Code reported the usage limit of the subscription; no call is launched for another {remaining.TotalSeconds:0} s (QuotaCooldownSeconds). Last message: {_blockedDetail}"),
                retriable: false);
            return LlmResult.Failure(exception, isRetriable: false);
        }
    }

    private sealed class Slot(SemaphoreSlim slots) : IDisposable
    {
        private SemaphoreSlim? _slots = slots;

        public void Dispose() => Interlocked.Exchange(ref _slots, null)?.Release();
    }
}

/// <summary>Gates by executable: the framework builds one service per profile, and all of them draw on the same subscription.</summary>
internal sealed class ClaudeCodeGateRegistry(Func<DateTimeOffset>? now = null)
{
    public static ClaudeCodeGateRegistry Shared { get; } = new();

    private readonly ConcurrentDictionary<string, ClaudeCodeGate> _gates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The gate of an executable; the limit of whoever creates it first wins.</summary>
    public ClaudeCodeGate For(string cliPath, int limit) =>
        _gates.GetOrAdd(cliPath.Trim().Trim('"'), _ => new ClaudeCodeGate(limit, now));
}
