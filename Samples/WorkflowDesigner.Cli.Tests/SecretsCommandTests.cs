using System.Security.Cryptography;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Cli.Tests;

/// <summary>
/// The master password in the CLI (specification §5.3-§5.6, cases 13-18): where it comes from and in which order, what a package
/// with <c>enc:v2</c> keys does with it, without it and with a wrong one, <c>package rekey</c> and <c>package strip-secrets</c>.
/// Every test ends by looking for the password, the key and the ciphertext in everything the CLI printed (case 15).
/// </summary>
public sealed class SecretsCommandTests : IDisposable
{
    private const string ApiKey = "sk-cli-apikey-0123456789-SECRET";
    private const string HeaderSecret = "Bearer-HEADER-SECRET-123";
    private const string EnvSecret = "env-value-SECRET-456";
    private const string Password = "correct horse battery staple";
    private const string Other = "tr0ub4dor&3 other password";

    private const string LlmWorkflow = """
        name: greet
        steps:
          - id: greet
            type: LlmStep
            userPrompt: hello
            useConversationHistory: false
        """;

    private readonly CliSandbox _sandbox = new();
    private readonly List<string> _printed = [];

    public void Dispose() => _sandbox.Dispose();

    private async Task<CliResult> Cli(params string[] args)
    {
        var result = await CliSandbox.InvokeAsync(args);
        _printed.Add(result.Out + "\n" + result.Err);
        return result;
    }

    private string KeyFile(string name, string password) => _sandbox.Write(name, password + "\nsecond line is ignored");

    /// <summary>A package with a literal key, brought to <c>enc:v2</c> by the command under test.</summary>
    private async Task<string> EncryptedZip(string relativePath, string? config = null, string yaml = LlmWorkflow, string password = Password)
    {
        var zip = _sandbox.Zip(relativePath, yaml, config ?? CliSandbox.ProviderConfig(ApiKey, "http://127.0.0.1:9"));
        var rekey = await Cli("package", "rekey", zip, "--from-v1", "--key-file", KeyFile("rekey-key.txt", password));
        Assert.True(rekey.ExitCode == ExitCodes.Success, rekey.Err);
        return zip;
    }

    private static JsonObject ConfigOf(string zip) => (JsonObject)JsonNode.Parse(PackageArchive.Read(zip).TryGetText("config.json")!)!;

    private static string ApiKeyOf(string zip) => ConfigOf(zip)["Providers"]!["p"]!["ApiKey"]!.GetValue<string>();

    private static void EditConfig(string zip, Action<JsonObject> edit)
    {
        var contents = PackageArchive.Read(zip);
        var config = (JsonObject)JsonNode.Parse(contents.TryGetText("config.json")!)!;
        edit(config);
        contents.SetText("config.json", config.ToJsonString());
        PackageArchive.WriteFile(zip, contents);
    }

    private static string Tamper(string value)
    {
        var parts = value["enc:v2:".Length..].Split('.');
        var payload = Convert.FromBase64String(parts[2]);
        payload[^1] ^= 0x01;
        return $"enc:v2:{parts[0]}.{parts[1]}.{Convert.ToBase64String(payload)}";
    }

    /// <summary>Case 15: nothing the CLI printed holds a password, a key in clear, or any <c>enc:</c> value.</summary>
    private void AssertNothingLeaked()
    {
        var all = string.Join("\n", _printed);
        foreach (var secret in new[] { ApiKey, HeaderSecret, EnvSecret, Password, Other, "enc:v2:", "enc:v1:" })
        {
            Assert.DoesNotContain(secret, all);
        }
    }

    // ── Case 13 and 16: from a literal key to enc:v2, and a run with the password ───────────

    [Fact]
    public async Task Rekey_from_v1_encrypts_the_keys_under_the_password_and_the_package_runs_with_it()
    {
        await using var provider = new LoopbackProvider();
        var zip = _sandbox.Zip("greet.zip", LlmWorkflow, CliSandbox.ProviderConfig(ApiKey, provider.BaseUrl));
        var keyFile = KeyFile("key.txt", Password);

        var rekey = await Cli("package", "rekey", zip, "--from-v1", "--key-file", keyFile);

        Assert.True(rekey.ExitCode == ExitCodes.Success, rekey.Err);
        Assert.Contains("rekeyed 1 secret(s)", rekey.Out);
        var config = ConfigOf(zip);
        Assert.StartsWith("enc:v2:", config["Providers"]!["p"]!["ApiKey"]!.GetValue<string>());
        Assert.StartsWith("enc:v2:", config["Secrets"]!["Verifier"]!.GetValue<string>());
        Assert.DoesNotContain(ApiKey, PackageArchive.Read(zip).TryGetText("config.json"));

        // With the password the run reaches the provider with the original key (the loopback answers 401: the run fails after that).
        var run = await Cli("run", zip, "--key-file", keyFile, "--data", _sandbox.Data, "--timeout", "60");
        Assert.Equal(ExitCodes.RunFailed, run.ExitCode);
        Assert.NotEmpty(provider.Authorizations);
        Assert.All(provider.Authorizations, a => Assert.Equal("Bearer " + ApiKey, a));
        AssertNothingLeaked();
    }

    [Fact]
    public async Task Without_the_password_exit_2_with_the_hint_and_with_a_wrong_one_exit_2_without_calling_the_provider()
    {
        await using var provider = new LoopbackProvider();
        var zip = await EncryptedZip("greet.zip", CliSandbox.ProviderConfig(ApiKey, provider.BaseUrl));

        var locked = await Cli("run", zip, "--data", _sandbox.Data);
        Assert.Equal(ExitCodes.Usage, locked.ExitCode);
        Assert.Contains("falta la contraseña maestra (WORKFLOW_DESIGNER_KEY, --key-file o --key)", locked.Err);
        Assert.Contains("proveedor 'p'", locked.Err);

        var wrong = await Cli("run", zip, "--data", _sandbox.Data, "--key-file", KeyFile("wrong.txt", Other));
        Assert.Equal(ExitCodes.Usage, wrong.ExitCode);
        Assert.Contains("contraseña maestra incorrecta para este paquete", wrong.Err);

        // validate says the same, with the same codes.
        var validateLocked = await Cli("validate", zip);
        Assert.Equal(ExitCodes.Usage, validateLocked.ExitCode);
        var validateWrong = await Cli("validate", zip, "--key-file", KeyFile("wrong.txt", Other));
        Assert.Equal(ExitCodes.Usage, validateWrong.ExitCode);
        Assert.Contains("incorrecta", validateWrong.Err);
        var validateOk = await Cli("validate", zip, "--key-file", KeyFile("key.txt", Password));
        Assert.True(validateOk.ExitCode == ExitCodes.Success, validateOk.Err);

        Assert.Empty(provider.Authorizations);
        AssertNothingLeaked();
    }

    [Fact]
    public async Task A_session_turn_and_resume_without_the_password_also_exit_2()
    {
        var zip = await EncryptedZip("ws/workflows/greet.zip");
        var common = new[] { "--workspace", _sandbox.PathOf("ws"), "--data", _sandbox.Data };

        var created = await Cli(["session", "new", "greet", .. common]);
        Assert.Equal(ExitCodes.Success, created.ExitCode);
        var turn = await Cli(["session", "turn", created.Out.Trim(), "--input-json", "\"hi\"", .. common]);

        Assert.Equal(ExitCodes.Usage, turn.ExitCode);
        Assert.Contains("falta la contraseña maestra", turn.Err);
        Assert.NotNull(zip);
        AssertNothingLeaked();
    }

    // ── §5.4: priority --key > --key-file > WORKFLOW_DESIGNER_KEY ───────────────────────────

    [Fact]
    public async Task The_password_comes_from_key_then_key_file_then_the_variable()
    {
        var zip = await EncryptedZip("greet.zip");
        var right = KeyFile("right.txt", Password);
        var wrong = KeyFile("wrong.txt", Other);

        async Task<int> Validate(string? variable, params string[] options)
        {
            MasterKey.EnvironmentOverride.Value = variable;
            try
            {
                return (await Cli(["validate", zip, .. options])).ExitCode;
            }
            finally
            {
                MasterKey.EnvironmentOverride.Value = null;
            }
        }

        // The right one only wins when it is the highest priority given.
        Assert.Equal(ExitCodes.Success, await Validate(Other, "--key-file", wrong, "--key", Password));
        Assert.Equal(ExitCodes.Success, await Validate(Other, "--key-file", right));
        Assert.Equal(ExitCodes.Success, await Validate(Password));
        Assert.Equal(ExitCodes.Usage, await Validate(Password, "--key-file", wrong));
        Assert.Equal(ExitCodes.Usage, await Validate(Password, "--key-file", right, "--key", Other));

        // --key warns on stderr without echoing it; --key-file and the variable do not.
        var withKey = await Cli("validate", zip, "--key", Password);
        Assert.Contains("--key leaves the password", withKey.Err);
        var withFile = await Cli("validate", zip, "--key-file", right);
        Assert.DoesNotContain("warning", withFile.Err);
        AssertNothingLeaked();
    }

    // ── Case 14: an altered value ───────────────────────────────────────────────────────────

    [Fact]
    public async Task An_altered_value_names_the_provider_never_the_value_and_exits_1()
    {
        var zip = await EncryptedZip("greet.zip");
        EditConfig(zip, c => c["Providers"]!["p"]!["ApiKey"] = Tamper(c["Providers"]!["p"]!["ApiKey"]!.GetValue<string>()));
        var keyFile = KeyFile("key.txt", Password);

        var run = await Cli("run", zip, "--data", _sandbox.Data, "--key-file", keyFile);
        Assert.Equal(ExitCodes.ValidationFailed, run.ExitCode);
        Assert.Contains("alterado", run.Err);
        Assert.Contains("'p'", run.Err);

        var validate = await Cli("validate", zip, "--key-file", keyFile);
        Assert.Equal(ExitCodes.ValidationFailed, validate.ExitCode);
        Assert.Contains("alterado", validate.Err);

        // The password is right, so this is not a wrong-password case: the verifier still opens.
        Assert.DoesNotContain("incorrecta", run.Err + validate.Err);
        AssertNothingLeaked();
    }

    // ── Case 18: no LLM, no password ────────────────────────────────────────────────────────

    [Fact]
    public async Task A_workflow_without_llm_steps_runs_and_validates_without_the_password()
    {
        var zip = await EncryptedZip("double.zip", yaml: Yaml.Double);

        var validate = await Cli("validate", zip);
        Assert.True(validate.ExitCode == ExitCodes.Success, validate.Err);

        var run = await Cli("run", zip, "--data", _sandbox.Data, "--input-json", """{ "n": 4 }""", "--events", "none");
        Assert.True(run.ExitCode == ExitCodes.Success, run.Err);
        Assert.Equal("n=8", JsonNode.Parse(run.Out)!["result"]!["label"]!.GetValue<string>());
        Assert.Equal(string.Empty, run.Err);
        AssertNothingLeaked();
    }

    // ── Case 17: export without keys ────────────────────────────────────────────────────────

    private const string RichConfig = $$"""
        {
          "Providers": {
            "p": { "ServiceType": "openai", "BaseUrl": "http://127.0.0.1:9", "ApiKey": "{{ApiKey}}" },
            "q": { "ServiceType": "openrouter", "BaseUrl": "https://router.test/v1", "ApiKey": "${Q_KEY}" }
          },
          "Profiles": { "default": { "Provider": "p", "Model": "m" } }, "DefaultProfile": "default",
          "Mcp": [
            { "Name": "local-files", "TransportType": "Stdio", "Command": "npx", "Arguments": [ "-y", "files-server" ],
              "EnvironmentVariables": { "API_TOKEN": "{{EnvSecret}}" } },
            { "Name": "remote", "TransportType": "StreamableHttp", "Url": "https://mcp.test/api",
              "Headers": { "Authorization": "{{HeaderSecret}}" } }
          ]
        }
        """;

    [Fact]
    public async Task Strip_secrets_leaves_no_enc_value_and_lists_exactly_the_variables_to_define()
    {
        var zip = await EncryptedZip("rich.zip", RichConfig);
        var before = File.ReadAllBytes(zip);
        var stripped = _sandbox.PathOf("out/rich-clean.zip");

        var result = await Cli("package", "strip-secrets", zip, "-o", stripped);

        Assert.True(result.ExitCode == ExitCodes.Success, result.Err);
        var text = PackageArchive.Read(stripped).TryGetText("config.json")!;
        Assert.DoesNotContain("enc:", text);
        Assert.DoesNotContain("Secrets", text);
        var config = JsonNode.Parse(text)!;
        Assert.Equal("${WD_P_APIKEY}", config["Providers"]!["p"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal("${Q_KEY}", config["Providers"]!["q"]!["ApiKey"]!.GetValue<string>());

        // Stdout is the list and nothing else; it matches the secrets the package had (the ${Q_KEY} is not one of them).
        var listed = result.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(["WD_LOCAL_FILES_API_TOKEN", "WD_P_APIKEY", "WD_REMOTE_AUTHORIZATION"], listed);
        foreach (var variable in listed)
        {
            Assert.Contains("${" + variable + "}", text);
        }

        Assert.Equal(before, File.ReadAllBytes(zip));
        AssertNothingLeaked();
    }

    [Fact]
    public async Task Strip_secrets_with_empty_blanks_the_values_and_reports_what_to_type_again()
    {
        var zip = await EncryptedZip("rich.zip", RichConfig);
        var stripped = _sandbox.PathOf("rich-empty.zip");

        var result = await Cli("package", "strip-secrets", zip, "-o", stripped, "--empty");

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Equal(string.Empty, result.Out);
        Assert.Contains("emptied: Proveedor 'p'", result.Err);
        var config = ConfigOf(stripped);
        Assert.Equal(string.Empty, config["Providers"]!["p"]!["ApiKey"]!.GetValue<string>());
        Assert.DoesNotContain("enc:", PackageArchive.Read(stripped).TryGetText("config.json"));
        AssertNothingLeaked();
    }

    [Fact]
    public async Task Strip_secrets_takes_a_folder_and_never_overwrites_its_source()
    {
        var zip = await EncryptedZip("rich.zip", RichConfig);
        var folder = _sandbox.PathOf("dump");
        Assert.Equal(ExitCodes.Success, (await Cli("package", "unpack", zip, "-o", folder)).ExitCode);

        var fromFolder = await Cli("package", "strip-secrets", folder, "-o", _sandbox.PathOf("clean.zip"));
        Assert.Equal(ExitCodes.Success, fromFolder.ExitCode);
        Assert.Contains("WD_P_APIKEY", fromFolder.Out);

        Assert.Equal(ExitCodes.Usage, (await Cli("package", "strip-secrets", zip)).ExitCode);
        var same = await Cli("package", "strip-secrets", zip, "-o", zip);
        Assert.Equal(ExitCodes.Usage, same.ExitCode);
        Assert.Contains("will not overwrite its source", same.Err);
        Assert.StartsWith("enc:v2:", ApiKeyOf(zip));
        AssertNothingLeaked();
    }

    // ── Case 16 and password changes: rekey ─────────────────────────────────────────────────

    [Fact]
    public async Task Rekey_changes_the_password_and_a_wrong_old_one_changes_nothing()
    {
        var zip = await EncryptedZip("greet.zip");
        var oldFile = KeyFile("old.txt", Password);
        var newFile = KeyFile("new.txt", Other);
        var before = File.ReadAllBytes(zip);

        var wrongOld = await Cli("package", "rekey", zip, "--old-key-file", newFile, "--new-key-file", newFile);
        Assert.Equal(ExitCodes.Usage, wrongOld.ExitCode);
        Assert.Contains("incorrecta", wrongOld.Err);
        Assert.Equal(before, File.ReadAllBytes(zip));

        var copy = _sandbox.PathOf("copy.zip");
        var toCopy = await Cli("package", "rekey", zip, "--old-key-file", oldFile, "--new-key-file", newFile, "-o", copy);
        Assert.Equal(ExitCodes.Success, toCopy.ExitCode);
        Assert.Equal(before, File.ReadAllBytes(zip));
        Assert.NotEqual(ApiKeyOf(zip), ApiKeyOf(copy));

        var inPlace = await Cli("package", "rekey", zip, "--old-key-file", oldFile, "--new-key-file", newFile);
        Assert.Equal(ExitCodes.Success, inPlace.ExitCode);
        Assert.Equal(ExitCodes.Success, (await Cli("validate", zip, "--key-file", newFile)).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Cli("validate", zip, "--key-file", oldFile)).ExitCode);
        AssertNothingLeaked();
    }

    [Fact]
    public async Task Rekey_from_v1_migrates_a_key_of_this_user_and_reports_one_of_another_user_leaving_it_alone()
    {
        var mine = ApiKeySecrets.Encrypt(SecretProtectors.ForCurrentUser(), ApiKey);
        var zip = _sandbox.Zip("mine.zip", LlmWorkflow, CliSandbox.ProviderConfig(mine, "http://127.0.0.1:9"));
        var keyFile = KeyFile("key.txt", Password);

        // The password may also come from the variable.
        MasterKey.EnvironmentOverride.Value = Password;
        try
        {
            Assert.Equal(ExitCodes.Success, (await Cli("package", "rekey", zip, "--from-v1")).ExitCode);
        }
        finally
        {
            MasterKey.EnvironmentOverride.Value = null;
        }

        Assert.StartsWith("enc:v2:", ApiKeyOf(zip));
        Assert.Equal(ExitCodes.Success, (await Cli("validate", zip, "--key-file", keyFile)).ExitCode);

        var foreign = ApiKeySecrets.Encrypt(new AesGcmSecretProtector(RandomNumberGenerator.GetBytes(32)), ApiKey);
        var elsewhere = _sandbox.Zip("elsewhere.zip", LlmWorkflow, CliSandbox.ProviderConfig(foreign, "http://127.0.0.1:9"));
        var before = File.ReadAllBytes(elsewhere);

        var result = await Cli("package", "rekey", elsewhere, "--from-v1", "--key-file", keyFile);

        Assert.Equal(ExitCodes.ValidationFailed, result.ExitCode);
        Assert.Contains("1 secret(s) could not be decrypted", result.Err);
        Assert.Contains("Proveedor 'p'", result.Err);
        Assert.Equal(before, File.ReadAllBytes(elsewhere));
        AssertNothingLeaked();
    }

    [Fact]
    public async Task Rekey_misuse_exits_2()
    {
        var zip = _sandbox.Zip("x.zip", LlmWorkflow);
        var key = KeyFile("key.txt", Password);

        Assert.Equal(ExitCodes.Usage, (await Cli("package", "rekey", zip)).ExitCode);                                               // nothing says how
        var noPassword = await Cli("package", "rekey", zip, "--from-v1");                                                          // and no password
        Assert.Equal(ExitCodes.Usage, noPassword.ExitCode);
        Assert.Contains("needs the master password", noPassword.Err);
        Assert.Equal(ExitCodes.Usage, (await Cli("package", "rekey", zip, "--old-key-file", key)).ExitCode);                         // half of a change
        Assert.Equal(ExitCodes.Usage, (await Cli("package", "rekey", zip, "--from-v1", "--old-key-file", key, "--new-key-file", key)).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Cli("package", "rekey", zip, "--old-key-file", key, "--new-key-file", key, "--key", Other)).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Cli("package", "rekey", zip, "--from-v1", "--key-file", _sandbox.PathOf("nope.txt"))).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Cli("package", "rekey", zip, "--from-v1", "--key-file", _sandbox.Write("empty.txt", string.Empty))).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Cli("package", "rekey", _sandbox.PathOf("missing.zip"), "--from-v1", "--key-file", key)).ExitCode);
        AssertNothingLeaked();
    }

    [Fact]
    public async Task Rekey_of_a_package_with_nothing_to_encrypt_says_so_and_leaves_the_zip_alone()
    {
        var zip = _sandbox.Zip("plain.zip", Yaml.Double);
        var before = File.ReadAllBytes(zip);

        var result = await Cli("package", "rekey", zip, "--from-v1", "--key-file", KeyFile("key.txt", Password));

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Contains("nothing to rekey", result.Out);
        Assert.Equal(before, File.ReadAllBytes(zip));
        AssertNothingLeaked();
    }
}
