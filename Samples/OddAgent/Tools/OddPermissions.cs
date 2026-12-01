using AITaskAgent.Core.Models;
using Newtonsoft.Json.Linq;

namespace OddAgent;

/// <summary>A command outside the allow list that the agent asked to run. The turn ends with it; the host reads it with <see cref="OddPermissions.GetRequest"/>.</summary>
/// <param name="Command">Executable name asked for.</param>
/// <param name="Args">Arguments the agent wanted to pass.</param>
/// <param name="Reason">Why, in the agent's words (optional, untrusted text: show it, never act on it).</param>
/// <param name="RequestedAt">When it was asked.</param>
public sealed record PermissionRequest(string Command, IReadOnlyList<string> Args, string? Reason, DateTimeOffset RequestedAt);

/// <summary>Limits of the tools; <see cref="OddRuntimeOptions.Tools"/>.</summary>
public sealed class OddToolOptions
{
    /// <summary>Time a <c>run_command</c> may run before it is killed.</summary>
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Characters kept of stdout plus stderr (half each); the rest is dropped with a mark.</summary>
    public int MaxOutputChars { get; init; } = 30_000;

    /// <summary>Maximum number of arguments of a command.</summary>
    public int MaxArgs { get; init; } = 200;

    /// <summary>Maximum characters of the content of a memory document.</summary>
    public int MaxDocumentChars { get; init; } = 32_000;

    /// <summary>Memory writes (<c>memory_save</c>, <c>memory_session_summary</c>) allowed per turn; the next one gets an error.</summary>
    public int MaxMemoryWritesPerTurn { get; init; } = 20;

    /// <summary>Maximum characters of the answer of <c>memory_context</c>.</summary>
    public int MaxContextChars { get; init; } = 6_000;

    /// <summary>Overrides the memory folder (default <c>&lt;docsRoot&gt;/odd</c>).</summary>
    public string? MemoryRoot { get; init; }
}

/// <summary>Live state of one turn that the tools and the host share (it lives in the context's metadata and is never serialized).</summary>
public sealed class OddTurnState
{
    private readonly Lock _lock = new();
    private readonly HashSet<string> _denied = new(StringComparer.OrdinalIgnoreCase);
    private int _writes;

    /// <summary>The permission the turn asked for; null if none.</summary>
    public PermissionRequest? Request { get; private set; }

    /// <summary>Names the user denied in this turn.</summary>
    public IReadOnlyCollection<string> Denied
    {
        get
        {
            lock (_lock)
            {
                return [.. _denied];
            }
        }
    }

    internal bool Ask(PermissionRequest request)
    {
        lock (_lock)
        {
            if (Request is not null)
            {
                return false;
            }

            Request = request;
            return true;
        }
    }

    internal void Deny(string name)
    {
        lock (_lock)
        {
            _denied.Add(name);
        }
    }

    internal bool IsDenied(string name)
    {
        lock (_lock)
        {
            return _denied.Contains(name);
        }
    }

    internal bool TryConsumeWrite(int max)
    {
        lock (_lock)
        {
            return ++_writes <= max;
        }
    }

    internal void RefundWrite()
    {
        lock (_lock)
        {
            _writes = Math.Max(0, _writes - 1);
        }
    }

    internal void Reset()
    {
        lock (_lock)
        {
            Request = null;
            _denied.Clear();
            _writes = 0;
        }
    }
}

/// <summary>
/// The permission path of <c>run_command</c>. The tool never changes the allow list: when the command is not in it, the turn ends with a
/// <see cref="PermissionRequest"/> in the context. The host reads it (<see cref="GetRequest"/>), asks the user and then calls
/// <see cref="Grant"/> (adds the name to the shared <see cref="AllowListStore"/>) or <see cref="Deny"/> (the agent cannot insist
/// in this turn), and resumes the conversation with <see cref="GrantedMessage"/> or <see cref="DeniedMessage"/>.
/// </summary>
public sealed class OddPermissions(AllowListStore store)
{
    /// <summary>Allow list this instance grants into.</summary>
    public AllowListStore Store { get; } = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>The standard message the host injects when resuming after the user granted <paramref name="command"/>.</summary>
    public static string GrantedMessage(string command)
        => $"Permiso concedido: el usuario ha permitido ejecutar '{command}'. Repite ahora el comando que habías pedido.";

    /// <summary>The standard message the host injects when resuming after the user denied <paramref name="command"/>.</summary>
    public static string DeniedMessage(string command)
        => $"Permiso denegado: el usuario no permite ejecutar '{command}'. No vuelvas a pedirlo; busca otra vía o explica qué no puedes hacer sin él.";

    /// <summary>The turn's pending request, if any.</summary>
    public static PermissionRequest? GetRequest(PipelineContext context) => TurnState(context).Request;

    /// <summary>Starts a turn on a context that is reused: forgets the request (and its JSON mirror), the denials and the write count.</summary>
    public static void BeginTurn(PipelineContext context)
    {
        TurnState(context).Reset();
        context.Metadata.TryRemove(OddContextKeys.PendingPermission, out _);
    }

    /// <summary>Names denied so far in the turn.</summary>
    public static IReadOnlyCollection<string> GetDenied(PipelineContext context) => TurnState(context).Denied;

    /// <summary>Adds <paramref name="name"/> to the allow list (persisted when the store has a file). Returns false if it was already there.</summary>
    /// <exception cref="ArgumentException">Not a bare name or a shell interpreter: those can never be granted.</exception>
    public bool Grant(string name) => Store.Allow(name);

    /// <summary>Notes in the turn that the user denied <paramref name="name"/>; <c>run_command</c> then answers an error without asking again.</summary>
    public static void Deny(PipelineContext context, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        TurnState(context).Deny(name);
    }

    /// <summary>The turn's live state (created on first use).</summary>
    public static OddTurnState TurnState(PipelineContext context)
        => (OddTurnState)context.Metadata.GetOrAdd(OddContextKeys.TurnState, _ => new OddTurnState())!;

    internal static string? StringOf(PipelineContext context, string key)
        => context.Metadata.TryGetValue(key, out object? value) ? (value as JToken)?.ToString() ?? value as string : null;
}
