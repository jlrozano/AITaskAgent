using AITaskAgent.Core.Steps;

namespace OddAgent;

/// <summary>
/// The default <see cref="IExecStepPolicy"/> of <see cref="OddRuntime"/> (decision 3 of the phase 1): an allow list of executable
/// <b>names</b>, never of commands with arguments (allowing <c>dotnet</c> allows whatever <c>dotnet</c> does). The names are checked
/// without a shell in the way: the executable must be a bare name (no path separators, no extension games), and the command always runs in
/// the repository root, whatever working directory the step asked for.
/// </summary>
/// <remarks>
/// The list is an <see cref="AllowListStore"/>, live and shared with <c>run_command</c>: what the host grants (<see cref="Allow"/> or <see cref="OddPermissions.Grant"/>)
/// is valid for both, and it is persisted when the store has a file. Shell interpreters (<see cref="CommandNames.Blocked"/>) are refused even if the list holds them.
/// </remarks>
public sealed class AllowListExecPolicy : IExecStepPolicy
{
    /// <summary>The names <c>dotnet</c> and <c>git</c> the package's workflow needs.</summary>
    public static IReadOnlyList<string> DefaultNames => AllowListStore.DefaultNames;

    /// <summary>Creates the policy over its own in-memory list.</summary>
    /// <param name="repoRoot">Directory every command runs in.</param>
    /// <param name="allowedNames">Executable names allowed (defaults to <see cref="DefaultNames"/>).</param>
    public AllowListExecPolicy(string repoRoot, IEnumerable<string>? allowedNames = null)
        : this(repoRoot, new AllowListStore(null, allowedNames))
    {
    }

    /// <summary>Creates the policy over a (possibly persistent, possibly shared) <see cref="AllowListStore"/>.</summary>
    public AllowListExecPolicy(string repoRoot, AllowListStore store)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        RepoRoot = repoRoot;
        Store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>Directory every command runs in.</summary>
    public string RepoRoot { get; }

    /// <summary>The list this policy reads.</summary>
    public AllowListStore Store { get; }

    /// <summary>The names allowed now.</summary>
    public IReadOnlyList<string> Names => Store.Names;

    /// <summary>Allows an executable name from now on (a bare name; a path, an empty text or a shell interpreter is refused).</summary>
    public void Allow(string name) => Store.Allow(name);

    /// <summary>
    /// The file a bare name would start from the places <c>CreateProcess</c> searches before <c>PATH</c> (the application's base folder and the host's current directory),
    /// or null. <c>ExecStep</c> of the framework starts <c>dotnet</c> and <c>git</c> by bare name and the policy cannot change the executable, so the policy
    /// refuses the command when such a planted file exists (the agent writes inside the repository, which may be, or contain, the current directory).
    /// Windows only: other systems do not search the current directory.
    /// </summary>
    internal static string? ShadowedBy(string name, IEnumerable<string>? directories = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        string file = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";
        foreach (string dir in directories ?? [AppContext.BaseDirectory, Environment.CurrentDirectory])
        {
            if (!string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, file)))
            {
                return Path.Combine(dir, file);
            }
        }

        return null;
    }

    /// <inheritdoc/>
    public Task<ExecStepPolicyDecision> EvaluateAsync(ExecRequest request, CancellationToken cancellationToken)
    {
        if (!CommandNames.IsBare(request.Executable))
        {
            return Task.FromResult(ExecStepPolicyDecision.Deny($"'{request.Executable}' is not a bare executable name (no paths allowed)."));
        }

        if (CommandNames.IsBlocked(request.Executable))
        {
            return Task.FromResult(ExecStepPolicyDecision.Deny($"'{request.Executable}' is a shell interpreter and is never allowed."));
        }

        if (Store.Contains(request.Executable) && ShadowedBy(request.Executable) is { } shadow)
        {
            return Task.FromResult(ExecStepPolicyDecision.Deny(
                $"'{request.Executable}' would start '{shadow}' (Windows looks in the application folder and in the host's current directory before PATH). Remove that file or move the host."));
        }

        return Task.FromResult(Store.Contains(request.Executable)
            ? ExecStepPolicyDecision.AllowIn(RepoRoot)
            : ExecStepPolicyDecision.Deny($"'{request.Executable}' is not in the allow list ({string.Join(", ", Names)}); ask the user for permission."));
    }
}
