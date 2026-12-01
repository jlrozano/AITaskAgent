using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Packages;

/// <summary>Whether an exported package keeps its secrets.</summary>
public enum SecretsExportMode
{
    /// <summary>The saved zip as it is (secrets stay encrypted).</summary>
    Keep,

    /// <summary>Secrets removed (specification §5.6).</summary>
    Strip
}

/// <summary>What a stripped secret becomes.</summary>
public enum StripStyle
{
    /// <summary><c>${WD_&lt;SERVER&gt;_&lt;KEY&gt;}</c>, an environment variable the recipient defines.</summary>
    Variables,

    /// <summary>An empty value the recipient types in the designer.</summary>
    Empty
}

/// <summary>The outcome of removing the secrets of a configuration.</summary>
/// <param name="RequiredVariables">The variables the recipient must define (sorted); empty with <see cref="StripStyle.Empty"/>.</param>
/// <param name="Blanked">With <see cref="StripStyle.Empty"/>, a description of each emptied secret (<c>Proveedor 'X'</c>, <c>Servidor MCP 'S' Headers.Authorization</c>).</param>
/// <param name="Replaced">How many secrets were replaced.</param>
public sealed record StripResult(IReadOnlyList<string> RequiredVariables, IReadOnlyList<string> Blanked, int Replaced);

/// <summary>What to re-encrypt and with which passwords (<see cref="PackageSecrets.Rekey"/>).</summary>
public sealed record RekeyRequest
{
    /// <summary>
    /// The password of the existing <c>enc:v2:</c> values; null means they are under <see cref="NewPassword"/> already (a
    /// migration from <c>enc:v1:</c> only, <c>package rekey --from-v1</c>).
    /// </summary>
    public string? OldPassword { get; init; }

    /// <summary>The password the values are encrypted with afterwards.</summary>
    public required string NewPassword { get; init; }

    /// <summary>PBKDF2 iterations of the new values; code-only (tests), never a user setting: null is the default of 600 000.</summary>
    internal int? Iterations { get; init; }
}

/// <summary>The outcome of <see cref="PackageSecrets.Rekey"/>.</summary>
/// <param name="Changed">True when <c>config.json</c> changed.</param>
/// <param name="Rekeyed">How many secrets were re-encrypted (v1 to v2, v2 to the new password, clear keys encrypted).</param>
/// <param name="Failed">Secrets that could not be decrypted (another user's <c>enc:v1:</c>, a value that is not under the old password) and were left as they were: <c>Proveedor 'X'</c>...</param>
public sealed record RekeyReport(bool Changed, int Rekeyed, IReadOnlyList<string> Failed);

/// <summary>
/// Operations on the secrets of a package as a whole, independent of a running store (specification §5.5 and §5.6): removing
/// them for export and re-encrypting them (<c>package strip-secrets</c> and <c>package rekey</c>).
/// </summary>
public static partial class PackageSecrets
{
    /// <summary>
    /// Replaces every secret of <paramref name="contents"/>'s <c>config.json</c> (literal or encrypted provider key, MCP header
    /// or environment value) and drops its <c>Secrets</c> section; <c>${VAR}</c> references and empty values stay. The zip is
    /// not touched: write <paramref name="contents"/> where you want it.
    /// </summary>
    /// <exception cref="InvalidPackageException">The package has no readable config.json.</exception>
    public static StripResult Strip(PackageContents contents, StripStyle style = StripStyle.Variables)
    {
        ArgumentNullException.ThrowIfNull(contents);
        if (contents.TryGetText(PackageFormat.ConfigEntry) is not { } text)
        {
            return new StripResult([], [], 0);
        }

        JsonObject config = ParseConfig(text);
        StripResult result = StripConfig(config, style);
        contents.SetText(PackageFormat.ConfigEntry, ConfigStore.Format(config));
        return result;
    }

    /// <summary>The same on a configuration object, in place.</summary>
    public static StripResult StripConfig(JsonObject config, StripStyle style = StripStyle.Variables)
    {
        ArgumentNullException.ThrowIfNull(config);
        SortedSet<string> variables = new(StringComparer.Ordinal);
        List<string> blanked = [];
        HashSet<string> taken = new(StringComparer.Ordinal);
        int replaced = 0;
        foreach (SecretSlot slot in SecretSlot.All(config))
        {
            if (slot.Value is not { Length: > 0 } value || ConfigStore.IsVariable(value))
            {
                continue;
            }

            replaced++;
            if (style == StripStyle.Empty)
            {
                slot.Map[slot.Key] = string.Empty;
                blanked.Add(slot.Display);
                continue;
            }

            string name = VariableName(slot);
            string candidate = name;
            for (int n = 2; !taken.Add(candidate); n++)
            {
                candidate = $"{name}_{n}";
            }

            variables.Add(candidate);
            slot.Map[slot.Key] = "${" + candidate + "}";
        }

        ConfigSecrets.Remove(config);
        return new StripResult([.. variables], blanked, replaced);
    }

    /// <summary>
    /// Re-encrypts the secrets of <paramref name="contents"/>'s <c>config.json</c> with <see cref="RekeyRequest.NewPassword"/> and a
    /// new salt (and a new <c>Secrets.Verifier</c>): <c>enc:v1:</c> values are read with <paramref name="legacy"/> (this user's
    /// protector), <c>enc:v2:</c> values with the old password, clear keys are encrypted. A value that cannot be read stays as
    /// it was and is listed in <see cref="RekeyReport.Failed"/>.
    /// </summary>
    /// <exception cref="WrongMasterKeyException">The configuration has v2 values and the old password does not open its verifier (nothing changed).</exception>
    public static RekeyReport Rekey(PackageContents contents, RekeyRequest request, ISecretProtector legacy)
    {
        ArgumentNullException.ThrowIfNull(contents);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(legacy);
        ArgumentException.ThrowIfNullOrEmpty(request.NewPassword);
        if (contents.TryGetText(PackageFormat.ConfigEntry) is not { } text)
        {
            return new RekeyReport(false, 0, []);
        }

        JsonObject config = ParseConfig(text);
        int iterations = request.Iterations ?? PasswordSecretProtector.DefaultIterations;
        MasterKeyProvider newKeys = MasterKeyProvider.ForPassword(request.NewPassword, iterations);
        MasterKeyProvider oldKeys = request.OldPassword is { Length: > 0 } old ? MasterKeyProvider.ForPassword(old, iterations) : newKeys;
        List<SecretSlot> slots = [.. SecretSlot.All(config).Where(s => s.Value is { Length: > 0 } v && !ConfigStore.IsVariable(v) && v != ConfigStore.Mask)];
        if (slots.Any(s => ApiKeySecrets.IsV2(s.Value)) && ConfigSecrets.GetVerifier(config) is { } verifier
            && ApiKeySecrets.TryParseV2(verifier, out _, out _, out _) && !oldKeys.Opens(verifier))
        {
            throw new WrongMasterKeyException();
        }

        PasswordSecretProtector protector = new(newKeys, PasswordSecretProtector.NewSalt(), iterations);
        List<string> failed = [];
        int rekeyed = 0;
        foreach (SecretSlot slot in slots)
        {
            string value = slot.Value!;
            string plain;
            try
            {
                plain = ApiKeySecrets.IsV2(value)
                    ? ApiKeySecrets.DecryptV2(oldKeys, slot.Name, slot.Subject, value)
                    : ApiKeySecrets.IsV1(value) ? ApiKeySecrets.Decrypt(legacy, slot.Name, value) : value;
            }
            catch (ApiKeyDecryptionException)
            {
                failed.Add(slot.Display);
                continue;
            }

            slot.Map[slot.Key] = ApiKeySecrets.EncryptV2(protector, plain);
            rekeyed++;
        }

        if (rekeyed > 0)
        {
            ConfigSecrets.SetVerifier(config, MasterKeyProvider.NewVerifier(protector));
            contents.SetText(PackageFormat.ConfigEntry, ConfigStore.Format(config));
        }

        return new RekeyReport(rekeyed > 0, rekeyed, failed);
    }

    /// <summary>
    /// <see cref="Rekey"/> on a zip anywhere on disk (the CLI's <c>package rekey</c>): read and validated (RN-01..05), rewritten
    /// atomically (RN-07) only when something changed.
    /// </summary>
    public static RekeyReport RekeyFile(string zipPath, RekeyRequest request, ISecretProtector legacy, YamlReader? reader = null)
    {
        PackageContents contents = PackageArchive.Read(zipPath, reader);
        RekeyReport report = Rekey(contents, request, legacy);
        if (report.Changed)
        {
            PackageManifest manifest = contents.Manifest.Clone();
            manifest.UpdatedAt = PackageManifest.Now();
            contents.SetManifest(manifest);
            PackageArchive.WriteFile(zipPath, contents, reader);
        }

        return report;
    }

    private static JsonObject ParseConfig(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject ?? throw new InvalidPackageException("invalid-config", "config.json must contain a JSON object.", PackageFormat.ConfigEntry);
        }
        catch (System.Text.Json.JsonException)
        {
            throw new InvalidPackageException("invalid-config", "config.json is not valid JSON.", PackageFormat.ConfigEntry);
        }
    }

    /// <summary><c>WD_&lt;SERVER&gt;_&lt;KEY&gt;</c>: upper case, anything that is not a letter or digit as <c>_</c>.</summary>
    private static string VariableName(SecretSlot slot)
        => $"WD_{Sanitize(slot.Owner)}_{Sanitize(slot.IsProvider ? "ApiKey" : slot.Key)}";

    private static string Sanitize(string text)
    {
        string upper = NonAlphanumeric().Replace(text.ToUpperInvariant(), "_").Trim('_');
        return upper.Length == 0 ? "X" : upper;
    }

    [GeneratedRegex("[^A-Z0-9]+")]
    private static partial Regex NonAlphanumeric();
}
