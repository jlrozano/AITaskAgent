using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace WorkflowDesigner.Core.Workspace;

/// <summary>
/// Encrypts and decrypts API keys for the current OS user (the <c>enc:v1:</c> values of a package's <c>config.json</c>, read
/// only for migration; new keys are <c>enc:v2:</c>, see <see cref="SecretProtectors"/>). Every call to
/// <see cref="Protect"/> uses fresh randomness, and the output is authenticated.
/// </summary>
public interface ISecretProtector
{
    /// <summary>Encrypts <paramref name="plaintext"/>.</summary>
    byte[] Protect(byte[] plaintext);

    /// <summary>Decrypts what <see cref="Protect"/> produced.</summary>
    /// <exception cref="CryptographicException">The data was altered, or was encrypted by another user or machine.</exception>
    byte[] Unprotect(byte[] protectedData);
}

/// <summary>
/// The protector of the current OS user: DPAPI on Windows, AES-GCM with a per-user key file elsewhere. Since P2 it only
/// reads <c>enc:v1:</c> values (migration); new secrets use <see cref="PasswordSecretProtector"/> (<c>enc:v2:</c>).
/// </summary>
public static class SecretProtectors
{
    /// <summary>
    /// DPAPI (<c>CurrentUser</c>) on Windows; otherwise <see cref="AesGcmSecretProtector"/> over
    /// <see cref="DefaultKeyFile"/>, created on first use.
    /// </summary>
    public static ISecretProtector ForCurrentUser()
        => OperatingSystem.IsWindows() ? new DpapiSecretProtector() : AesGcmSecretProtector.FromKeyFile(DefaultKeyFile);

    /// <summary>
    /// Key file of the non-Windows protector, outside any workspace: <c>~/.config/WorkflowDesigner/secret.key</c>
    /// (the user's configuration folder; <c>%APPDATA%</c> on Windows, where it is not used by default).
    /// </summary>
    public static string DefaultKeyFile { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "WorkflowDesigner", "secret.key");
}

/// <summary>Windows DPAPI scoped to the current user, with an entropy proper to this application.</summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiSecretProtector : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("WorkflowDesigner.ApiKey.v1");

    /// <inheritdoc/>
    public byte[] Protect(byte[] plaintext) => ProtectedData.Protect(plaintext, Entropy, DataProtectionScope.CurrentUser);

    /// <inheritdoc/>
    public byte[] Unprotect(byte[] protectedData) => ProtectedData.Unprotect(protectedData, Entropy, DataProtectionScope.CurrentUser);
}

/// <summary>
/// AES-256-GCM with a fixed key: <c>nonce (12) | tag (16) | ciphertext</c>, a random nonce per value and the
/// application name as associated data.
/// </summary>
public sealed class AesGcmSecretProtector : ISecretProtector
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] AssociatedData = Encoding.UTF8.GetBytes("WorkflowDesigner.ApiKey.v1");
    private readonly Lazy<byte[]> _key;

    /// <summary>A protector over a 256-bit key.</summary>
    public AesGcmSecretProtector(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != 32)
        {
            throw new ArgumentException("The key must be 256 bits (32 bytes).", nameof(key));
        }

        byte[] copy = (byte[])key.Clone();
        _key = new Lazy<byte[]>(() => copy);
    }

    private AesGcmSecretProtector(Func<byte[]> key) => _key = new Lazy<byte[]>(key, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// A protector whose key lives in <paramref name="path"/>: read on first use, or created then with 32 random bytes
    /// (folder and file readable by the user only, where the OS supports Unix permissions).
    /// </summary>
    public static AesGcmSecretProtector FromKeyFile(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return new AesGcmSecretProtector(() => LoadOrCreateKey(path));
    }

    /// <inheritdoc/>
    public byte[] Protect(byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        byte[] output = new byte[NonceSize + TagSize + plaintext.Length];
        Span<byte> nonce = output.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using AesGcm aes = new(_key.Value, TagSize);
        aes.Encrypt(nonce, plaintext, output.AsSpan(NonceSize + TagSize), output.AsSpan(NonceSize, TagSize), AssociatedData);
        return output;
    }

    /// <inheritdoc/>
    public byte[] Unprotect(byte[] protectedData)
    {
        ArgumentNullException.ThrowIfNull(protectedData);
        if (protectedData.Length < NonceSize + TagSize)
        {
            throw new CryptographicException("The encrypted value is too short.");
        }

        byte[] plaintext = new byte[protectedData.Length - NonceSize - TagSize];
        using AesGcm aes = new(_key.Value, TagSize);
        aes.Decrypt(
            protectedData.AsSpan(0, NonceSize),
            protectedData.AsSpan(NonceSize + TagSize),
            protectedData.AsSpan(NonceSize, TagSize),
            plaintext,
            AssociatedData);
        return plaintext;
    }

    private static byte[] LoadOrCreateKey(string path)
    {
        if (File.Exists(path))
        {
            return ReadKey(path);
        }

        string? folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (folder != null)
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(folder);
            }
            else
            {
                Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        byte[] key = RandomNumberGenerator.GetBytes(32);
        FileStreamOptions create = new() { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            create.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            using FileStream stream = new(path, create);
            stream.Write(key);
            return key;
        }
        catch (IOException) when (File.Exists(path))
        {
            // Another process created it first: use that one.
            return ReadKey(path);
        }
    }

    private static byte[] ReadKey(string path)
    {
        byte[] key = File.ReadAllBytes(path);
        return key.Length == 32
            ? key
            : throw new CryptographicException($"The key file '{path}' is not a 256-bit key; delete it and enter the API keys again.");
    }
}

/// <summary>Why a secret could not be read.</summary>
public enum SecretFailure
{
    /// <summary>An <c>enc:v1:</c> value that this user or machine cannot decrypt (or that was altered).</summary>
    Undecryptable,

    /// <summary>An <c>enc:v2:</c> value and no master password is unlocked (423, <c>secrets_locked</c>).</summary>
    Locked,

    /// <summary>The master password does not open this configuration: its verifier does not decrypt (422, <c>wrong_master_key</c>).</summary>
    WrongMasterKey,

    /// <summary>The verifier decrypts but this value does not: it was altered or encrypted with another password (422, <c>secret_tampered</c>).</summary>
    Tampered
}

/// <summary>
/// A stored secret could not be decrypted. The message never contains the secret, its ciphertext nor the password; it names
/// the provider (or MCP server) only. <see cref="Reason"/> and <see cref="Code"/> tell the cases apart.
/// </summary>
public class ApiKeyDecryptionException : Exception
{
    /// <summary>An <c>enc:v1:</c> value that does not decrypt (another user or machine, or altered).</summary>
    public ApiKeyDecryptionException(string provider, Exception? inner = null)
        : this(
            provider,
            SecretFailure.Undecryptable,
            $"Cannot decrypt the API key of provider '{provider}': it was encrypted by another user or on another machine, or "
            + "the value was altered. Enter the key again in the designer's environment (or use a ${VARIABLE} reference).",
            inner)
    {
    }

    /// <summary>For the typed cases of the v2 format.</summary>
    protected ApiKeyDecryptionException(string provider, SecretFailure reason, string message, Exception? inner = null)
        : base(message, inner)
    {
        Provider = provider;
        Reason = reason;
    }

    /// <summary>Name of the provider (or label of the MCP value) whose secret failed; empty when the failure is not about one value.</summary>
    public string Provider { get; }

    /// <summary>Which case this is.</summary>
    public SecretFailure Reason { get; }

    /// <summary>Stable code for APIs and the CLI: <c>secret_undecryptable</c>, <c>secrets_locked</c>, <c>wrong_master_key</c> or <c>secret_tampered</c>.</summary>
    public string Code => Reason switch
    {
        SecretFailure.Locked => "secrets_locked",
        SecretFailure.WrongMasterKey => "wrong_master_key",
        SecretFailure.Tampered => "secret_tampered",
        _ => "secret_undecryptable"
    };

    /// <summary>A value that does not decrypt although the verifier does (altered, or encrypted with another password).</summary>
    internal static ApiKeyDecryptionException Tampered(string provider, string subject, Exception? inner = null)
        => new(provider, SecretFailure.Tampered, $"El valor de {subject} está alterado o se cifró con otra contraseña.", inner);
}

/// <summary>
/// An <c>enc:v2:</c> secret was needed and no master password is unlocked (HTTP 423, code <c>secrets_locked</c>; CLI exit code 2).
/// </summary>
public sealed class SecretsLockedException(string provider, string subject)
    : ApiKeyDecryptionException(
        provider,
        SecretFailure.Locked,
        $"Claves bloqueadas: {subject} usa una clave cifrada con la contraseña maestra y no hay ninguna desbloqueada. Introduce la contraseña maestra "
        + "(variable WORKFLOW_DESIGNER_KEY, --key-file, --key o el candado de la interfaz).");

/// <summary>
/// The master password does not open this package: the verifier of its configuration does not decrypt (HTTP 422, code
/// <c>wrong_master_key</c>; CLI exit code 2). Nothing else is decrypted.
/// </summary>
public sealed class WrongMasterKeyException()
    : ApiKeyDecryptionException(string.Empty, SecretFailure.WrongMasterKey, "Contraseña maestra incorrecta para este paquete.");

/// <summary>The <c>enc:v1:&lt;base64&gt;</c> and <c>enc:v2:...</c> forms of an encrypted secret.</summary>
public static class ApiKeySecrets
{
    /// <summary>Prefix of a secret encrypted for the current OS user (<c>enc:v1:</c>); read only, for migration.</summary>
    public const string Prefix = "enc:v1:";

    /// <summary>Prefix of a portable secret encrypted with the master password (<c>enc:v2:</c>).</summary>
    public const string PrefixV2 = "enc:v2:";

    /// <summary>True when <paramref name="value"/> is in an encrypted form, v1 or v2 (it may still fail to decrypt).</summary>
    public static bool IsEncrypted(string? value) => IsV1(value) || IsV2(value);

    /// <summary>True for an <c>enc:v1:</c> value.</summary>
    public static bool IsV1(string? value) => value != null && value.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>True for an <c>enc:v2:</c> value.</summary>
    public static bool IsV2(string? value) => value != null && value.StartsWith(PrefixV2, StringComparison.Ordinal);

    /// <summary>The <c>enc:v1:</c> form of <paramref name="plaintext"/>.</summary>
    public static string Encrypt(ISecretProtector protector, string plaintext)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(plaintext);
        return Prefix + Convert.ToBase64String(protector.Protect(Encoding.UTF8.GetBytes(plaintext)));
    }

    /// <summary>The <c>enc:v2:</c> form of <paramref name="plaintext"/> with the salt and iterations of <paramref name="protector"/>.</summary>
    public static string EncryptV2(PasswordSecretProtector protector, string plaintext)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(plaintext);
        return protector.Format(protector.Protect(Encoding.UTF8.GetBytes(plaintext)));
    }

    /// <summary>The key inside an <c>enc:v1:</c> value.</summary>
    /// <exception cref="ApiKeyDecryptionException">Not valid base64, altered, from another user or machine, or an <c>enc:v2:</c> value (needs <see cref="MasterKeyProvider"/>).</exception>
    public static string Decrypt(ISecretProtector protector, string provider, string value)
    {
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(value);
        if (IsV2(value))
        {
            throw new SecretsLockedException(provider, $"el proveedor '{provider}'");
        }

        try
        {
            return Encoding.UTF8.GetString(protector.Unprotect(Convert.FromBase64String(value[Prefix.Length..])));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            // The inner exception is kept for diagnosis; neither its message nor ours contains the value.
            throw new ApiKeyDecryptionException(provider, ex);
        }
    }

    /// <summary>
    /// Decrypts a v1 or v2 value: v1 with the user's <paramref name="legacy"/> protector, v2 with the master password
    /// (<paramref name="keys"/>). Verifier checks are the caller's (<see cref="ConfigStore"/>).
    /// </summary>
    /// <exception cref="SecretsLockedException">A v2 value and no password unlocked.</exception>
    /// <exception cref="ApiKeyDecryptionException">Altered or not decryptable.</exception>
    public static string Decrypt(ISecretProtector legacy, MasterKeyProvider? keys, string provider, string value)
        => IsV2(value) ? DecryptV2(keys, provider, $"el proveedor '{provider}'", value) : Decrypt(legacy, provider, value);

    /// <summary>The text inside an <c>enc:v2:</c> value.</summary>
    /// <exception cref="SecretsLockedException">No password unlocked.</exception>
    /// <exception cref="ApiKeyDecryptionException">Altered, malformed, or encrypted with another password (<see cref="SecretFailure.Tampered"/>).</exception>
    public static string DecryptV2(MasterKeyProvider? keys, string provider, string subject, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (keys is not { IsUnlocked: true })
        {
            throw new SecretsLockedException(provider, subject);
        }

        if (!TryParseV2(value, out byte[] salt, out int iterations, out byte[] payload))
        {
            throw ApiKeyDecryptionException.Tampered(provider, subject);
        }

        try
        {
            return Encoding.UTF8.GetString(new PasswordSecretProtector(keys, salt, iterations).Unprotect(payload));
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            throw ApiKeyDecryptionException.Tampered(provider, subject, ex);
        }
    }

    /// <summary>Splits an <c>enc:v2:&lt;salt&gt;.&lt;iterations&gt;.&lt;payload&gt;</c> value; false when it is not well formed or its iterations are out of range.</summary>
    public static bool TryParseV2(string? value, out byte[] salt, out int iterations, out byte[] payload)
    {
        salt = [];
        payload = [];
        iterations = 0;
        if (!IsV2(value))
        {
            return false;
        }

        string[] parts = value![PrefixV2.Length..].Split('.');
        if (parts.Length != 3 || !int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out iterations)
            || iterations < PasswordSecretProtector.MinIterations || iterations > PasswordSecretProtector.MaxIterations)
        {
            return false;
        }

        try
        {
            salt = PasswordSecretProtector.FromBase64Url(parts[0]);
            payload = Convert.FromBase64String(parts[2]);
        }
        catch (FormatException)
        {
            return false;
        }

        return salt.Length == PasswordSecretProtector.SaltSize && payload.Length >= PasswordSecretProtector.NonceSize + PasswordSecretProtector.TagSize;
    }
}
