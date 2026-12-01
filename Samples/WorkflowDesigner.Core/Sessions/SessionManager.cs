using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Sessions;

/// <summary>
/// Multi-turn sessions over a package (architecture §11). Each turn is a NEW run of <see cref="RunManager"/> (new
/// context: a reused one would serve the steps from its cache) with the session's <c>conversationId</c> and its memory as
/// initial metadata. The turn is completed here, on the server, whether or not anyone follows its events.
/// </summary>
/// <remarks>
/// <para>A turn that suspends stays <c>suspended</c>; resuming its run (<c>POST /runs/{id}/resume</c>, CLI <c>resume</c>)
/// moves the turn to the new run (<c>resumedFrom</c>), discarding it makes it <c>cancelled</c>. This class hears both
/// from <see cref="RunManager"/>, so it must be created (resolved) before runs are resumed or discarded: the hosts do it at
/// start. A resumed attempt that fails or is cancelled while the suspended run is still there takes the turn back to
/// <c>suspended</c> on that run, with the failure in <c>error</c>.</para>
/// <para>Recovery: a <c>running</c> turn whose process ended (restart, CLI that died) is <c>failed</c> on the next read;
/// one of another live process (the CLI while the backend reads) is left alone. A <c>suspended</c> turn whose suspended
/// run no longer exists is <c>cancelled</c>.</para>
/// <para>Writes to one session are serialized within the process; two processes writing the same session at the same
/// moment is last-writer-wins on the whole file.</para>
/// </remarks>
public sealed class SessionManager
{
    private static readonly string CurrentOwner = OwnerOf(Process.GetCurrentProcess());

    private readonly RunManager _runs;
    private readonly PackageStore _packages;
    private readonly WorkflowDesignerOptions _options;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    /// <summary>Run id → the task that completes its turn (until the turn is written).</summary>
    private readonly ConcurrentDictionary<string, Task> _waiters = new(StringComparer.Ordinal);

    public SessionManager(RunManager runs, PackageStore packages, WorkflowDesignerOptions options, ILogger<SessionManager>? logger = null)
    {
        _runs = runs;
        _packages = packages;
        _options = options;
        _logger = logger ?? NullLogger<SessionManager>.Instance;
        Store = new SessionStore(packages.DataDirectory);
        runs.Resumed += OnResumed;
        runs.Discarded += OnDiscarded;
    }

    /// <summary>The session files.</summary>
    public SessionStore Store { get; }

    /// <summary>Creates a session of the package <paramref name="packageId"/> (which must exist) with a new conversation id.</summary>
    /// <exception cref="PackageNotFoundException">The package does not exist.</exception>
    /// <exception cref="DuplicatePackageIdException">Several packages share the id.</exception>
    /// <exception cref="ArgumentException">A title longer than 200 characters.</exception>
    public SessionDto Create(string packageId, string? title = null)
    {
        PackageSummary package = _packages.Get(packageId);
        string workflow = package.Name;

        string? given = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        if (given?.Length > 200)
        {
            throw new ArgumentException("The title is longer than 200 characters.", nameof(title));
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string id;
        do
        {
            id = $"{now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}";
        }
        while (Store.Exists(id));

        SessionDto session = new()
        {
            Id = id,
            Workflow = workflow,
            PackageId = packageId,
            Title = given ?? workflow,
            ConversationId = "sess-" + id,
            CreatedAt = now,
            UpdatedAt = now
        };
        Store.WriteFile(new SessionFile { Session = session, AutoTitle = given == null });
        return session;
    }

    /// <summary>The sessions (of the package <paramref name="packageId"/> when given), most recently active first. Those of a package that is gone are marked <c>orphaned</c>.</summary>
    public IReadOnlyList<SessionSummaryDto> List(string? packageId = null)
    {
        foreach (SessionFile file in Store.ReadAll().Where(f => f.Session.Items.Any(t => t.Status is RunStatuses.Running or RunStatuses.Suspended)))
        {
            Get(file.Session.Id);
        }

        Dictionary<string, string> names = PackageNames();
        return [.. Store.List(packageId).Select(s => s.PackageId != null && names.TryGetValue(s.PackageId, out string? name)
            ? s with { Workflow = name }
            : s with { Orphaned = true })];
    }

    /// <summary>Package id → current name, for the packages that exist and are not ambiguous.</summary>
    private Dictionary<string, string> PackageNames()
        => _packages.List()
            .Where(p => p.Id != null && !p.Problems.Contains("duplicate-id"))
            .ToDictionary(p => p.Id!, p => p.Name, StringComparer.Ordinal);

    /// <summary>The session with the package's current name, or marked orphaned when the package is gone.</summary>
    private SessionDto Enrich(SessionDto session)
    {
        Dictionary<string, string> names = PackageNames();
        return session.PackageId != null && names.TryGetValue(session.PackageId, out string? name)
            ? session with { Workflow = name }
            : session with { Orphaned = true };
    }

    /// <summary>The session, with stale turns resolved (see the remarks).</summary>
    /// <exception cref="InvalidWorkspaceNameException">Invalid id.</exception>
    /// <exception cref="KeyNotFoundException">No such session.</exception>
    public SessionDto Get(string id)
    {
        WorkspaceStore.ValidateName(id);
        SemaphoreSlim gate = Gate(id);
        gate.Wait();
        try
        {
            return Enrich(Load(id).Session);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Deletes a session and, when <paramref name="deleteConversation"/>, its conversation from the current
    /// <c>Storage.Conversation</c>. A suspended turn's run is discarded with it.
    /// </summary>
    /// <exception cref="SessionConflictException">A turn is running.</exception>
    /// <exception cref="KeyNotFoundException">No such session.</exception>
    public async Task DeleteAsync(string id, bool deleteConversation, CancellationToken cancellationToken = default)
    {
        WorkspaceStore.ValidateName(id);
        SemaphoreSlim gate = Gate(id);
        await gate.WaitAsync(cancellationToken);
        SessionDto session;
        try
        {
            session = Load(id).Session;
            if (session.Items.FirstOrDefault(t => t.Status == RunStatuses.Running) is { } running)
            {
                throw new SessionConflictException($"Turn {running.N} of session '{id}' is running (run '{running.RunId}'); cancel it first.");
            }

            Store.Delete(id);
        }
        finally
        {
            gate.Release();
        }

        foreach (TurnDto turn in session.Items.Where(t => t.Status == RunStatuses.Suspended))
        {
            try
            {
                _runs.DiscardSuspended(turn.RunId);
            }
            catch (SuspendedRunConflictException ex)
            {
                _logger.LogWarning("The suspended run {RunId} of deleted session {Session} was not discarded: {Reason}", turn.RunId, id, ex.Message);
            }
        }

        if (deleteConversation)
        {
            _runs.DeleteConversation(session.PackageId, session.ConversationId);
        }
    }

    /// <summary>
    /// Starts the next turn: a run of the session's package as it is now saved (the zip, not the working copy), with
    /// <paramref name="input"/>, the session's conversation and its memory as initial metadata.
    /// </summary>
    /// <exception cref="SessionConflictException">A turn is running or suspended without an answer.</exception>
    /// <exception cref="KeyNotFoundException">No such session.</exception>
    /// <exception cref="PackageNotFoundException">The package is gone (or the session predates packages and was not migrated).</exception>
    /// <remarks>Whatever <see cref="RunManager.StartAsync"/> throws (package gone, does not compile, too many runs) leaves no turn.</remarks>
    /// <param name="id">The session.</param>
    /// <param name="input">Input of the turn.</param>
    /// <param name="cancellationToken">Cancels the start (not the turn once started).</param>
    /// <param name="execTrusted">Whether the host has confirmed the package may run external commands (see <see cref="RunRequest.ExecTrusted"/>).</param>
    public async Task<TurnStartedDto> StartTurnAsync(string id, JsonNode? input, CancellationToken cancellationToken = default, bool execTrusted = false)
    {
        WorkspaceStore.ValidateName(id);
        SemaphoreSlim gate = Gate(id);
        await gate.WaitAsync(cancellationToken);
        try
        {
            SessionFile file = Load(id);
            SessionDto session = file.Session;
            if (session.Items.FirstOrDefault(t => t.Status is RunStatuses.Running or RunStatuses.Suspended) is { } open)
            {
                throw new SessionConflictException(open.Status == RunStatuses.Running
                    ? $"Turn {open.N} of session '{id}' is still running (run '{open.RunId}')."
                    : $"Turn {open.N} of session '{id}' is suspended at step '{open.Suspension?.StepId}': resume run '{open.RunId}' or discard it first.");
            }

            string runId = await _runs.StartAsync(new RunRequest
            {
                PackageId = session.PackageId ?? throw new PackageNotFoundException(session.Workflow),
                Source = PackageSource.Saved,
                ExecTrusted = execTrusted,
                Input = input?.DeepClone(),
                Context = new RunContextRequest
                {
                    ConversationId = session.ConversationId,
                    Metadata = session.Memory.Count == 0 ? null : (JsonObject)session.Memory.DeepClone()
                }
            }, cancellationToken);

            int n = session.Items.Count == 0 ? 1 : session.Items.Max(t => t.N) + 1;
            (JsonNode? storedInput, bool cut) = SessionStore.Truncate(input, _options.MaxTurnValueChars);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            List<TurnDto> items =
            [
                .. session.Items,
                new TurnDto
                {
                    N = n,
                    RunId = runId,
                    Status = RunStatuses.Running,
                    Input = storedInput,
                    InputTruncated = cut ? true : null,
                    StartedAt = now
                }
            ];

            Dictionary<string, string> owners = new(file.Owners) { [Key(n)] = CurrentOwner };
            Store.WriteFile(file with
            {
                AutoTitle = file.AutoTitle && session.Items.Count > 0,
                Owners = owners,
                Session = session with
                {
                    Title = file.AutoTitle && session.Items.Count == 0 && SessionStore.DefaultTitle(input) is { Length: > 0 } title ? title : session.Title,
                    Items = items,
                    UpdatedAt = now
                }
            });

            Follow(id, runId);
            return new TurnStartedDto(n, runId);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Waits until turn <paramref name="n"/> is no longer <c>running</c> (completed, failed, cancelled or suspended) and is
    /// written, and returns the session then.
    /// </summary>
    public async Task<SessionDto> WaitTurnAsync(string id, int n, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            SessionDto session = Get(id);
            TurnDto turn = session.Items.FirstOrDefault(t => t.N == n) ?? throw new KeyNotFoundException($"Session '{id}' has no turn {n}.");
            if (turn.Status != RunStatuses.Running)
            {
                return session;
            }

            if (_waiters.TryGetValue(turn.RunId, out Task? waiter))
            {
                await waiter.WaitAsync(cancellationToken);
            }
            else
            {
                // Run by another process: poll.
                await Task.Delay(500, cancellationToken);
            }
        }
    }

    /// <summary>Waits until the turn of <paramref name="runId"/> (if this process follows one) has been written.</summary>
    public Task WaitWrittenAsync(string runId, CancellationToken cancellationToken = default)
        => _waiters.TryGetValue(runId, out Task? waiter) ? waiter.WaitAsync(cancellationToken) : Task.CompletedTask;

    // ── Following runs ───────────────────────────────────────────────────────

    /// <summary>Completes the turn of <paramref name="runId"/> when the run ends. Called with the session's gate held.</summary>
    private void Follow(string sessionId, string runId)
        => _waiters[runId] = Task.Run(async () =>
        {
            try
            {
                await CompleteAsync(sessionId, runId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Turn of run {RunId} in session {Session} could not be completed", runId, sessionId);
            }
            finally
            {
                _waiters.TryRemove(runId, out _);
            }
        });

    private async Task CompleteAsync(string sessionId, string runId)
    {
        RunOutcome? outcome = null;
        try
        {
            outcome = await _runs.WaitOutcomeAsync(runId);
        }
        catch (KeyNotFoundException)
        {
            // Forgotten before it could be read (MaxRetainedRuns 0): the turn fails with a clear message below.
        }

        SemaphoreSlim gate = Gate(sessionId);
        await gate.WaitAsync();
        try
        {
            SessionFile? file = Store.ReadFile(sessionId);
            TurnDto? turn = file?.Session.Items.FirstOrDefault(t => t.RunId == runId);
            if (file == null || turn == null)
            {
                return; // The session was deleted, or the turn moved on (resumed by another process).
            }

            TurnDto done = outcome == null
                ? turn with { Status = RunStatuses.Failed, Error = $"The state of run '{runId}' is no longer available.", FinishedAt = DateTimeOffset.UtcNow }
                : Apply(turn, outcome);
            SessionDto session = file.Session;
            Dictionary<string, string> owners = new(file.Owners);
            owners.Remove(Key(turn.N));
            Store.WriteFile(file with
            {
                Owners = owners,
                Session = session with
                {
                    Items = [.. session.Items.Select(t => t.N == turn.N ? done : t)],
                    Memory = outcome?.Info.Status == RunStatuses.Completed && outcome.Memory != null ? outcome.Memory : session.Memory,
                    UpdatedAt = DateTimeOffset.UtcNow
                }
            });
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The turn after its run ended: figures added to the earlier attempts', then its status.</summary>
    private TurnDto Apply(TurnDto turn, RunOutcome outcome)
    {
        RunInfo info = outcome.Info;
        RunUsage usage = new RunUsage(turn.PromptTokens, turn.CompletionTokens, turn.CostUsd, 0).Add(outcome.Usage);
        TurnDto counted = turn with
        {
            DurationMs = (turn.DurationMs ?? 0) + outcome.DurationMs,
            PromptTokens = usage.PromptTokens,
            CompletionTokens = usage.CompletionTokens,
            CostUsd = usage.CostUsd,
            FinishedAt = info.FinishedAt ?? DateTimeOffset.UtcNow
        };

        switch (info.Status)
        {
            case RunStatuses.Completed:
                (JsonNode? output, bool cut) = SessionStore.Truncate(info.Result, _options.MaxTurnValueChars);
                return counted with
                {
                    Status = RunStatuses.Completed,
                    Output = output,
                    OutputTruncated = cut ? true : null,
                    Error = null,
                    ErrorType = null,
                    Suspension = null,
                    Warnings = outcome.MemoryWarnings.Count > 0 ? [.. outcome.MemoryWarnings] : null
                };

            case RunStatuses.Suspended:
                return counted with { Status = RunStatuses.Suspended, Suspension = info.Suspension, Error = null, FinishedAt = null };

            default:
                string what = info.Status == RunStatuses.Cancelled ? "was cancelled" : "failed";
                if (turn.ResumedFrom is { } previous && _runs.GetRun(previous) is { Status: RunStatuses.Suspended } still)
                {
                    // A failed or cancelled resume keeps the suspended run: the turn waits on it again.
                    return counted with
                    {
                        Status = RunStatuses.Suspended,
                        RunId = previous,
                        ResumedFrom = still.ResumedFrom,
                        Suspension = still.Suspension,
                        Error = $"Resuming in run '{info.RunId}' {what}" + (info.Error is { Length: > 0 } e ? $": {e}" : ".") + " The turn is still suspended.",
                        FinishedAt = null
                    };
                }

                return counted with
                {
                    Status = info.Status == RunStatuses.Cancelled ? RunStatuses.Cancelled : RunStatuses.Failed,
                    Error = info.Status == RunStatuses.Cancelled ? info.Error : info.Error ?? "The run failed.",
                    ErrorType = info.Status == RunStatuses.Cancelled ? null : info.ErrorType,
                    Suspension = null
                };
        }
    }

    private void OnResumed(string fromRunId, string newRunId)
    {
        UpdateTurnOf(fromRunId, (file, turn) =>
        {
            Follow(file.Session.Id, newRunId);
            return (turn with
            {
                RunId = newRunId,
                ResumedFrom = fromRunId,
                Status = RunStatuses.Running,
                Suspension = null,
                Error = null,
                FinishedAt = null
            }, CurrentOwner);
        });
    }

    private void OnDiscarded(string runId)
        => UpdateTurnOf(runId, (_, turn) => turn.Status == RunStatuses.Suspended
            ? (turn with { Status = RunStatuses.Cancelled, Suspension = null, FinishedAt = DateTimeOffset.UtcNow }, null)
            : (turn, null));

    /// <summary>Finds the session turn of <paramref name="runId"/> (any status) and rewrites it; nothing when no session has it.</summary>
    private void UpdateTurnOf(string runId, Func<SessionFile, TurnDto, (TurnDto Turn, string? Owner)> update)
    {
        if (Store.ReadAll().FirstOrDefault(f => f.Session.Items.Any(t => t.RunId == runId)) is not { } found)
        {
            return;
        }

        string id = found.Session.Id;
        SemaphoreSlim gate = Gate(id);
        gate.Wait();
        try
        {
            SessionFile? file = Store.ReadFile(id);
            if (file?.Session.Items.FirstOrDefault(t => t.RunId == runId) is not { } turn)
            {
                return;
            }

            (TurnDto updated, string? owner) = update(file, turn);
            Dictionary<string, string> owners = new(file.Owners);
            if (owner == null)
            {
                owners.Remove(Key(turn.N));
            }
            else
            {
                owners[Key(turn.N)] = owner;
            }

            Store.WriteFile(file with
            {
                Owners = owners,
                Session = file.Session with
                {
                    Items = [.. file.Session.Items.Select(t => t.N == turn.N ? updated : t)],
                    UpdatedAt = DateTimeOffset.UtcNow
                }
            });
        }
        finally
        {
            gate.Release();
        }
    }

    // ── Recovery ─────────────────────────────────────────────────────────────

    /// <summary>Reads the session and resolves stale turns (writing them back). Called with the session's gate held.</summary>
    private SessionFile Load(string id)
    {
        SessionFile file = Store.ReadFile(id) ?? throw SessionStore.NotFound(id);
        bool changed = false;
        Dictionary<string, string> owners = new(file.Owners);
        List<TurnDto> items = [];
        foreach (TurnDto turn in file.Session.Items)
        {
            TurnDto current = turn;
            if (turn.Status == RunStatuses.Running && IsStale(turn, owners.GetValueOrDefault(Key(turn.N))))
            {
                current = turn with
                {
                    Status = RunStatuses.Failed,
                    Error = "Interrupted by a restart: the process that ran this turn ended before it finished.",
                    FinishedAt = DateTimeOffset.UtcNow
                };
                owners.Remove(Key(turn.N));
            }
            else if (turn.Status == RunStatuses.Suspended && _runs.GetRun(turn.RunId) is not { Status: RunStatuses.Suspended })
            {
                current = turn with { Status = RunStatuses.Cancelled, Suspension = null, Error = $"The suspended run '{turn.RunId}' no longer exists.", FinishedAt = DateTimeOffset.UtcNow };
            }

            changed |= !ReferenceEquals(current, turn);
            items.Add(current);
        }

        if (!changed)
        {
            return file;
        }

        SessionFile updated = file with { Owners = owners, Session = file.Session with { Items = items } };
        Store.WriteFile(updated);
        return updated;
    }

    private bool IsStale(TurnDto turn, string? owner)
    {
        if (owner == CurrentOwner)
        {
            return !_waiters.ContainsKey(turn.RunId) && _runs.GetRun(turn.RunId) is not { Status: RunStatuses.Running };
        }

        return owner == null || !IsAlive(owner);
    }

    private static bool IsAlive(string owner)
    {
        string[] parts = owner.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int pid))
        {
            return false;
        }

        try
        {
            using Process process = Process.GetProcessById(pid);
            return OwnerOf(process) == owner;
        }
        catch (ArgumentException)
        {
            return false; // No process with that id.
        }
        catch (InvalidOperationException)
        {
            return false; // It has exited.
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return true; // Its start time cannot be read: assume it is the one.
        }
    }

    private static string OwnerOf(Process process) => $"{process.Id}:{process.StartTime.ToUniversalTime().Ticks}";

    private static string Key(int n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private SemaphoreSlim Gate(string id) => _locks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
}
