using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.StepResults;
using AITaskAgent.CSharp;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Conversation.Storage;
using AITaskAgent.YAML.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Diagnostics;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Plugins;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Sessions;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Execution;

/// <summary>
/// Starts runs of packages, keeps their state and events, cancels them, and suspends and resumes them. Each run gets its
/// own service provider (the engine of <see cref="EngineServices"/>: <c>AddAITaskAgent</c>, <c>AddScriptExtension</c>,
/// <c>AddCSharpExtension</c>, <c>AddAITaskAgentYaml</c>, the loaded plugins, the LLM
/// services of the package configuration's <c>ServiceType</c>s + the tools its LLM steps name), its own event channel,
/// the package's schemas, and its prompts through a <c>FileTemplateProvider</c> over the package's <c>prompts</c> folder.
/// </summary>
/// <remarks>
/// <para>A run executes one package: the working copy of its edit session (<see cref="PackageSource.Working"/>), or the
/// saved zip extracted to <c>&lt;data&gt;/work/run-&lt;runId&gt;/</c> for the run and deleted when it ends
/// (<see cref="PackageSource.Saved"/>, a zip file or a folder given by the host). A relative <c>Storage</c> directory goes
/// under <c>&lt;data&gt;/packages/&lt;id&gt;/</c>.</para>
/// <para>At most <see cref="WorkflowDesignerOptions.MaxConcurrentRuns"/> run at once (resumed runs included); the last
/// <see cref="WorkflowDesignerOptions.MaxRetainedRuns"/> finished runs are kept. Disposing the manager cancels the
/// runs in progress and waits for them.</para>
/// <para>Suspension (architecture §10.3): a run whose result has a <c>SuspendInfo</c> ends <c>suspended</c>; its context
/// is saved with the <c>IPipelineContextStorage</c> of <c>Storage.Context</c>, and a record with the YAML that ran plus a
/// snapshot of the package (<c>runs/suspended/&lt;runId&gt;.json</c> and <c>.package.zip</c>) goes to the data folder.
/// <see cref="ResumeAsync"/> starts a new run on that snapshot (its YAML, schemas and prompts) with the package's
/// <em>current</em> configuration when the package still exists (so a corrected key serves), the context loaded by its
/// <c>CorrelationId</c> into a new provider and the response as input. With <c>Storage.Context = memory</c> the contexts
/// live in this manager only (a restart loses them).</para>
/// </remarks>
public sealed class RunManager : IAsyncDisposable
{
    private readonly StepCatalog catalog;
    private readonly YamlReader reader;
    private readonly PackageStore _packages;
    private readonly WorkflowDesignerOptions options;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Run> _runs = new(StringComparer.Ordinal);
    private readonly ILogger _logger;
    private readonly ToolCatalog _tools;
    private readonly SharedContextStore _contexts = new();
    private readonly SharedConversationStore _conversations = new();
    private readonly SuspendedRunStore _suspended;
    private readonly PackageUnits _units;

    /// <summary>Suspended run id → the run resuming it, while it runs.</summary>
    private readonly Dictionary<string, string> _resuming = new(StringComparer.Ordinal);
    private int _starting;

    /// <summary>Creates the manager (and deletes the suspended runs older than <see cref="WorkflowDesignerOptions.SuspendedRunRetention"/>, when set).</summary>
    public RunManager(
        StepCatalog catalog,
        YamlReader reader,
        PackageStore packages,
        WorkflowDesignerOptions options,
        ILogger<RunManager>? logger = null,
        ToolCatalog? tools = null)
    {
        this.catalog = catalog;
        this.reader = reader;
        _packages = packages;
        this.options = options;
        _logger = logger ?? NullLogger<RunManager>.Instance;
        _tools = tools ?? new ToolCatalog();
        _units = new PackageUnits(options);
        _suspended = new SuspendedRunStore(packages.DataDirectory);
        if (options.SuspendedRunRetention is { } retention)
        {
            PurgeSuspended(retention);
        }
    }

    private sealed class Run(string id, string? workflow, string? packageId, RunEventLog log)
    {
        public string Id { get; } = id;
        public string? Workflow { get; } = workflow;
        public string? PackageId { get; } = packageId;
        public RunEventLog Log { get; } = log;
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource<RunInfo> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        public string? ResumedFrom { get; init; }
        public RunInfo? Info { get; set; }

        /// <summary>Set with <see cref="Info"/>, before <see cref="Finished"/> completes.</summary>
        public RunOutcome? Outcome { get; set; }
    }

    /// <summary>
    /// Raised after a suspended run has been resumed as a new run (old id, new id), whoever asked for it (API, CLI). Sessions
    /// (<see cref="SessionManager"/>) follow their turns with it. Handlers must not throw; they run on the caller's thread.
    /// </summary>
    internal event Action<string, string>? Resumed;

    /// <summary>Raised after a suspended run has been discarded (its record and context deleted).</summary>
    internal event Action<string>? Discarded;

    /// <summary>Everything a run needs once it has been prepared (compiled, context built), until it ends.</summary>
    private sealed record Launch(
        SourceLoad Source,
        string Yaml,
        YamlPipeline Pipeline,
        ServiceProvider Services,
        RunEventChannel Channel,
        EngineToolSet Tools,
        StorageSettings Storage,
        LlmPipelineContext Context,
        JToken Input,
        string? ConversationId,
        SuspendedRunRecord? ResumeOf,
        IReadOnlyList<string> Warnings,
        TimeSpan WorkflowLimit);

    /// <summary>The package a run executes and the workflow it runs, as loaded for that run.</summary>
    /// <param name="Folder">The package folder the engine reads (working copy, extraction or source folder).</param>
    /// <param name="Document">The workflow.</param>
    /// <param name="Yaml">Its YAML.</param>
    /// <param name="Map">Lines of the YAML.</param>
    /// <param name="PackageId">The package id.</param>
    /// <param name="PackageName">The package's visible name.</param>
    /// <param name="Extracted">The extraction to delete when the run ends (null for a working copy or a source folder).</param>
    /// <param name="Warnings">Remarks from reading the YAML (a numeric <c>timeout</c> taken as seconds), logged when the run starts.</param>
    private sealed record SourceLoad(
        IPackageFolder Folder, WorkflowDocument Document, string Yaml, YamlLineMap Map, string PackageId, string PackageName, ExtractedPackage? Extracted,
        IReadOnlyList<WorkflowWarning>? Warnings = null);

    /// <summary>
    /// Compiles the workflow of a package and starts it in the background.
    /// </summary>
    /// <returns>The run id.</returns>
    /// <exception cref="ArgumentException">Not exactly one of package id, file and directory, or an invalid
    /// <c>context</c> (conversation id that is not a workspace name, reserved metadata key).</exception>
    /// <exception cref="PackageNotFoundException">There is no package with that id.</exception>
    /// <exception cref="PackageNotOpenException"><see cref="PackageSource.Working"/> of a package that is not open.</exception>
    /// <exception cref="InvalidPackageException">The zip (or folder) is not a valid package (422; <see cref="PackageTooLargeException"/> is 413).</exception>
    /// <exception cref="WorkflowYamlException">The package's workflow cannot be read.</exception>
    /// <exception cref="WorkflowValidationException">The workflow does not compile (errors located as in validation).</exception>
    /// <exception cref="RunLimitExceededException">Too many runs in progress.</exception>
    public Task<string> StartAsync(RunRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        int given = (request.PackageId != null ? 1 : 0) + (request.PackageFile != null ? 1 : 0) + (request.PackageDirectory != null ? 1 : 0);
        if (given != 1)
        {
            throw new ArgumentException("Give exactly one of a package id, a package file or a package directory.", nameof(request));
        }

        ValidateContext(request.Context);
        return LaunchAsync(
            runId => Load(request, runId),
            request.Input == null ? JValue.CreateNull() : JToken.Parse(request.Input.ToJsonString()),
            request.Context,
            resumeOf: null,
            request.ExecTrusted,
            cancellationToken);
    }

    /// <summary>
    /// Resumes a suspended run as a new run (new id; its <c>run.resumed</c> event names <paramref name="runId"/>): the
    /// YAML snapshot of the record is compiled again, the stored context is loaded into the new run's provider and
    /// <paramref name="response"/> is the answer to the step that suspended. A response that does not match that step's
    /// <c>outputSchema</c> suspends the new run again with the reason.
    /// </summary>
    /// <returns>The new run's id.</returns>
    /// <exception cref="KeyNotFoundException">There is no suspended run with that id.</exception>
    /// <exception cref="SuspendedRunConflictException">Its context is gone (memory storage after a restart), or it is already being resumed.</exception>
    /// <exception cref="WorkflowValidationException">The snapshot no longer compiles with the current environment.</exception>
    /// <exception cref="RunLimitExceededException">Too many runs in progress.</exception>
    /// <param name="runId">The suspended run.</param>
    /// <param name="response">The answer to the step that suspended.</param>
    /// <param name="cancellationToken">Cancels the start (not the resumed run).</param>
    /// <param name="execTrusted">Whether the host has confirmed the package may run external commands (see <see cref="RunRequest.ExecTrusted"/>); false denies every <c>ExecStep</c> of the resumed run.</param>
    public async Task<string> ResumeAsync(string runId, JsonNode? response, CancellationToken cancellationToken = default, bool execTrusted = false)
    {
        ArgumentNullException.ThrowIfNull(runId);
        SuspendedRunRecord record = _suspended.TryRead(runId)
            ?? throw new KeyNotFoundException($"There is no suspended run '{runId}'.");

        lock (_lock)
        {
            if (_resuming.TryGetValue(runId, out string? by))
            {
                throw new SuspendedRunConflictException($"Suspended run '{runId}' is already being resumed by run '{by}'.");
            }

            _resuming[runId] = string.Empty;
        }

        try
        {
            if (!IsResumable(record))
            {
                throw new SuspendedRunConflictException(UnavailableMessage(record));
            }

            string newId = await LaunchAsync(
                runId => LoadForResume(record, runId),
                response == null ? JValue.CreateNull() : JToken.Parse(response.ToJsonString()),
                record.ConversationId is { } conversation ? new RunContextRequest { ConversationId = conversation } : null,
                record,
                execTrusted,
                cancellationToken);

            lock (_lock)
            {
                // The new run may already have finished and released it.
                if (_resuming.TryGetValue(runId, out string? by) && by.Length == 0)
                {
                    _resuming[runId] = newId;
                }
            }

            Raise(() => Resumed?.Invoke(runId, newId), "resumed");
            return newId;
        }
        catch
        {
            lock (_lock)
            {
                if (_resuming.TryGetValue(runId, out string? by) && by.Length == 0)
                {
                    _resuming.Remove(runId);
                }
            }

            throw;
        }
    }

    /// <summary>The suspended runs of every package, newest first (persisted: they survive a restart).</summary>
    public IReadOnlyList<SuspendedRunDto> ListSuspended()
    {
        Dictionary<string, string> names = [];
        foreach (PackageSummary package in _packages.List().Where(p => p.Id != null && !p.Problems.Contains("duplicate-id")))
        {
            names[package.Id!] = package.Name;
        }

        return [.. _suspended.List().Select(r => new SuspendedRunDto
        {
            RunId = r.RunId,
            Workflow = r.PackageName,
            PackageId = r.PackageId,
            PackageName = r.PackageId != null && names.TryGetValue(r.PackageId, out string? current) ? current : r.PackageName,
            PackageMissing = r.PackageId != null && !names.ContainsKey(r.PackageId) ? true : null,
            StepId = r.Suspension.StepId,
            StepPath = r.Suspension.StepPath,
            Marker = r.Suspension.Marker,
            Message = r.Suspension.Message,
            DataToReview = r.Suspension.DataToReview?.DeepClone(),
            RejectionReason = r.Suspension.RejectionReason,
            SuspendedAt = r.SuspendedAt,
            ResumedFrom = r.ResumedFrom,
            Resumable = IsResumable(r)
        })];
    }

    /// <summary>
    /// Deletes the suspended runs older than <paramref name="olderThan"/>: record, snapshot and stored context (those being
    /// resumed are skipped). Returns how many.
    /// </summary>
    public int PurgeSuspended(TimeSpan olderThan)
    {
        DateTimeOffset limit = DateTimeOffset.UtcNow - olderThan;
        int purged = 0;
        foreach (SuspendedRunRecord record in _suspended.List().Where(r => r.SuspendedAt < limit))
        {
            lock (_lock)
            {
                if (_resuming.ContainsKey(record.RunId) || (_runs.TryGetValue(record.RunId, out Run? run) && run.Info == null))
                {
                    continue;
                }
            }

            try
            {
                DeleteStoredContext(record);
                _suspended.Delete(record.RunId);
                purged++;
                Raise(() => Discarded?.Invoke(record.RunId), "discarded");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("The expired suspended run {RunId} could not be deleted ({Reason}).", record.RunId, ex.GetType().Name);
            }
        }

        return purged;
    }

    /// <summary>
    /// State of a run, or null when it is unknown (never existed or no longer retained). A suspended run that is no
    /// longer in memory (after a restart) is still known through its record.
    /// </summary>
    public RunInfo? GetRun(string runId)
    {
        lock (_lock)
        {
            if (_runs.TryGetValue(runId, out Run? run))
            {
                return Snapshot(run);
            }
        }

        return _suspended.TryRead(runId) is { } record ? FromRecord(record) : null;
    }

    /// <summary>True while a run is starting or executing (a suspended run waits on disk and does not count).</summary>
    public bool HasActiveRuns()
    {
        lock (_lock)
        {
            return _starting > 0 || _runs.Values.Any(r => r.Info == null);
        }
    }

    /// <summary>Retained runs, newest first.</summary>
    public IReadOnlyList<RunInfo> ListRuns()
    {
        lock (_lock)
        {
            return [.. _runs.Values.OrderByDescending(r => r.StartedAt).Select(Snapshot)];
        }
    }

    /// <summary>Event log of a run (replay and live reader), or null when the run is unknown.</summary>
    public RunEventLog? GetEvents(string runId)
    {
        lock (_lock)
        {
            return _runs.TryGetValue(runId, out Run? run) ? run.Log : null;
        }
    }

    /// <summary>
    /// Requests cancellation of a run in progress; for a suspended run, discards it: its record and its stored context
    /// are deleted and its status becomes <c>cancelled</c>. False when the run is unknown or already finished otherwise.
    /// </summary>
    /// <exception cref="SuspendedRunConflictException">The suspended run is being resumed right now.</exception>
    public bool Cancel(string runId)
    {
        Run? run;
        lock (_lock)
        {
            _runs.TryGetValue(runId, out run);
            if (run is { Info: null })
            {
                run.Cancellation.Cancel();
                return true;
            }

            if (_resuming.TryGetValue(runId, out string? by))
            {
                throw new SuspendedRunConflictException($"Suspended run '{runId}' is being resumed by run '{by}'; cancel that run instead.");
            }
        }

        if (_suspended.TryRead(runId) is not { } record)
        {
            return false;
        }

        DeleteStoredContext(record);
        _suspended.Delete(runId);
        lock (_lock)
        {
            if (run?.Info is { Status: RunStatuses.Suspended } info)
            {
                run.Info = info with { Status = RunStatuses.Cancelled, FinishedAt = DateTimeOffset.UtcNow };
            }
        }

        Raise(() => Discarded?.Invoke(runId), "discarded");
        return true;
    }

    /// <summary>
    /// Discards a suspended run (<c>DELETE /runs/suspended/{runId}</c>): deletes its record and its stored context.
    /// False when there is no suspended run with that id.
    /// </summary>
    /// <exception cref="SuspendedRunConflictException">The run is in progress, or the suspended run is being resumed.</exception>
    public bool DiscardSuspended(string runId)
    {
        ArgumentNullException.ThrowIfNull(runId);
        lock (_lock)
        {
            if (_runs.TryGetValue(runId, out Run? run) && run.Info == null)
            {
                throw new SuspendedRunConflictException($"Run '{runId}' is in progress, not suspended; cancel it instead.");
            }
        }

        return _suspended.TryRead(runId) != null && Cancel(runId);
    }

    /// <summary>Waits for a run to finish (or suspend) and returns its final state.</summary>
    /// <exception cref="KeyNotFoundException">Unknown run.</exception>
    public Task<RunInfo> WaitAsync(string runId, CancellationToken cancellationToken = default)
    {
        Run? run;
        lock (_lock)
        {
            if (!_runs.TryGetValue(runId, out run))
            {
                throw new KeyNotFoundException($"Run '{runId}' does not exist.");
            }
        }

        return run.Finished.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Waits for a run to finish (or suspend) and returns what a session needs from it: the final state, the user keys of
    /// its final context (completed runs only), its tokens and cost, and its duration.
    /// </summary>
    /// <exception cref="KeyNotFoundException">Unknown run (or no longer retained).</exception>
    internal async Task<RunOutcome> WaitOutcomeAsync(string runId, CancellationToken cancellationToken = default)
    {
        Run? run;
        lock (_lock)
        {
            if (!_runs.TryGetValue(runId, out run))
            {
                throw new KeyNotFoundException($"Run '{runId}' does not exist.");
            }
        }

        RunInfo info = await run.Finished.Task.WaitAsync(cancellationToken);
        return run.Outcome ?? new RunOutcome(info, null, [], run.Log.Usage, 0);
    }

    /// <summary>
    /// Deletes a conversation from the storage <c>Storage.Conversation</c> of the package's saved configuration names
    /// (memory, file or yaml). False when there was none there. A null or unknown package only has the memory storage.
    /// </summary>
    /// <exception cref="ArgumentException">The id is not a workspace name.</exception>
    internal bool DeleteConversation(string? packageId, string conversationId)
    {
        WorkspaceStore.ValidateName(conversationId);
        JsonObject? config = packageId == null ? null : _packages.ReadSavedConfig(packageId);
        StorageSettings storage = EngineSettings.Storage(config, packageId == null ? _packages.DataDirectory : _packages.DataDirectoryOf(packageId));
        if (storage.ConversationInMemory)
        {
            return _conversations.Delete(conversationId);
        }

        if (storage.ConversationDirectory is not { Length: > 0 } directory || directory.Contains("${", StringComparison.Ordinal))
        {
            return false;
        }

        // The file names the framework's storages use (FileConversationStorage.GetFilePath: "<id>.json";
        // YamlFileConversationStorage.GetFilePath: "session-<id>.yaml", without doubling a "session-" prefix). The id is a
        // workspace name, so their character replacement never applies.
        string file = storage.ConversationType == "yaml"
            ? (conversationId.StartsWith("session-", StringComparison.OrdinalIgnoreCase) ? conversationId : "session-" + conversationId) + ".yaml"
            : conversationId + ".json";
        string path = Path.Combine(directory, file);
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    private void Raise(Action handler, string what)
    {
        try
        {
            handler();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "A handler of the {What} event failed", what);
        }
    }

    /// <summary>Cancels the runs in progress and waits for them.</summary>
    public async ValueTask DisposeAsync()
    {
        List<Run> active;
        lock (_lock)
        {
            active = [.. _runs.Values.Where(r => r.Info == null)];
        }

        foreach (Run run in active)
        {
            await run.Cancellation.CancelAsync();
        }

        await Task.WhenAll(active.Select(r => (Task)r.Finished.Task));
    }

    // ── Starting ─────────────────────────────────────────────────────────────

    private static void ValidateContext(RunContextRequest? context)
    {
        if (context?.ConversationId is { } conversation)
        {
            try
            {
                WorkspaceStore.ValidateName(conversation);
            }
            catch (InvalidWorkspaceNameException ex)
            {
                throw new ArgumentException($"context.conversationId: {ex.Message}", nameof(context), ex);
            }
        }

        foreach ((string key, _) in context?.Metadata ?? [])
        {
            if (string.IsNullOrWhiteSpace(key) || key.StartsWith("__", StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"context.metadata: key '{key}' is not allowed (empty, or starting with '__', which the framework reserves).", nameof(context));
            }
        }
    }

    private async Task<string> LaunchAsync(
        Func<string, SourceLoad> load,
        JToken input,
        RunContextRequest? context,
        SuspendedRunRecord? resumeOf,
        bool execTrusted,
        CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            int running = _runs.Values.Count(r => r.Info == null) + _starting;
            if (running >= Math.Max(1, options.MaxConcurrentRuns))
            {
                throw new RunLimitExceededException(Math.Max(1, options.MaxConcurrentRuns));
            }

            _starting++;
        }

        ServiceProvider? services = null;
        EngineToolSet? toolSet = null;
        SourceLoad? source = null;
        PackageUnit? unit = null;
        bool reserved = true;
        string runId = Guid.NewGuid().ToString("N");
        try
        {
            source = load(runId);
            (WorkflowDocument document, string yaml, YamlLineMap map) = (source.Document, source.Yaml, source.Map);
            StepCatalog snapshot = catalog.Snapshot(); // one catalog for the whole preparation, even if a step package is installed meanwhile
            WorkspaceStore workspace = source.Folder.Workspace;
            JsonObject? env;
            try
            {
                // Decrypted in memory only: it becomes the engine's configuration and is never written or logged.
                env = WorkflowCompiler.EngineEnvironment(source.Folder.Config, document, snapshot);
            }
            catch (ApiKeyDecryptionException ex) when (ex.Reason is SecretFailure.Undecryptable or SecretFailure.Tampered)
            {
                // Locked and wrong-password cases are not workflow errors: they propagate typed (423 secrets_locked, 422 wrong_master_key).
                throw new WorkflowValidationException([new WorkflowError("Environment: " + ex.Message, Code: ex.Code)]);
            }

            // The package's C# first: a unit that does not compile stops the run, and its response types are schemas for the checks.
            unit = await _units.CompileAsync(source.Folder, document, yaml, map, snapshot, cancellationToken, allowNetwork: execTrusted);
            if (!unit.Ok)
            {
                throw new WorkflowValidationException(unit.Errors);
            }

            IReadOnlyCollection<string> schemaNames = [.. workspace.ListSchemas(), .. unit.SchemaNames, .. PluginService.Of(options)?.ResponseTypeNames ?? []];
            bool usesTools = WorkflowCompiler.UsesTools(document, snapshot);
            List<WorkflowError> errors = WorkflowCompiler.PreCheck(document, map, snapshot, schemaNames, env);
            if (errors.Count == 0 && usesTools)
            {
                // Live tools (MCP servers connected) only once the rest is known to be valid.
                toolSet = await _tools.ForRunAsync(env, includeMcp: true, cancellationToken);
                errors = WorkflowCompiler.PreCheck(document, map, snapshot, schemaNames, env, toolSet.Names, toolSet.Problems, toolSet.Ambiguous);
            }

            errors.AddRange(PluginRequirements.Check(document, map, snapshot, PluginRequirements.Of(source.Folder.Manifest)).Errors);
            if (errors.Count > 0)
            {
                throw new WorkflowValidationException(errors);
            }

            toolSet ??= EngineToolSet.Empty;
            if (usesTools && EngineSettings.FileTools(env) is { Enabled: true } fileTools)
            {
                FileToolsScope.Apply(fileTools);
            }

            StorageSettings storage = EngineSettings.Storage(env, _packages.DataDirectoryOf(source.PackageId));
            if (resumeOf != null)
            {
                // The context is where it was stored, whatever the environment says now.
                storage = storage with { ContextType = resumeOf.ContextStorage, ContextDirectory = resumeOf.ContextDirectory };
            }

            RunEventLog log = new(runId, options.MaxEventsPerRun);
            RunEventChannel channel = new(log);
            services = EngineServices
                .Create(options, env, LlmServiceMode.Real, channel, workspace.PromptsDirectory,
                    logging => logging.AddProvider(new RunLogForwarder(log)),
                    new EngineExtras(storage, toolSet, storage.ContextInMemory ? _contexts : null, storage.ConversationInMemory ? _conversations : null,
                        new DesignerExecPolicy(execTrusted, EngineSettings.FileTools(env)),
                        unit.Compilation == null ? null : unit.Unit, source.PackageName, new DesignerCSharpPolicy(execTrusted),
                        PackageScripts.For(options, source.Folder, env, execTrusted)))
                .BuildServiceProvider();
            // The provider owns the unit from here: resolving it makes the container dispose it with the run.
            _ = services.GetService<ICSharpUnit>();

            if (await WorkflowCompiler.LoadSchemasAsync(services, workspace, unit.Unit) is { } schemaError)
            {
                throw new WorkflowValidationException([schemaError]);
            }

            (YamlPipeline? pipeline, WorkflowError? compileError) = WorkflowCompiler.Compile(services, yaml, map);
            if (pipeline == null)
            {
                throw new WorkflowValidationException([compileError!]);
            }

            // The step limits of config.json's Timeouts (per type), on the steps that have none of their own.
            TimeoutSettings timeouts = TimeoutSettings.From(env);
            timeouts.Apply(pipeline.Steps, snapshot);
            TimeSpan workflowLimit = options.RunTimeout is { } hostLimit && hostLimit < timeouts.Workflow ? hostLimit : timeouts.Workflow;

            LlmPipelineContext runContext = await CreateContextAsync(services, channel, context, resumeOf, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            Run run = new(runId, source.PackageName, source.PackageId, log) { ResumedFrom = resumeOf?.RunId };
            lock (_lock)
            {
                _runs[runId] = run;
                _starting--;
                reserved = false;
            }

            log.Append(new RunEventDto
            {
                Ts = run.StartedAt,
                Type = RunEventTypes.RunStarted,
                Level = RunEventLevels.Info,
                Message = $"Run of '{(string.IsNullOrEmpty(pipeline.Name) ? source.PackageName : pipeline.Name)}' started ({pipeline.Steps.Count} top-level step(s))",
                Data = new Dictionary<string, JsonNode?> { ["workflow"] = source.PackageName, ["name"] = pipeline.Name }
            });

            if (resumeOf != null)
            {
                log.Append(new RunEventDto
                {
                    Ts = DateTimeOffset.UtcNow,
                    Type = RunEventTypes.RunResumed,
                    StepId = resumeOf.Suspension.StepId,
                    StepPath = resumeOf.Suspension.StepPath,
                    Level = RunEventLevels.Info,
                    Message = $"Resuming run '{resumeOf.RunId}' at step '{resumeOf.Suspension.StepId}'",
                    Data = new Dictionary<string, JsonNode?> { ["resumedFrom"] = resumeOf.RunId, ["stepId"] = resumeOf.Suspension.StepId }
                });
            }

            Launch launch = new(source, yaml, pipeline, services, channel, toolSet, storage, runContext, input,
                context?.ConversationId, resumeOf, toolSet.Problems, workflowLimit);
            services = null;
            toolSet = null;
            source = null;
            _ = Task.Run(() => ExecuteAsync(run, launch), CancellationToken.None);
            return runId;
        }
        catch
        {
            if (reserved)
            {
                lock (_lock)
                {
                    _starting--;
                }
            }

            if (services != null)
            {
                await services.DisposeAsync();
            }

            unit?.Dispose();

            if (toolSet != null)
            {
                await toolSet.DisposeAsync();
            }

            source?.Extracted?.Dispose();
            TryDeleteDirectory(_packages.RunDirectory(runId));
            throw;
        }
    }

    /// <summary>
    /// The run's context: the stored one for a resume, one on the stored conversation for a <c>conversationId</c>, or a
    /// fresh one; then the initial metadata.
    /// </summary>
    private async Task<LlmPipelineContext> CreateContextAsync(
        ServiceProvider services, RunEventChannel channel, RunContextRequest? request, SuspendedRunRecord? resumeOf, CancellationToken cancellationToken)
    {
        LlmPipelineContext context;
        if (resumeOf != null)
        {
            PipelineContextLoad loaded = await LoadStoredContextAsync(services, resumeOf, cancellationToken);
            context = loaded.Context ?? throw new SuspendedRunConflictException(loaded.Problem ?? UnavailableMessage(resumeOf));
        }
        else if (request?.ConversationId is { } conversationId)
        {
            try
            {
                context = await LlmPipelineContextFactory.CreateForConversationAsync(services, conversationId, cancellationToken: cancellationToken);
            }
            catch (InvalidOperationException ex)
            {
                // A wrong Storage.Conversation (folder with an undefined variable...): the framework names the key.
                throw new WorkflowValidationException([new WorkflowError("Environment: " + ex.Message)]);
            }
        }
        else
        {
            context = new LlmPipelineContext(channel, services);
        }

        foreach ((string key, JsonNode? value) in request?.Metadata ?? [])
        {
            context.Metadata[key] = value == null ? JValue.CreateNull() : JToken.Parse(value.ToJsonString());
        }

        return context;
    }

    private sealed record PipelineContextLoad(LlmPipelineContext? Context, string? Problem);

    private static async Task<PipelineContextLoad> LoadStoredContextAsync(ServiceProvider services, SuspendedRunRecord record, CancellationToken cancellationToken)
    {
        try
        {
            AITaskAgent.Core.Models.PipelineContext? stored = await services.GetRequiredService<IPipelineContextStorage>()
                .LoadAsync(record.CorrelationId, cancellationToken);
            return stored is LlmPipelineContext llm && PipelineResume.IsSuspended(llm)
                ? new PipelineContextLoad(llm, null)
                : new PipelineContextLoad(null, null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Newtonsoft.Json.JsonException or NotSupportedException)
        {
            return new PipelineContextLoad(null, $"The context of suspended run '{record.RunId}' cannot be loaded: {ex.Message}");
        }
    }

    /// <summary>The package folder and workflow of a new run (under the run limit's reservation).</summary>
    private SourceLoad Load(RunRequest request, string runId)
    {
        IPackageFolder folder;
        ExtractedPackage? extracted = null;
        string name;
        if (request.PackageId is { } packageId)
        {
            if (request.Source == PackageSource.Working)
            {
                PackageSession session = _packages.RequireOpen(packageId);
                folder = session;
                name = session.PackageName;
            }
            else
            {
                name = _packages.Get(packageId).Name;
                extracted = _packages.ExtractSaved(packageId, _packages.RunDirectory(runId));
                folder = extracted;
            }
        }
        else if (request.PackageFile is { } file)
        {
            extracted = _packages.ExtractFile(file, _packages.RunDirectory(runId));
            folder = extracted;
            name = extracted.Manifest.Name;
        }
        else
        {
            ExtractedPackage opened = _packages.OpenFolder(request.PackageDirectory!);
            folder = opened;
            name = opened.Manifest.Name;
        }

        string id = folder.PackageId;
        if (request.Document != null)
        {
            EmittedYaml emitted = YamlEmitter.EmitWithMap(request.Document);
            return new SourceLoad(folder, request.Document, emitted.Yaml, emitted.LineMap, id, name, extracted);
        }

        string yaml = folder.Workspace.ReadWorkflow();
        WorkflowReadResult read = reader.Read(yaml);
        return new SourceLoad(folder, read.Document, read.YamlFor(yaml), read.LineMap, id, name, extracted, read.Warnings);
    }

    /// <summary>
    /// The package of a resume: the snapshot taken when the run suspended (its YAML, schemas and prompts), with the
    /// package's current configuration when the package still exists. A record without a snapshot (migrated from the flat
    /// workspace) runs the package's saved schemas and prompts with the record's YAML.
    /// </summary>
    private SourceLoad LoadForResume(SuspendedRunRecord record, string runId)
    {
        if (record.PackageId is not { } packageId)
        {
            throw new SuspendedRunConflictException(
                $"Suspended run '{record.RunId}' comes from the old workspace format and is not linked to a package: run the workspace migration first.");
        }

        PackageContents contents;
        string snapshot = _suspended.SnapshotPath(record.RunId);
        string? currentConfig = null;
        string name = record.PackageName ?? packageId;
        try
        {
            PackageContents saved = _packages.ReadSaved(packageId);
            currentConfig = saved.TryGetText(PackageFormat.ConfigEntry);
            name = _packages.Get(packageId).Name;
            contents = File.Exists(snapshot) ? PackageArchive.Read(snapshot, reader) : saved;
        }
        catch (Exception ex) when (ex is PackageNotFoundException or DuplicatePackageIdException)
        {
            if (!File.Exists(snapshot))
            {
                throw new SuspendedRunConflictException(
                    $"Suspended run '{record.RunId}' has no snapshot and its package '{record.PackageName ?? packageId}' no longer exists.");
            }

            contents = PackageArchive.Read(snapshot, reader);
        }

        if (currentConfig != null)
        {
            contents.SetText(PackageFormat.ConfigEntry, currentConfig);
        }

        contents.SetText(PackageFormat.WorkflowEntry, record.Yaml);
        ExtractedPackage extracted = _packages.Extract(contents, _packages.RunDirectory(runId), owned: true);
        WorkflowReadResult read = reader.Read(record.Yaml);
        return new SourceLoad(extracted, read.Document, read.YamlFor(record.Yaml), read.LineMap, packageId, name, extracted, read.Warnings);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Swept later with the other stale run folders.
        }
    }

    // ── Running ──────────────────────────────────────────────────────────────

    private async Task ExecuteAsync(Run run, Launch launch)
    {
        string status;
        JsonNode? result = null;
        string? error = null;
        string? errorType = null;
        SuspensionDto? suspension = null;
        Stopwatch stopwatch = Stopwatch.StartNew();

        // The workflow limit (config.json's DefaultWorkflowTimeout, or the host's RunTimeout when it is shorter). The framework applies
        // the same limit to its own pipeline; this source, started first, is what tells the two ways of ending apart: whoever
        // sees it fired knows the run did not fail by itself.
        using CancellationTokenSource timeout = new(launch.WorkflowLimit);

        foreach (WorkflowWarning remark in launch.Source.Warnings ?? [])
        {
            run.Log.Append(new RunEventDto
            {
                Ts = DateTimeOffset.UtcNow,
                Type = RunEventTypes.Log,
                Level = RunEventLevels.Warning,
                Message = remark.StepId != null ? $"{remark.Message} [step '{remark.StepId}']" : remark.Message,
                StepId = remark.StepId,
                Data = new Dictionary<string, JsonNode?> { ["source"] = "workflow" }
            });
        }

        foreach (string warning in launch.Warnings)
        {
            run.Log.Append(new RunEventDto
            {
                Ts = DateTimeOffset.UtcNow,
                Type = RunEventTypes.Log,
                Level = RunEventLevels.Warning,
                Message = warning,
                Data = new Dictionary<string, JsonNode?> { ["source"] = "tools" }
            });
        }

        try
        {
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(run.Cancellation.Token, timeout.Token);

            IStepResult outcome = await launch.Pipeline.ExecuteAsync(launch.Input, launch.Context, linked.Token);

            if (run.Cancellation.IsCancellationRequested)
            {
                status = RunStatuses.Cancelled;
            }
            else if (outcome.HasError)
            {
                status = RunStatuses.Failed;
                error = outcome.Error?.Message ?? "The workflow failed.";
                errorType = ErrorTypes.Of(outcome.Error) ?? ErrorTypes.Validation;
                if (timeout.IsCancellationRequested || stopwatch.Elapsed >= launch.WorkflowLimit)
                {
                    // The limit cancelled the step in flight, which reports a bare cancellation (or a message of its own).
                    (error, errorType) = WorkflowTimedOut(launch.WorkflowLimit);
                }
            }
            else if (outcome.SuspendInfo != null)
            {
                (status, suspension, error) = await SuspendAsync(run, launch, outcome);
            }
            else
            {
                status = RunStatuses.Completed;
                result = ToJson(outcome.Value);
            }
        }
        catch (OperationCanceledException) when (run.Cancellation.IsCancellationRequested)
        {
            status = RunStatuses.Cancelled;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Run {RunId} failed", run.Id);
            status = RunStatuses.Failed;
            error = ex.Message;
            errorType = ErrorTypes.Of(ex);
            if (timeout.IsCancellationRequested || stopwatch.Elapsed >= launch.WorkflowLimit)
            {
                (error, errorType) = WorkflowTimedOut(launch.WorkflowLimit);
            }
        }

        if (launch.ConversationId != null && status != RunStatuses.Cancelled)
        {
            await SaveConversationAsync(run, launch);
        }

        if (launch.ResumeOf is { } resumed && status is RunStatuses.Completed or RunStatuses.Suspended)
        {
            // Done with the suspended run: it completed, or it is now waiting under this run's record. A failed or
            // cancelled resume keeps it, so it can be resumed again (its stored context is still the suspended one).
            if (status == RunStatuses.Completed)
            {
                await DeleteContextAsync(launch.Services, resumed.CorrelationId);
            }

            _suspended.Delete(resumed.RunId);
        }

        stopwatch.Stop();
        long durationMs = stopwatch.ElapsedMilliseconds;
        run.Log.Append(FinalEvent(status, durationMs, error, suspension, errorType));
        run.Log.Complete();

        try
        {
            await launch.Services.DisposeAsync();
            await launch.Tools.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Disposing the services of run {RunId} failed", run.Id);
        }

        // The extraction of a saved package lives as long as the run (the snapshot of a suspension was taken already).
        launch.Source.Extracted?.Dispose();

        JsonObject? memory = null;
        IReadOnlyList<string> memoryWarnings = [];
        if (status == RunStatuses.Completed)
        {
            memory = SessionMemory.Extract(launch.Context.Metadata, options.MaxSessionMemoryBytes, out memoryWarnings);
        }

        RunInfo info = new()
        {
            RunId = run.Id,
            Workflow = run.Workflow,
            PackageId = run.PackageId,
            Status = status,
            StartedAt = run.StartedAt,
            FinishedAt = DateTimeOffset.UtcNow,
            Result = result,
            Error = error,
            ErrorType = errorType,
            Suspension = suspension,
            ResumedFrom = run.ResumedFrom
        };

        lock (_lock)
        {
            run.Outcome = new RunOutcome(info, memory, memoryWarnings, run.Log.Usage, durationMs);
            run.Info = info;
            if (launch.ResumeOf is { } resumedRun)
            {
                _resuming.Remove(resumedRun.RunId);
            }

            Trim();
        }

        run.Cancellation.Dispose();
        run.Finished.TrySetResult(info);
    }

    /// <summary>Stores the context and writes the record; a context that cannot be stored fails the run instead.</summary>
    private async Task<(string Status, SuspensionDto? Suspension, string? Error)> SuspendAsync(Run run, Launch launch, IStepResult outcome)
    {
        string path = PipelineResume.GetSuspendedStepPath(launch.Context) ?? outcome.StepName ?? string.Empty;
        AwaitingInputResult? awaiting = outcome as AwaitingInputResult;
        SuspensionDto suspension = new()
        {
            StepId = path.Split('/')[^1] is { Length: > 0 } last ? last : outcome.StepName ?? string.Empty,
            StepPath = path,
            Marker = outcome.SuspendInfo?.ToString(),
            Message = awaiting?.Message ?? (outcome.Value as string),
            DataToReview = ToJson((outcome as SuspendStepResult)?.DataToReview),
            RejectionReason = awaiting?.RejectionReason
        };

        try
        {
            string correlationId = launch.Context.CorrelationId;
            await launch.Services.GetRequiredService<IPipelineContextStorage>().SaveAsync(correlationId, launch.Context, CancellationToken.None);

            // The package as it ran (with the YAML that ran): a resume does not see later edits of its workflow, schemas or prompts.
            PackageContents snapshot = PackageArchive.FromDirectory(launch.Source.Folder.Workspace.Root);
            snapshot.SetText(PackageFormat.WorkflowEntry, launch.Yaml);
            Directory.CreateDirectory(_suspended.Directory);
            PackageArchive.WriteFile(_suspended.SnapshotPath(run.Id), snapshot, reader);

            _suspended.Save(new SuspendedRunRecord
            {
                RunId = run.Id,
                PackageId = launch.Source.PackageId,
                PackageName = launch.Source.PackageName,
                Yaml = launch.Yaml,
                Suspension = suspension,
                StartedAt = run.StartedAt,
                SuspendedAt = DateTimeOffset.UtcNow,
                CorrelationId = correlationId,
                ContextStorage = launch.Storage.ContextType,
                ContextDirectory = launch.Storage.ContextInMemory ? null : launch.Storage.ContextDirectory,
                ConversationId = launch.ConversationId,
                ResumedFrom = launch.ResumeOf?.RunId
            });
            return (RunStatuses.Suspended, suspension, null);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or IOException or UnauthorizedAccessException or InvalidPackageException)
        {
            _logger.LogWarning(ex, "Run {RunId} suspended but its context could not be stored", run.Id);
            return (RunStatuses.Failed, null, $"The run suspended at step '{suspension.StepId}', but its context cannot be stored: {ex.Message}");
        }
    }

    private async Task SaveConversationAsync(Run run, Launch launch)
    {
        try
        {
            await launch.Services.GetRequiredService<IConversationStorage>().SaveConversationAsync(launch.Context.Conversation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            run.Log.Append(new RunEventDto
            {
                Ts = DateTimeOffset.UtcNow,
                Type = RunEventTypes.Log,
                Level = RunEventLevels.Warning,
                Message = $"The conversation '{launch.ConversationId}' could not be saved: {ex.Message}",
                Data = new Dictionary<string, JsonNode?> { ["source"] = "conversation" }
            });
        }
    }

    private static (string Error, string ErrorType) WorkflowTimedOut(TimeSpan limit)
        => ($"The workflow exceeded its limit of {Math.Round(limit.TotalSeconds):0} s (Timeouts.DefaultWorkflowTimeout)", ErrorTypes.WorkflowTimeout);

    private static RunEventDto FinalEvent(string status, long durationMs, string? error, SuspensionDto? suspension, string? errorType = null)
    {
        if (status == RunStatuses.Suspended && suspension != null)
        {
            return new RunEventDto
            {
                Ts = DateTimeOffset.UtcNow,
                Type = RunEventTypes.RunSuspended,
                StepId = suspension.StepId,
                StepPath = suspension.StepPath,
                Level = RunEventLevels.Info,
                Message = suspension.RejectionReason != null
                    ? $"Run suspended again at step '{suspension.StepId}': the response was rejected"
                    : $"Run suspended at step '{suspension.StepId}'" + (suspension.Message is { Length: > 0 } m ? $": {m}" : string.Empty),
                Data = new Dictionary<string, JsonNode?>
                {
                    ["stepId"] = suspension.StepId,
                    ["stepPath"] = suspension.StepPath,
                    ["marker"] = suspension.Marker,
                    ["message"] = suspension.Message,
                    ["dataToReview"] = suspension.DataToReview?.DeepClone(),
                    ["rejectionReason"] = suspension.RejectionReason,
                    ["durationMs"] = durationMs
                }
            };
        }

        return new RunEventDto
        {
            Ts = DateTimeOffset.UtcNow,
            Type = status switch
            {
                RunStatuses.Completed => RunEventTypes.RunCompleted,
                RunStatuses.Cancelled => RunEventTypes.RunCancelled,
                _ => RunEventTypes.RunFailed
            },
            Level = status == RunStatuses.Completed ? RunEventLevels.Info : status == RunStatuses.Cancelled ? RunEventLevels.Warning : RunEventLevels.Error,
            Message = status switch
            {
                RunStatuses.Completed => $"Run completed in {durationMs} ms",
                RunStatuses.Cancelled => "Run cancelled",
                _ => $"Run failed: {error}"
            },
            Data = new Dictionary<string, JsonNode?>
            {
                ["success"] = status == RunStatuses.Completed,
                ["durationMs"] = durationMs,
                ["error"] = error,
                ["errorType"] = errorType
            }
        };
    }

    // ── Suspended runs ───────────────────────────────────────────────────────

    /// <summary>True when the record's context is still where it was stored.</summary>
    private bool IsResumable(SuspendedRunRecord record)
        => record.PackageId != null && (record.ContextStorage == "memory"
            ? _contexts.Contains(record.CorrelationId)
            : record.ContextDirectory is { Length: > 0 } dir && !dir.Contains("${", StringComparison.Ordinal)
              && Directory.Exists(dir)
              && File.Exists(new FilePipelineContextStorage(dir).GetFilePath(record.CorrelationId)));

    private static string UnavailableMessage(SuspendedRunRecord record)
        => record.PackageId == null
            ? $"Suspended run '{record.RunId}' comes from the old workspace format and is not linked to a package: run the workspace migration first."
            : record.ContextStorage == "memory"
            ? $"The context of suspended run '{record.RunId}' is no longer available: Storage.Context is 'memory', which does not "
              + "survive a restart of the backend (or of the CLI process). Cancel the run to discard it; to resume runs after a restart, "
              + "set Storage.Context to 'file' with a Directory."
            : $"The context of suspended run '{record.RunId}' is no longer in '{record.ContextDirectory}'. Cancel the run to discard it.";

    private void DeleteStoredContext(SuspendedRunRecord record)
    {
        if (record.ContextStorage == "memory")
        {
            _contexts.Delete(record.CorrelationId);
        }
        else if (record.ContextDirectory is { Length: > 0 } dir && !dir.Contains("${", StringComparison.Ordinal) && Directory.Exists(dir))
        {
            new FilePipelineContextStorage(dir).DeleteAsync(record.CorrelationId, CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    private async Task DeleteContextAsync(ServiceProvider services, string correlationId)
    {
        try
        {
            await services.GetRequiredService<IPipelineContextStorage>().DeleteAsync(correlationId, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "The stored context {CorrelationId} could not be deleted", correlationId);
        }
    }

    private static RunInfo FromRecord(SuspendedRunRecord record) => new()
    {
        RunId = record.RunId,
        Workflow = record.PackageName,
        PackageId = record.PackageId,
        Status = RunStatuses.Suspended,
        StartedAt = record.StartedAt,
        FinishedAt = record.SuspendedAt,
        Suspension = record.Suspension,
        ResumedFrom = record.ResumedFrom
    };

    /// <summary>Forgets the oldest finished runs beyond <see cref="WorkflowDesignerOptions.MaxRetainedRuns"/>. Under the lock.</summary>
    private void Trim()
    {
        List<Run> finished = [.. _runs.Values.Where(r => r.Info != null).OrderBy(r => r.StartedAt)];
        for (int i = 0; i < finished.Count - Math.Max(0, options.MaxRetainedRuns); i++)
        {
            _runs.Remove(finished[i].Id);
        }
    }

    private static RunInfo Snapshot(Run run) => run.Info ?? new RunInfo
    {
        RunId = run.Id,
        Workflow = run.Workflow,
        Status = RunStatuses.Running,
        StartedAt = run.StartedAt,
        ResumedFrom = run.ResumedFrom
    };

    private static JsonNode? ToJson(object? value) => value switch
    {
        null => null,
        JToken token => JsonNode.Parse(token.ToString(Formatting.None)),
        string text => JsonValue.Create(text),
        _ => JsonNode.Parse(JsonConvert.SerializeObject(value))
    };
}

/// <summary>What a finished (or suspended) run leaves for a session turn.</summary>
/// <param name="Info">Its final state.</param>
/// <param name="Memory">The user keys of its final context (<see cref="SessionMemory"/>); null unless it completed.</param>
/// <param name="MemoryWarnings">Keys left out of <paramref name="Memory"/> and why.</param>
/// <param name="Usage">Tokens and cost of its <c>llm.response</c> events.</param>
/// <param name="DurationMs">Execution time.</param>
internal sealed record RunOutcome(RunInfo Info, JsonObject? Memory, IReadOnlyList<string> MemoryWarnings, RunUsage Usage, long DurationMs);
