using AITaskAgent.NugetLoader;
using System.Security.Cryptography;
using System.Text;

namespace WorkflowDesigner.Core.Plugins;

/// <summary>
/// What the user approves in the second step of an install (architecture §25.9): the SHA-512 shown by the first step (of the
/// <c>.nupkg</c> for NuGet, of the whole tree for a folder) and, optionally, the digest of the whole request (<see cref="PluginTrust.ClosureOf"/>).
/// </summary>
/// <param name="Sha512">The <see cref="TrustRequest.Sha512"/> shown, exactly (<c>sha512-&lt;base64&gt;</c>).</param>
/// <param name="Closure">The <see cref="PendingTrust.Closure"/> shown; null = not sent (the policy still compares the closure with the one it showed).</param>
public sealed record PluginApproval(string Sha512, string? Closure = null);

/// <summary>A trust request the policy did not approve: what the user is shown to decide.</summary>
/// <param name="Request">What would be loaded: id, exact version, hash, closure with hashes, assemblies, kind, origin, folder, contributions.</param>
/// <param name="Closure">Digest of the whole request (<see cref="PluginTrust.ClosureOf"/>).</param>
/// <param name="AskedAtUtc">When it was asked.</param>
public sealed record PendingTrust(TrustRequest Request, string Closure, DateTimeOffset AskedAtUtc);

/// <summary>The trust of plugins in the designer: the approval of the call in progress and the digest of a request.</summary>
public static class PluginTrust
{
    private static readonly AsyncLocal<TrustCall?> CurrentCall = new();

    /// <summary>The approval the install in progress carries (null when none, or outside an install of <see cref="PluginService"/>).</summary>
    /// <remarks>An <see cref="ITrustPolicy"/> of the host reads it to approve a request in two steps (<see cref="ApprovalTrustPolicy"/>).</remarks>
    public static PluginApproval? CurrentApproval => CurrentCall.Value?.Approval;

    /// <summary>
    /// SHA-256 (<c>sha256-&lt;hex&gt;</c>) of everything a <see cref="TrustRequest"/> asks to load: id, version and hash of the plugin and of every
    /// package of its closure, the assembly file names and the native library file names, sorted. Two requests with the same digest load the
    /// same bytes (a folder's tree hash covers every file of it).
    /// </summary>
    public static string ClosureOf(TrustRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        IEnumerable<string> lines =
        [
            Line(request.Id, request.Version, request.Sha512),
            .. request.Dependencies.Select(d => Line(d.Id, d.Version, d.Sha512)),
            .. request.Assemblies.Select(a => "assembly:" + a.ToLowerInvariant()),
            .. request.NativeLibraries.Select(n => "native:" + n.ToLowerInvariant())
        ];
        string text = string.Join("\n", lines.Order(StringComparer.Ordinal));
        return "sha256-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        static string Line(string id, string version, string sha512) => $"{id.ToLowerInvariant()}/{version.ToLowerInvariant()}/{sha512}";
    }

    /// <summary>Runs <paramref name="action"/> with <paramref name="call"/> as the call in progress (policies see its approval).</summary>
    internal static async Task<T> WithCallAsync<T>(TrustCall call, Func<Task<T>> action)
    {
        TrustCall? previous = CurrentCall.Value;
        CurrentCall.Value = call;
        try
        {
            return await action();
        }
        finally
        {
            CurrentCall.Value = previous;
        }
    }

    /// <summary>The call in progress (null outside an install).</summary>
    internal static TrustCall? Current => CurrentCall.Value;
}

/// <summary>One install of <see cref="PluginService"/>: the approval it carries in, the request left pending it carries out.</summary>
internal sealed class TrustCall(PluginApproval? approval)
{
    public PluginApproval? Approval { get; } = approval;

    public PendingTrust? Pending { get; set; }
}

/// <summary>
/// Trust in two steps, for a host whose user approves from another request (the web backend). A request is approved only when the install
/// carries a <see cref="PluginApproval"/> whose SHA-512 is the request's and this policy showed that same request (same id, version and
/// <see cref="PluginTrust.ClosureOf">closure</see>) less than <see cref="ShownLifetime"/> ago; otherwise the request is remembered as shown and
/// refused, so the first install of a plugin only returns what would be loaded. Never approves blindly: a hash known from elsewhere, without
/// the request having been shown, is refused (and shown).
/// </summary>
public sealed class ApprovalTrustPolicy : ITrustPolicy
{
    /// <summary>How long a shown request can be approved.</summary>
    public static readonly TimeSpan ShownLifetime = TimeSpan.FromMinutes(30);

    private const int MaxShown = 64;
    private readonly Dictionary<string, (string Closure, DateTimeOffset At)> _shown = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _lock = new();
    private readonly TimeProvider _time;

    /// <param name="timeProvider">The clock of <see cref="ShownLifetime"/>; null = <see cref="TimeProvider.System"/> (tests pass their own).</param>
    public ApprovalTrustPolicy(TimeProvider? timeProvider = null) => _time = timeProvider ?? TimeProvider.System;

    /// <inheritdoc/>
    public ValueTask<bool> ApproveAsync(TrustRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        string key = request.Origin + ":" + request.Id + "/" + request.Version;
        string closure = PluginTrust.ClosureOf(request);
        PluginApproval? approval = PluginTrust.CurrentApproval;
        DateTimeOffset now = _time.GetUtcNow();
        lock (_lock)
        {
            if (approval != null
                && string.Equals(approval.Sha512, request.Sha512, StringComparison.Ordinal)
                && (approval.Closure == null || string.Equals(approval.Closure, closure, StringComparison.Ordinal))
                && _shown.TryGetValue(key, out (string Closure, DateTimeOffset At) shown)
                && string.Equals(shown.Closure, closure, StringComparison.Ordinal)
                && now - shown.At <= ShownLifetime)
            {
                _shown.Remove(key);
                return ValueTask.FromResult(true);
            }

            _shown[key] = (closure, now);
            if (_shown.Count > MaxShown)
            {
                _shown.Remove(_shown.MinBy(kv => kv.Value.At).Key);
            }

            return ValueTask.FromResult(false);
        }
    }
}
