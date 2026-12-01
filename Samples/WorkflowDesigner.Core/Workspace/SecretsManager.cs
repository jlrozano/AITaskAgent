using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Library;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesigner.Core.Workspace;

/// <summary>What <c>GET /api/secrets/status</c> returns (specification §5.4).</summary>
public sealed record SecretsStatus
{
    /// <summary>True when a master password is held.</summary>
    [JsonPropertyName("unlocked")]
    public bool Unlocked { get; init; }

    /// <summary><c>environment</c>, <c>configuration</c> or <c>session</c>; null when locked.</summary>
    [JsonPropertyName("source")]
    public string? Source { get; init; }

    /// <summary>True when some package or library configuration of the workspace holds an encrypted secret.</summary>
    [JsonPropertyName("hasEncryptedSecrets")]
    public bool HasEncryptedSecrets { get; init; }

    /// <summary>True when the workspace knows no verifier yet: the first password is being chosen, so the dialog asks for it twice and warns that losing it means typing every key again.</summary>
    [JsonPropertyName("firstTime")]
    public bool FirstTime { get; init; }
}

/// <summary>
/// Unlock, lock and status of the master password (specification §5.4) for the hosts: the password is validated against the
/// <c>Secrets.Verifier</c> of every saved package and library configuration, and held in memory only (<see cref="MasterKeyProvider"/>).
/// </summary>
public sealed class SecretsManager(MasterKeyProvider keys, PackageStore packages, LibraryStore library)
{
    /// <summary>The current state.</summary>
    public SecretsStatus Status()
        => new()
        {
            Unlocked = keys.IsUnlocked,
            Source = keys.Source,
            HasEncryptedSecrets = packages.HasEncryptedSecrets() || library.HasEncryptedSecrets(),
            FirstTime = KnownVerifiers().Count == 0
        };

    /// <summary>
    /// Holds <paramref name="password"/> for the process. Once the workspace has verifiers it must open at least one (a workspace with
    /// several passwords accepts any of them; each package checks its own verifier when it is used); the first time any password is
    /// accepted.
    /// </summary>
    /// <exception cref="WrongMasterKeyException">It opens none of the verifiers (HTTP 422, <c>wrong_master_key</c>); nothing changed.</exception>
    public void Unlock(string password) => keys.Unlock(password, KnownVerifiers());

    /// <summary>Forgets the password and every derived key.</summary>
    public void Lock() => keys.Lock();

    /// <summary>The verifiers of the saved packages and library configurations.</summary>
    public IReadOnlyList<string> KnownVerifiers()
        => [.. packages.KnownVerifiers().Concat(library.KnownVerifiers()).Distinct(StringComparer.Ordinal)];
}
