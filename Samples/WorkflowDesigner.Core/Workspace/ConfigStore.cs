using AITaskAgent.LLM.Configuration;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WorkflowDesigner.Core.Workspace;

/// <summary>The environment did not pass validation; nothing was written.</summary>
public sealed class EnvironmentValidationException(IReadOnlyList<string> errors)
    : ArgumentException("Invalid environment: " + string.Join(" ", errors))
{
    /// <summary>Every problem found.</summary>
    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>
/// <c>config.json</c> of a package (before packages, <c>environment.json</c> of the workspace): the engine's LLM
/// configuration, with the shape of the <c>AITaskAgent:LlmProviders</c> section (<c>Providers</c>, <c>Profiles</c>,
/// <c>DefaultProfile</c>, <c>FallbackProviders</c>, <c>ProfileDefaults</c>), plus <c>Storage</c>, <c>FileTools</c>, <c>Mcp</c> and the
/// <c>Secrets</c> section (kept untouched when saving). Keys are matched ignoring case, as configuration binding does.
/// A file written with the former keys (<c>Roles</c>, <c>DefaultRole</c>, <c>RoleDefaults</c>) is read with the current ones
/// (<see cref="LlmEnvironmentMigrator"/>: when both are present the current one wins) and the next save writes it so.
/// </summary>
/// <remarks>
/// An API key is either a <c>${VARIABLE}</c> reference (kept as written; the framework expands it when it binds the
/// section) or a key of its own, which <see cref="Save"/> stores encrypted (<c>enc:v2:...</c> with the master password
/// unlocked, otherwise <c>enc:v1:...</c>, see <see cref="ISecretProtector"/>). A key of its own is never handed out: <see cref="Read"/> replaces it with
/// <see cref="Mask"/>, and <see cref="Save"/> reads <see cref="Mask"/> back as "keep the key stored for this provider".
/// A key written in clear by hand is used as it is and encrypted the next time the environment is saved. Keys are
/// decrypted only in memory, when a validation or a run builds its engine (<see cref="ReadForEngine"/>).
/// </remarks>
public partial class ConfigStore(WorkspaceStore workspace, ISecretProtector protector, MasterKeyProvider? keys, bool requireMasterKey)
{
    /// <summary>What <see cref="Read"/> shows instead of a stored API key.</summary>
    public const string Mask = "********";

    /// <summary>Indented, with accents and <c>+</c> written as they are (the file is read by people, never served as HTML).</summary>
    private static readonly JsonSerializerOptions FileJson = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// A store without a master password: secrets are the user's own <c>enc:v1:</c> (the behaviour before P2), and an
    /// <c>enc:v2:</c> value reads as locked.
    /// </summary>
    public ConfigStore(WorkspaceStore workspace, ISecretProtector protector) : this(workspace, protector, null, false)
    {
    }

    /// <summary>A store with the protector of the current OS user (<see cref="SecretProtectors.ForCurrentUser"/>) and no master password.</summary>
    public ConfigStore(WorkspaceStore workspace) : this(workspace, SecretProtectors.ForCurrentUser())
    {
    }

    private MasterKeyProvider? Keys => keys;

    private ISecretProtector Protector => protector;

    private bool RequireMasterKey => requireMasterKey;

    /// <summary>The folder this store reads and writes.</summary>
    public WorkspaceStore Workspace => workspace;

    /// <summary>The JSON text written to <c>config.json</c> (indented, accents as they are).</summary>
    internal static string Format(JsonObject config) => config.ToJsonString(FileJson);

    /// <summary>The configuration of a new package: no providers, no profiles.</summary>
    public static JsonObject DefaultConfig()
        => new()
        {
            ["Providers"] = new JsonObject(),
            [LlmEnvironmentMigrator.ProfilesKey] = new JsonObject(),
            [LlmEnvironmentMigrator.DefaultProfileKey] = "default"
        };

    /// <summary>
    /// Brings a configuration object written before plugins and profiles to the current keys, in place: <c>Extensions.&lt;Name&gt;</c>
    /// becomes <c>Plugins.&lt;id&gt;</c>, and <c>Roles</c> / <c>DefaultRole</c> / <c>RoleDefaults</c> become <c>Profiles</c> /
    /// <c>DefaultProfile</c> / <c>ProfileDefaults</c> (the current key wins when both are present). What every reader of a
    /// <c>config.json</c> (a package's, a library configuration's) goes through before looking at its keys.
    /// </summary>
    /// <param name="config">The configuration object; changed in place.</param>
    public static void Migrate(JsonObject config)
    {
        ArgumentNullException.ThrowIfNull(config);
        WorkflowDesigner.Core.Plugins.PluginConfigMigration.Migrate(config);
        _ = LlmEnvironmentMigrator.Migrate(config);
    }

    /// <summary>
    /// The environment with every stored API key (encrypted or in clear) replaced by <see cref="Mask"/>;
    /// <c>${VARIABLE}</c> references are shown as written. An empty environment when the file does not exist.
    /// </summary>
    /// <exception cref="InvalidDataException">The file is not a JSON object.</exception>
    public JsonObject Read()
    {
        JsonObject environment = ReadRaw() ?? DefaultConfig();
        foreach (SecretSlot slot in SecretSlot.All(environment))
        {
            bool visible = slot.IsProvider
                ? !(slot.Value is { } text && (text.Length == 0 || IsVariable(text)))
                : slot.Value is { Length: > 0 } mcpText && !IsVariable(mcpText);
            if (visible)
            {
                slot.Map[slot.Key] = Mask;
            }
        }

        return environment;
    }

    /// <summary>The environment as stored (keys encrypted or as written); null when there is no file. Never send it to a client.</summary>
    /// <exception cref="InvalidDataException">The file is not a JSON object.</exception>
    internal JsonObject? ReadRaw()
    {
        if (!File.Exists(workspace.ConfigPath))
        {
            return null;
        }

        try
        {
            JsonObject config = JsonNode.Parse(File.ReadAllText(workspace.ConfigPath, Encoding.UTF8)) as JsonObject
                ?? throw new InvalidDataException("config.json must contain a JSON object.");
            // Extensions.<Name> (before plugins) is read as Plugins.<id>, and Roles/DefaultRole/RoleDefaults as
            // Profiles/DefaultProfile/ProfileDefaults; the next save writes them so (architecture §25.9).
            Migrate(config);
            return config;
        }
        catch (JsonException ex)
        {
            // Line and position only: the parser's message could quote text of a file that holds API keys.
            throw new InvalidDataException(
                $"config.json is not valid JSON (line {(ex.LineNumber ?? 0) + 1}, position {(ex.BytePositionInLine ?? 0) + 1}).");
        }
    }

    /// <summary>Replaces <c>config.json</c> with <paramref name="config"/> as it is (no validation, no sealing): for applying a library configuration.</summary>
    internal void WriteRaw(JsonObject config)
    {
        workspace.EnsureWritable();
        WorkspaceStore.WriteAtomic(workspace.ConfigPath, Format(config));
    }

    /// <summary>
    /// The environment with its encrypted API keys decrypted, for the engine of a validation or a run only: it lives in
    /// memory and must never be written, logged or sent. Null when there is no file.
    /// </summary>
    /// <exception cref="InvalidDataException">The file is not a JSON object.</exception>
    /// <exception cref="SecretsLockedException">A key is <c>enc:v2:</c> and no master password is unlocked.</exception>
    /// <exception cref="WrongMasterKeyException">The unlocked password does not open this configuration (its verifier does not decrypt).</exception>
    /// <exception cref="ApiKeyDecryptionException">A key was encrypted by another user or machine, or was altered.</exception>
    /// <param name="includeMcpSecrets">False leaves the MCP headers and environment values encrypted (a workflow without tools never starts a server).</param>
    internal JsonObject? ReadForEngine(bool includeMcpSecrets = true)
    {
        JsonObject? environment = ReadRaw();
        if (environment == null)
        {
            return null;
        }

        bool verified = false;
        foreach (SecretSlot slot in SecretSlot.All(environment))
        {
            if (!(slot.IsProvider || slot.IsPlugin || includeMcpSecrets) || slot.Value is not { } value || !ApiKeySecrets.IsEncrypted(value))
            {
                continue;
            }

            if (ApiKeySecrets.IsV2(value) && !verified)
            {
                CheckVerifier(environment, slot);
                verified = true;
            }

            slot.Map[slot.Key] = ApiKeySecrets.IsV2(value)
                ? ApiKeySecrets.DecryptV2(keys, slot.Name, slot.Subject, value)
                : ApiKeySecrets.Decrypt(protector, slot.Name, value);
        }

        return environment;
    }

    /// <summary>The master password must be unlocked and open the configuration's verifier (when it has one).</summary>
    private void CheckVerifier(JsonObject config, SecretSlot slot)
    {
        if (keys is not { IsUnlocked: true })
        {
            throw new SecretsLockedException(slot.Name, slot.Subject);
        }

        if (ConfigSecrets.GetVerifier(config) is { } verifier && ApiKeySecrets.TryParseV2(verifier, out _, out _, out _) && !keys.Opens(verifier))
        {
            throw new WrongMasterKeyException();
        }
    }

    /// <summary>
    /// Validates and writes the environment, with every secret of its own encrypted. Per provider, an API key equal
    /// to <see cref="Mask"/> keeps the key stored for the provider of the same name (ignoring case); a
    /// <c>${VARIABLE}</c> reference is written as is; an <c>enc:v1:</c> value is kept when it decrypts; any other text
    /// is a new key and is encrypted. With the master password unlocked, new keys are written <c>enc:v2:</c> (with the
    /// salt of the configuration's <c>Secrets.Verifier</c>, created on first use), <c>enc:v1:</c> values become
    /// <c>enc:v2:</c> and v2 values with another salt are re-encrypted to this one. Without it, new keys are
    /// <c>enc:v1:</c> (for this user) and the result carries a warning, unless <c>RequireMasterKeyForNewSecrets</c> is set.
    /// </summary>
    /// <exception cref="EnvironmentValidationException">A profile names a missing provider or model, a fallback names a
    /// missing provider, the default profile is missing, a provider lacks a property its service requires (a BaseUrl, for
    /// the services without a default one), <c>ProfileDefaults</c> has the wrong shape, a masked key has nothing stored under
    /// that provider name (a renamed provider), an API key is not text, or an <c>enc:v1:</c> value does not decrypt.</exception>
    /// <exception cref="SecretsLockedException">A new secret needs encrypting and the store requires the master password and it is locked.</exception>
    /// <exception cref="WrongMasterKeyException">The unlocked password does not open this configuration's verifier.</exception>
    public void Save(JsonObject environment) => _ = SaveWithReport(environment);

    /// <summary>The same as <see cref="Save"/>, returning the warnings (a secret that stayed <c>enc:v1:</c> because nothing was unlocked).</summary>
    public ConfigSaveResult SaveWithReport(JsonObject environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        workspace.EnsureWritable();

        JsonObject copy = (JsonObject)environment.DeepClone();
        Migrate(copy);
        List<string> errors = [];
        JsonObject? previous = File.Exists(workspace.ConfigPath) ? ReadRaw() : null;
        Sealer sealer = new(protector, keys, requireMasterKey, previous, lenient: false);
        List<SecretSlot> before = previous == null ? [] : SecretSlot.All(previous);

        foreach (SecretSlot slot in SecretSlot.All(copy))
        {
            if (slot.Value is not { } value)
            {
                if (slot.IsProvider)
                {
                    errors.Add($"Provider '{slot.Owner}': the API key must be text.");
                }

                continue; // An MCP value that is not text: reported by the section validation.
            }

            if (value == Mask)
            {
                string? stored = before.FirstOrDefault(p => p.Matches(slot))?.Value;
                if (stored is not { Length: > 0 } || stored == Mask)
                {
                    errors.Add(slot.IsProvider
                        ? $"Provider '{slot.Owner}': the API key is masked ({Mask}, \"keep the stored key\"), but no key is "
                            + $"stored for a provider named '{slot.Owner}'. If the provider was renamed, enter its key again (or use a ${{VARIABLE}} reference)."
                        : $"{slot.Label}: the value is masked ({Mask}, \"keep the stored value\"), but nothing is stored "
                            + (slot.IsPlugin
                                ? $"under that plugin and setting. If the plugin or the setting was renamed, enter the value again (or use a ${{VARIABLE}} reference)."
                                : $"under that server and key. If the server or the key was renamed, enter the value again (or use a ${{VARIABLE}} reference)."));
                    continue;
                }

                value = stored;
            }

            if (sealer.Seal(slot, value, errors) is { } sealedValue)
            {
                slot.Map[slot.Key] = sealedValue;
            }
        }

        errors.AddRange(Validate(copy));
        errors.AddRange(EnvironmentSections.Validate(copy));
        if (errors.Count > 0)
        {
            throw new EnvironmentValidationException(errors);
        }

        // The Secrets section (verifier of the master password) is not the client's to edit: what is stored stays,
        // unless a verifier had to be created now.
        string? secretsKey = EnvironmentJson.FindKey(copy, EnvironmentSections.Secrets);
        if (secretsKey != null)
        {
            copy.Remove(secretsKey);
        }

        if (EnvironmentJson.FindKey(previous, EnvironmentSections.Secrets) is { } storedKey)
        {
            copy[storedKey] = previous![storedKey]!.DeepClone();
        }

        sealer.Finish(copy);
        WorkspaceStore.WriteAtomic(workspace.ConfigPath, Format(copy));
        return new ConfigSaveResult([.. sealer.Warnings], true);
    }

    /// <summary>
    /// Brings the stored secrets in line with the master password, as a package save does (specification §5.5): with it
    /// unlocked, <c>enc:v1:</c> values become <c>enc:v2:</c>, v2 values with another salt are re-encrypted to the
    /// configuration's salt, clear keys are encrypted, and the verifier is created when the first v2 value is written.
    /// Without it nothing is touched (a warning says what stayed as it was). A value that cannot be decrypted is left as it is and reported in the warnings: it
    /// never blocks a save. Does nothing on a store without a master password.
    /// </summary>
    /// <exception cref="Packages.PackageReadOnlyException">The package is open read-only.</exception>
    public ConfigSaveResult Reseal()
    {
        workspace.EnsureWritable();
        if (keys == null || ReadRaw() is not { } config)
        {
            return new ConfigSaveResult([], false);
        }

        string original = Format(config);
        ConfigSaveResult result = ResealInMemory(config);
        if (Format(config) != original)
        {
            WorkspaceStore.WriteAtomic(workspace.ConfigPath, Format(config));
            return result with { Changed = true };
        }

        return result;
    }

    /// <summary><see cref="Reseal"/> on a configuration object, in place (nothing is read or written on disk): what a library configuration goes through.</summary>
    internal ConfigSaveResult ResealInMemory(JsonObject config) => ResealInMemory(config, protector, keys);

    /// <summary>
    /// <see cref="Reseal"/> on a configuration object that is not in a package folder (a library configuration, the
    /// <c>environment.json</c> a migration is turning into packages), with the given protector and master password provider.
    /// </summary>
    internal static ConfigSaveResult ResealInMemory(JsonObject config, ISecretProtector protector, MasterKeyProvider? keys)
    {
        if (keys == null)
        {
            return new ConfigSaveResult([], false);
        }

        string original = Format(config);
        Sealer sealer = new(protector, keys, requireMasterKey: false, config, lenient: true);
        List<string> errors = [];
        try
        {
            foreach (SecretSlot slot in SecretSlot.All(config))
            {
                if (slot.Value is { } value && sealer.Seal(slot, value, errors) is { } sealedValue)
                {
                    slot.Map[slot.Key] = sealedValue;
                }
            }
        }
        catch (WrongMasterKeyException)
        {
            return new ConfigSaveResult(["La contraseña maestra desbloqueada no corresponde a este paquete: sus claves no se han recifrado."], false);
        }

        sealer.Finish(config);
        return new ConfigSaveResult([.. sealer.Warnings, .. errors], Format(config) != original);
    }

    /// <summary>
    /// Encrypts in place the API keys of <paramref name="environment"/> that are neither empty, nor a
    /// <c>${VARIABLE}</c>, nor already <c>enc:v1:</c> / <c>enc:v2:</c>; returns how many (with the user's v1 protector).
    /// For copies of an environment that are written to disk (the CLI's temporary workspace).
    /// </summary>
    public static int EncryptLiteralKeys(JsonObject environment, ISecretProtector protector)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(protector);
        int count = 0;
        foreach (SecretSlot slot in SecretSlot.All(environment))
        {
            if (slot.Value is { Length: > 0 } value && value != Mask && !IsVariable(value) && !ApiKeySecrets.IsEncrypted(value))
            {
                slot.Map[slot.Key] = ApiKeySecrets.Encrypt(protector, value);
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Problems of an environment, the same the framework would refuse when binding it: a provider without a property
    /// the schema of its LLM service requires (<c>ILlmService.Describe</c>: a BaseUrl for the services that have no
    /// default one, and for a service type the Core does not know), profiles without provider or model, a profile or fallback
    /// naming a missing provider, a model the provider does not list (when it lists models), a missing default profile, and
    /// a <c>ProfileDefaults</c> section of the wrong shape. An environment with the former keys (<c>Roles</c>...) is
    /// checked as if it had the current ones (on a copy).
    /// </summary>
    public static IReadOnlyList<string> Validate(JsonObject environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (LlmEnvironmentMigrator.IsLegacy(environment))
        {
            environment = (JsonObject)environment.DeepClone();
            _ = LlmEnvironmentMigrator.Migrate(environment);
        }

        List<string> errors = [];

        JsonObject providers = EnvironmentJson.GetObject(environment, "Providers") ?? [];
        foreach ((string name, JsonNode? node) in providers)
        {
            if (node is not JsonObject provider)
            {
                errors.Add($"Provider '{name}' must be an object.");
            }
            else
            {
                errors.AddRange(LlmConfigValidation.MissingOfProvider(name, provider, environment));
            }
        }

        errors.AddRange(LlmConfigValidation.ValidateProfileDefaults(environment));

        void CheckModel(string origin, string? providerName, string? model)
        {
            if (string.IsNullOrWhiteSpace(providerName))
            {
                errors.Add($"{origin} does not declare a Provider.");
                return;
            }

            if (EnvironmentJson.GetObject(providers, providerName) is not { } provider)
            {
                string available = providers.Count > 0 ? string.Join(", ", providers.Select(p => p.Key)) : "(none configured)";
                errors.Add($"{origin} references provider '{providerName}', which is not configured. Available providers: {available}.");
                return;
            }

            if (string.IsNullOrWhiteSpace(model))
            {
                errors.Add($"{origin} does not declare a Model.");
                return;
            }

            List<string> models = [.. (EnvironmentJson.Get(provider, "Models") as JsonArray ?? [])
                .Select(m => EnvironmentJson.GetString(m as JsonObject, "Name"))
                .OfType<string>()];
            if (models.Count > 0 && !models.Contains(model, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add($"{origin} uses model '{model}', which provider '{providerName}' does not list. Listed models: {string.Join(", ", models)}.");
            }
        }

        void CheckFallbacks(string origin, JsonNode? fallbacks)
        {
            foreach (JsonNode? fallback in fallbacks as JsonArray ?? [])
            {
                CheckModel($"Fallback in {origin}", EnvironmentJson.GetString(fallback as JsonObject, "Provider"), EnvironmentJson.GetString(fallback as JsonObject, "Model"));
            }
        }

        JsonObject profiles = EnvironmentJson.GetObject(environment, LlmEnvironmentMigrator.ProfilesKey) ?? [];
        foreach ((string name, JsonNode? node) in profiles)
        {
            if (node is not JsonObject profile)
            {
                errors.Add($"LLM profile '{name}' must be an object.");
                continue;
            }

            CheckModel($"LLM profile '{name}'", EnvironmentJson.GetString(profile, "Provider"), EnvironmentJson.GetString(profile, "Model"));
            CheckFallbacks($"profile '{name}'", EnvironmentJson.Get(profile, "Fallbacks"));
        }

        CheckFallbacks("FallbackProviders", EnvironmentJson.Get(environment, "FallbackProviders"));

        string defaultProfile = DefaultProfile(environment);
        if (profiles.Count > 0 && EnvironmentJson.GetObject(profiles, defaultProfile) == null)
        {
            errors.Add($"Default LLM profile '{defaultProfile}' is not configured. Available profiles: {string.Join(", ", profiles.Select(r => r.Key))}.");
        }

        return errors;
    }

    /// <summary>
    /// The default profile of an environment: <c>DefaultProfile</c>, else the former <c>DefaultRole</c>, else <c>default</c>.
    /// </summary>
    public static string DefaultProfile(JsonObject? environment)
        => EnvironmentJson.GetString(environment, LlmEnvironmentMigrator.DefaultProfileKey) is { Length: > 0 } profile ? profile
            : EnvironmentJson.Get(environment, LlmEnvironmentMigrator.DefaultProfileKey) == null
              && EnvironmentJson.GetString(environment, LlmEnvironmentMigrator.DefaultRoleKey) is { Length: > 0 } role ? role
            : "default";

    /// <summary>Profile names of an environment: those of <c>Profiles</c>, else of the former <c>Roles</c>.</summary>
    public static IReadOnlyCollection<string> ProfileNames(JsonObject? environment)
        => [.. (EnvironmentJson.GetObject(environment, LlmEnvironmentMigrator.ProfilesKey)
                ?? EnvironmentJson.GetObject(environment, LlmEnvironmentMigrator.RolesKey)
                ?? []).Select(r => r.Key)];

    /// <summary>True for a <c>${VARIABLE}</c> reference.</summary>
    public static bool IsVariable(string value) => VariableRegex().IsMatch(value);

    /// <summary>
    /// Seals secrets one by one with the configuration's salt (the one of its <c>Secrets.Verifier</c>, or a new one when it has
    /// none). The master password is checked against the verifier the first time it is needed.
    /// </summary>
    private sealed class Sealer(ISecretProtector protector, MasterKeyProvider? keys, bool requireMasterKey, JsonObject? current, bool lenient)
    {
        private readonly string? _verifier = ConfigSecrets.GetVerifier(current);
        private byte[]? _salt;
        private int _iterations;
        private bool _newSalt;
        private bool _wroteV2;

        public List<string> Warnings { get; } = [];

        private bool Unlocked => keys is { IsUnlocked: true };

        /// <summary>The sealed form of <paramref name="value"/>, or null when it is wrong (the error was added to <paramref name="errors"/>).</summary>
        public string? Seal(SecretSlot slot, string value, List<string> errors)
        {
            if (value.Length == 0 || IsVariable(value) || value == Mask)
            {
                return value;
            }

            if (ApiKeySecrets.IsV1(value))
            {
                string plain;
                try
                {
                    plain = ApiKeySecrets.Decrypt(protector, slot.Name, value);
                }
                catch (ApiKeyDecryptionException ex)
                {
                    (lenient ? Warnings : errors).Add(ex.Message);
                    return lenient ? value : null;
                }

                if (Unlocked)
                {
                    return Encrypt(plain);
                }

                if (keys != null)
                {
                    Warnings.Add($"{slot.Display}: la clave sigue cifrada para este usuario (enc:v1) porque no hay contraseña maestra desbloqueada; desbloquéala para que sea portable.");
                }

                return value;
            }

            if (ApiKeySecrets.IsV2(value))
            {
                if (!Unlocked)
                {
                    return value; // Cannot be checked without the password; kept as it is.
                }

                EnsureVerified();
                string plain;
                try
                {
                    plain = ApiKeySecrets.DecryptV2(keys, slot.Name, slot.Subject, value);
                }
                catch (ApiKeyDecryptionException ex)
                {
                    (lenient ? Warnings : errors).Add(ex.Message);
                    return lenient ? value : null;
                }

                return ApiKeySecrets.TryParseV2(value, out byte[] salt, out int iterations, out _) && salt.AsSpan().SequenceEqual(_salt) && iterations == _iterations
                    ? value
                    : Encrypt(plain);
            }

            // A key in clear.
            if (Unlocked)
            {
                return Encrypt(value);
            }

            if (lenient)
            {
                Warnings.Add($"{slot.Display}: la clave está en claro y no hay contraseña maestra desbloqueada para cifrarla.");
                return value;
            }

            if (keys != null && requireMasterKey)
            {
                throw new SecretsLockedException(slot.Name, slot.Subject);
            }

            if (keys != null)
            {
                Warnings.Add($"{slot.Display}: la clave se ha cifrado para este usuario (enc:v1) porque no hay contraseña maestra desbloqueada; desbloquéala y guarda de nuevo para que sea portable.");
            }

            return ApiKeySecrets.Encrypt(protector, value);
        }

        /// <summary>Writes the verifier into <paramref name="config"/> when a new salt was used.</summary>
        public void Finish(JsonObject config)
        {
            if (_newSalt && _wroteV2)
            {
                ConfigSecrets.SetVerifier(config, MasterKeyProvider.NewVerifier(new PasswordSecretProtector(keys!, _salt!, _iterations)));
            }
        }

        private string Encrypt(string plaintext)
        {
            EnsureVerified();
            _wroteV2 = true;
            return ApiKeySecrets.EncryptV2(new PasswordSecretProtector(keys!, _salt!, _iterations), plaintext);
        }

        private void EnsureVerified()
        {
            if (_salt != null)
            {
                return;
            }

            if (_verifier != null && ApiKeySecrets.TryParseV2(_verifier, out byte[] salt, out int iterations, out _))
            {
                if (!keys!.Opens(_verifier))
                {
                    throw new WrongMasterKeyException();
                }

                _salt = salt;
                _iterations = iterations;
            }
            else
            {
                _salt = PasswordSecretProtector.NewSalt();
                _iterations = keys!.Iterations;
                _newSalt = true;
            }
        }
    }

    [GeneratedRegex(@"^\$\{\w+\}$")]
    private static partial Regex VariableRegex();
}

/// <summary>Former name of <see cref="ConfigStore"/> (the configuration used to be one <c>environment.json</c> per workspace).</summary>
[Obsolete("Use ConfigStore: the configuration belongs to a package (config.json).")]
public sealed class EnvironmentStore(WorkspaceStore workspace, ISecretProtector protector) : ConfigStore(workspace, protector)
{
}

/// <summary>Case-insensitive access to configuration-shaped JSON (configuration keys ignore case).</summary>
internal static class EnvironmentJson
{
    public static string? FindKey(JsonObject? obj, string key)
        => obj?.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));

    public static JsonNode? Get(JsonObject? obj, string key) => FindKey(obj, key) is { } found ? obj![found] : null;

    public static JsonObject? GetObject(JsonObject? obj, string key) => Get(obj, key) as JsonObject;

    public static string? GetString(JsonObject? obj, string key)
        => Get(obj, key) is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
}

/// <summary>The outcome of saving or resealing a configuration.</summary>
/// <param name="Warnings">Secrets that could not be brought to <c>enc:v2:</c> and why (Spanish, for the user; never contain a value).</param>
/// <param name="Changed">True when <c>config.json</c> was written.</param>
public sealed record ConfigSaveResult(IReadOnlyList<string> Warnings, bool Changed);

/// <summary>The <c>Secrets</c> section of a configuration: <c>{ "Verifier": "enc:v2:..." }</c> (the master password's check).</summary>
public static class ConfigSecrets
{
    /// <summary>Name of the verifier property.</summary>
    public const string VerifierKey = "Verifier";

    /// <summary>The configuration's <c>Secrets.Verifier</c>, or null.</summary>
    public static string? GetVerifier(JsonObject? config)
        => EnvironmentJson.GetString(EnvironmentJson.GetObject(config, EnvironmentSections.Secrets), VerifierKey);

    /// <summary>Sets <c>Secrets.Verifier</c> (creating the section).</summary>
    public static void SetVerifier(JsonObject config, string verifier)
    {
        ArgumentNullException.ThrowIfNull(config);
        string sectionKey = EnvironmentJson.FindKey(config, EnvironmentSections.Secrets) ?? EnvironmentSections.Secrets;
        JsonObject section = config[sectionKey] as JsonObject ?? [];
        string verifierKey = EnvironmentJson.FindKey(section, VerifierKey) ?? VerifierKey;
        section[verifierKey] = verifier;
        config[sectionKey] = section;
    }

    /// <summary>Removes the <c>Secrets</c> section.</summary>
    public static void Remove(JsonObject config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (EnvironmentJson.FindKey(config, EnvironmentSections.Secrets) is { } key)
        {
            config.Remove(key);
        }
    }
}

/// <summary>
/// One secret value of a configuration: a provider's <c>ApiKey</c>, a value of an MCP server's <c>Headers</c> / <c>EnvironmentVariables</c>, or a
/// setting of a plugin (<c>Plugins.&lt;id&gt;…</c>) that the plugin's schema marks <c>x-secret</c> (<see cref="WorkflowDesigner.Core.Plugins.PluginSecretFields"/>)
/// or that is already encrypted. For a plugin, <see cref="MapName"/> is the dotted path of the setting below its section.
/// </summary>
internal sealed record SecretSlot(string Owner, bool IsProvider, string? MapName, JsonObject Map, string Key, string? Value)
{
    /// <summary>A plugin setting (<see cref="Owner"/> = the plugin id).</summary>
    public bool IsPlugin { get; init; }

    /// <summary>What <see cref="ApiKeyDecryptionException.Provider"/> carries: the provider name, or the MCP / plugin label.</summary>
    public string Name => IsProvider ? Owner : Label;

    /// <summary>The English label of an MCP or plugin value (also the v1 messages' provider argument).</summary>
    public string Label => IsProvider ? $"Provider '{Owner}'" : IsPlugin ? $"Plugin '{Owner}' {MapName}" : $"MCP server '{Owner}' {MapName}.{Key}";

    /// <summary>For Spanish sentences: <c>Proveedor 'x'</c> / <c>Servidor MCP 'x' Headers.k</c> / <c>Plugin 'x' Graph.Password</c>.</summary>
    public string Display => IsProvider ? $"Proveedor '{Owner}'" : IsPlugin ? $"Plugin '{Owner}' {MapName}" : $"Servidor MCP '{Owner}' {MapName}.{Key}";

    /// <summary>For «el valor de …»: <c>el proveedor 'x'</c> / <c>el servidor MCP 'x' (Headers.k)</c> / <c>el plugin 'x' (Graph.Password)</c>.</summary>
    public string Subject => IsProvider ? $"el proveedor '{Owner}'" : IsPlugin ? $"el plugin '{Owner}' ({MapName})" : $"el servidor MCP '{Owner}' ({MapName}.{Key})";

    public bool Matches(SecretSlot other)
        => IsProvider == other.IsProvider
           && IsPlugin == other.IsPlugin
           && string.Equals(Owner, other.Owner, StringComparison.OrdinalIgnoreCase)
           && string.Equals(MapName, other.MapName, StringComparison.OrdinalIgnoreCase)
           && string.Equals(Key, other.Key, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Every provider API key (with a non-null value), every header and environment value of every named MCP server, and every text value of a
    /// plugin section (<c>Plugins</c>, or the former <c>Extensions</c>) that the loaded plugin's schema marks secret or that is already encrypted,
    /// in file order.
    /// </summary>
    public static List<SecretSlot> All(JsonObject config)
    {
        List<SecretSlot> slots = [];
        foreach ((string name, JsonNode? node) in EnvironmentJson.GetObject(config, "Providers") ?? [])
        {
            if (node is JsonObject provider && EnvironmentJson.FindKey(provider, "ApiKey") is { } key && provider[key] is not null)
            {
                slots.Add(new SecretSlot(name, true, null, provider, key, EnvironmentJson.GetString(provider, key)));
            }
        }

        foreach (JsonObject server in (EnvironmentJson.Get(config, EnvironmentSections.Mcp) as JsonArray ?? []).OfType<JsonObject>())
        {
            string name = EnvironmentJson.GetString(server, "Name")?.Trim() ?? string.Empty;
            foreach (string mapName in EnvironmentSections.SecretMaps)
            {
                if (EnvironmentJson.GetObject(server, mapName) is not { } map)
                {
                    continue;
                }

                foreach (string key in map.Select(kv => kv.Key).ToList())
                {
                    slots.Add(new SecretSlot(name, false, mapName, map, key, EnvironmentJson.GetString(map, key)));
                }
            }
        }

        foreach (string sectionName in new[] { EnvironmentSections.Plugins, EnvironmentSections.LegacyExtensions })
        {
            foreach ((string id, JsonNode? node) in EnvironmentJson.GetObject(config, sectionName) ?? [])
            {
                if (node is JsonObject section)
                {
                    PluginSlots(id, section, slots);
                }
            }
        }

        return slots;
    }

    /// <summary>The secret settings of plugin <paramref name="id"/> in its <paramref name="section"/>: the paths its schema marks, then any other encrypted text value.</summary>
    private static void PluginSlots(string id, JsonObject section, List<SecretSlot> slots)
    {
        HashSet<(JsonObject, string)> seen = [];
        void Add(JsonObject map, string key, string path)
        {
            if (map[key] is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String && seen.Add((map, key)))
            {
                slots.Add(new SecretSlot(id, false, path, map, key, value.GetValue<string>()) { IsPlugin = true });
            }
        }

        foreach (string[] path in WorkflowDesigner.Core.Plugins.PluginSecretFields.Of(id))
        {
            JsonObject? map = section;
            List<string> actual = [];
            for (int i = 0; i < path.Length - 1 && map != null; i++)
            {
                string? found = EnvironmentJson.FindKey(map, path[i]);
                actual.Add(found ?? path[i]);
                map = found != null ? map[found] as JsonObject : null;
            }

            if (map != null && path.Length > 0 && EnvironmentJson.FindKey(map, path[^1]) is { } leaf)
            {
                Add(map, leaf, string.Join('.', [.. actual, leaf]));
            }
        }

        // A value encrypted by an earlier save stays a secret even when the plugin is not loaded now (nothing would decrypt it otherwise), and
        // so does the mask a client sends back for it (it means «keep the stored value», never the text ********).
        void Walk(JsonObject map, string prefix)
        {
            foreach (string key in map.Select(kv => kv.Key).ToList())
            {
                string path = prefix.Length == 0 ? key : prefix + "." + key;
                if (map[key] is JsonObject child)
                {
                    Walk(child, path);
                }
                else if (EnvironmentJson.GetString(map, key) is { } text && (ApiKeySecrets.IsEncrypted(text) || text == ConfigStore.Mask))
                {
                    Add(map, key, path);
                }
            }
        }

        Walk(section, string.Empty);
    }
}
