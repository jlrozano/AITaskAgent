using System.Security.Cryptography;
using System.Text;

namespace WorkflowDesigner.Core.Workspace;

/// <summary>
/// AES-256-GCM with a key derived from the master password (specification §5.2): PBKDF2-HMAC-SHA256, a salt per
/// configuration, and <c>enc:v2:&lt;salt&gt;.&lt;iterations&gt;.&lt;base64(nonce[12] | tag[16] | ciphertext)&gt;</c> as text form. The
/// associated data is the constant <c>WorkflowDesigner.Secret.v2</c>; the nonce is random per value. The derived key is
/// cached by <see cref="MasterKeyProvider"/> per (salt, iterations), so decrypting ten keys of a configuration costs one
/// derivation.
/// </summary>
public sealed class PasswordSecretProtector : ISecretProtector
{
    /// <summary>PBKDF2 iterations of new values (OWASP's recommendation for HMAC-SHA256).</summary>
    public const int DefaultIterations = 600_000;

    /// <summary>Fewest iterations a value may declare to be readable (guards against garbage, not a security floor for writing).</summary>
    public const int MinIterations = 1_000;

    /// <summary>Most iterations a value may declare to be readable (a hostile package cannot make a read take minutes).</summary>
    public const int MaxIterations = 10_000_000;

    /// <summary>Bytes of the salt.</summary>
    public const int SaltSize = 16;

    /// <summary>Bytes of the nonce.</summary>
    public const int NonceSize = 12;

    /// <summary>Bytes of the authentication tag.</summary>
    public const int TagSize = 16;

    private static readonly byte[] AssociatedData = Encoding.UTF8.GetBytes("WorkflowDesigner.Secret.v2");

    private readonly MasterKeyProvider _keys;

    /// <summary>A protector for one configuration: its <paramref name="salt"/> and the iterations its values declare.</summary>
    /// <param name="keys">Where the password lives (the key is derived and cached there).</param>
    /// <param name="salt">The configuration's 16-byte salt.</param>
    /// <param name="iterations">PBKDF2 iterations; <see cref="MasterKeyProvider.Iterations"/> when writing.</param>
    public PasswordSecretProtector(MasterKeyProvider keys, byte[] salt, int iterations)
    {
        _keys = keys ?? throw new ArgumentNullException(nameof(keys));
        ArgumentNullException.ThrowIfNull(salt);
        if (salt.Length != SaltSize)
        {
            throw new ArgumentException($"The salt must be {SaltSize} bytes.", nameof(salt));
        }

        if (iterations < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(iterations));
        }

        Salt = (byte[])salt.Clone();
        Iterations = iterations;
    }

    /// <summary>The salt of the configuration.</summary>
    public byte[] Salt { get; }

    /// <summary>The iterations of the values this protector writes.</summary>
    public int Iterations { get; }

    /// <summary>A new random salt.</summary>
    public static byte[] NewSalt() => RandomNumberGenerator.GetBytes(SaltSize);

    /// <summary>
    /// <c>nonce | tag | ciphertext</c> of <paramref name="plaintext"/>.
    /// </summary>
    /// <exception cref="SecretsLockedException">No master password is unlocked.</exception>
    public byte[] Protect(byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        byte[] key = KeyOrThrow();
        byte[] output = new byte[NonceSize + TagSize + plaintext.Length];
        RandomNumberGenerator.Fill(output.AsSpan(0, NonceSize));
        using AesGcm aes = new(key, TagSize);
        aes.Encrypt(output.AsSpan(0, NonceSize), plaintext, output.AsSpan(NonceSize + TagSize), output.AsSpan(NonceSize, TagSize), AssociatedData);
        return output;
    }

    /// <summary>Decrypts what <see cref="Protect"/> produced.</summary>
    /// <exception cref="SecretsLockedException">No master password is unlocked.</exception>
    /// <exception cref="CryptographicException">Altered, or encrypted with another password or salt.</exception>
    public byte[] Unprotect(byte[] protectedData)
    {
        ArgumentNullException.ThrowIfNull(protectedData);
        if (protectedData.Length < NonceSize + TagSize)
        {
            throw new CryptographicException("The encrypted value is too short.");
        }

        byte[] key = KeyOrThrow();
        byte[] plaintext = new byte[protectedData.Length - NonceSize - TagSize];
        using AesGcm aes = new(key, TagSize);
        aes.Decrypt(
            protectedData.AsSpan(0, NonceSize),
            protectedData.AsSpan(NonceSize + TagSize),
            protectedData.AsSpan(NonceSize, TagSize),
            plaintext,
            AssociatedData);
        return plaintext;
    }

    /// <summary>The text form <c>enc:v2:&lt;salt&gt;.&lt;iterations&gt;.&lt;payload&gt;</c> of a payload this protector produced.</summary>
    public string Format(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return $"{ApiKeySecrets.PrefixV2}{ToBase64Url(Salt)}.{Iterations.ToString(System.Globalization.CultureInfo.InvariantCulture)}.{Convert.ToBase64String(payload)}";
    }

    internal static string ToBase64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] FromBase64Url(string text)
    {
        string padded = text.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
        return Convert.FromBase64String(padded);
    }

    private byte[] KeyOrThrow()
        => _keys.TryDeriveKey(Salt, Iterations, out byte[] key) ? key : throw new SecretsLockedException(string.Empty, "esta operación");
}

/// <summary>
/// The master password of the process (specification §5.4), held in memory only. It comes from the host configuration
/// (<c>WorkflowDesigner:MasterKey</c>, or the CLI's <c>--key</c>/<c>--key-file</c> handed over through
/// <see cref="WorkflowDesignerOptions.MasterKey"/>), from the <c>WORKFLOW_DESIGNER_KEY</c> environment variable, or from
/// <see cref="Unlock"/> (the UI's lock dialog). <see cref="Lock"/> forgets it, whatever its source. The keys derived from
/// it (600 000 PBKDF2 iterations each, ~0.3 s) are cached per (salt, iterations) until the password is forgotten.
/// </summary>
/// <remarks>
/// The iteration count of new values is fixed at <see cref="PasswordSecretProtector.DefaultIterations"/>; there is no user
/// setting to lower it (tests inside this assembly's friends can inject another one).
/// </remarks>
public sealed class MasterKeyProvider
{
    /// <summary>The environment variable that holds the master password.</summary>
    public const string EnvironmentVariable = "WORKFLOW_DESIGNER_KEY";

    /// <summary><see cref="Source"/> when the password came from <c>WORKFLOW_DESIGNER_KEY</c>.</summary>
    public const string FromEnvironment = "environment";

    /// <summary><see cref="Source"/> when it came from the host configuration (<c>WorkflowDesigner:MasterKey</c> or the CLI's flags).</summary>
    public const string FromConfiguration = "configuration";

    /// <summary><see cref="Source"/> when it was entered with <see cref="Unlock"/>.</summary>
    public const string FromSession = "session";

    /// <summary>The plaintext of every <c>Secrets.Verifier</c>.</summary>
    internal const string VerifierText = "workflow-designer-verifier";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);
    private byte[]? _password;
    private string? _source;

    /// <summary>
    /// A provider that takes the password from <paramref name="configuredPassword"/> when it is not empty, and otherwise
    /// from the <c>WORKFLOW_DESIGNER_KEY</c> environment variable; locked when neither is set.
    /// </summary>
    public MasterKeyProvider(string? configuredPassword = null)
        : this(configuredPassword, Environment.GetEnvironmentVariable, PasswordSecretProtector.DefaultIterations)
    {
    }

    internal MasterKeyProvider(string? configuredPassword, Func<string, string?>? environment, int iterations)
    {
        Iterations = iterations;
        if (!string.IsNullOrEmpty(configuredPassword))
        {
            SetPassword(configuredPassword, FromConfiguration);
        }
        else if (environment?.Invoke(EnvironmentVariable) is { Length: > 0 } fromEnvironment)
        {
            SetPassword(fromEnvironment, FromEnvironment);
        }
    }

    /// <summary>A provider unlocked with <paramref name="password"/> (source <c>session</c>); for rekeying a file or a test.</summary>
    public static MasterKeyProvider ForPassword(string password) => ForPassword(password, PasswordSecretProtector.DefaultIterations);

    internal static MasterKeyProvider ForPassword(string password, int iterations)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        MasterKeyProvider provider = new(null, null, iterations);
        provider.SetPassword(password, FromSession);
        return provider;
    }

    /// <summary>PBKDF2 iterations of the values this provider's protectors write.</summary>
    public int Iterations { get; }

    /// <summary>True when a password is held.</summary>
    public bool IsUnlocked
    {
        get
        {
            lock (_gate)
            {
                return _password != null;
            }
        }
    }

    /// <summary><c>environment</c>, <c>configuration</c> or <c>session</c>; null when locked.</summary>
    public string? Source
    {
        get
        {
            lock (_gate)
            {
                return _source;
            }
        }
    }

    /// <summary>
    /// Holds <paramref name="password"/> (source <c>session</c>). With <paramref name="verifiers"/> (the
    /// <c>Secrets.Verifier</c> values the workspace knows) it must open at least one of them; with none (the first time) any
    /// password is accepted. Nothing changes when it is refused.
    /// </summary>
    /// <exception cref="WrongMasterKeyException">It opens none of the verifiers.</exception>
    public void Unlock(string password, IEnumerable<string>? verifiers = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        List<string> usable = [.. (verifiers ?? []).Where(v => ApiKeySecrets.TryParseV2(v, out _, out _, out _)).Distinct(StringComparer.Ordinal)];
        MasterKeyProvider probe = ForPassword(password, Iterations);
        if (usable.Count > 0 && !usable.Any(probe.Opens))
        {
            throw new WrongMasterKeyException();
        }

        lock (_gate)
        {
            Forget();
            SetPassword(password, FromSession);
            lock (probe._gate)
            {
                foreach ((string id, byte[] key) in probe._keys)
                {
                    _keys[id] = (byte[])key.Clone();
                }
            }
        }

        probe.Lock();
    }

    /// <summary>Forgets the password (whatever its source) and every derived key.</summary>
    public void Lock()
    {
        lock (_gate)
        {
            Forget();
        }
    }

    /// <summary>True when this provider's password decrypts <paramref name="verifier"/> to the verifier text.</summary>
    internal bool Opens(string verifier)
    {
        if (!ApiKeySecrets.TryParseV2(verifier, out byte[] salt, out int iterations, out byte[] payload))
        {
            return false;
        }

        try
        {
            return Encoding.UTF8.GetString(new PasswordSecretProtector(this, salt, iterations).Unprotect(payload)) == VerifierText;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or SecretsLockedException)
        {
            return false;
        }
    }

    /// <summary>A new <c>Secrets.Verifier</c> for <paramref name="protector"/>'s salt.</summary>
    internal static string NewVerifier(PasswordSecretProtector protector) => ApiKeySecrets.EncryptV2(protector, VerifierText);

    /// <summary>The key for (salt, iterations), derived once; false when locked.</summary>
    internal bool TryDeriveKey(byte[] salt, int iterations, out byte[] key)
    {
        lock (_gate)
        {
            if (_password == null)
            {
                key = [];
                return false;
            }

            string id = $"{Convert.ToBase64String(salt)}.{iterations}";
            if (!_keys.TryGetValue(id, out byte[]? cached))
            {
                cached = Rfc2898DeriveBytes.Pbkdf2(_password, salt, iterations, HashAlgorithmName.SHA256, 32);
                _keys[id] = cached;
            }

            key = cached;
            return true;
        }
    }

    private void SetPassword(string password, string source)
    {
        lock (_gate)
        {
            _password = Encoding.UTF8.GetBytes(password);
            _source = source;
        }
    }

    private void Forget()
    {
        if (_password != null)
        {
            CryptographicOperations.ZeroMemory(_password);
        }

        foreach (byte[] key in _keys.Values)
        {
            CryptographicOperations.ZeroMemory(key);
        }

        _keys.Clear();
        _password = null;
        _source = null;
    }

    /// <summary>Never shows the password.</summary>
    public override string ToString() => $"MasterKeyProvider({Source ?? "locked"})";
}
