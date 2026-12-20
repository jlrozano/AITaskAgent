using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// P2: portable secrets (<c>enc:v2:</c>, AES-256-GCM with a PBKDF2 key from the master password), the verifier, distinguishable
/// errors, v1 migration, export without keys, rekey and the unlock flow. Acceptance cases 13-18 of the specification. Key derivation
/// uses 1 000 iterations here (the product writes 600 000).
/// </summary>
public sealed partial class SecretsV2Tests
{
    private const string Secret = "sk-test-0123456789-SECRET";
    private const string HeaderSecret = "Bearer HEADER-SECRET-987";
    private const string Password = "correct horse battery staple";

    private static JsonObject Environment(string apiKey, string provider = "Fake") => new()
    {
        ["DefaultProfile"] = "default",
        ["Providers"] = new JsonObject
        {
            [provider] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://localhost:1", ["ApiKey"] = apiKey },
            ["Env"] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://localhost:2", ["ApiKey"] = "${SOME_VARIABLE}" }
        },
        ["Profiles"] = new JsonObject { ["default"] = new JsonObject { ["Provider"] = provider, ["Model"] = "fake-model" } }
    };

    private static JsonObject WithMcp(JsonObject env, string header)
    {
        env["Mcp"] = new JsonArray(new JsonObject
        {
            ["Name"] = "docs", ["TransportType"] = "StreamableHttp", ["Url"] = "http://localhost:9/mcp",
            ["Headers"] = new JsonObject { ["Authorization"] = header }
        });
        return env;
    }

    private static WorkflowDocument GreetDocument() => new()
    {
        Name = "greeting",
        Steps =
        [
            new StepNode { Id = "greet", Type = "LlmStep", Properties = new JsonObject { ["userPrompt"] = "Say hi to {{input.name}}", ["useConversationHistory"] = false } }
        ]
    };

    private static WorkflowDocument ScriptDocument() => new()
    {
        Name = "plain",
        Steps = [new StepNode { Id = "echo", Type = "ScriptStep", Properties = new JsonObject { ["script"] = "return { echoed: input.name };" } }]
    };

    private static JsonObject Stored(TestWorkspace ws, PackageSession? session = null)
        => (JsonObject)JsonNode.Parse(File.ReadAllText((session ?? ws.Main).Workspace.ConfigPath))!;

    private static string StoredKey(TestWorkspace ws, string provider = "Fake", PackageSession? session = null)
        => Stored(ws, session)["Providers"]![provider]!["ApiKey"]!.GetValue<string>();

    private static (byte[] Salt, int Iterations, byte[] Payload) Parse(string value)
    {
        Assert.True(ApiKeySecrets.TryParseV2(value, out byte[] salt, out int iterations, out byte[] payload));
        return (salt, iterations, payload);
    }

    private static string Tamper(string value)
    {
        (byte[] salt, int iterations, byte[] payload) = Parse(value);
        payload[^1] ^= 0x5A;
        return $"{ApiKeySecrets.PrefixV2}{PasswordSecretProtector.ToBase64Url(salt)}.{iterations}.{Convert.ToBase64String(payload)}";
    }

    /// <summary>None of the secret material appears in <paramref name="text"/>: the key, the password, the ciphertext or a piece of it.</summary>
    private static void AssertClean(string text, params string[] ciphertexts)
    {
        Assert.DoesNotContain(Secret, text);
        Assert.DoesNotContain(HeaderSecret, text);
        Assert.DoesNotContain(Password, text);
        foreach (string encrypted in ciphertexts)
        {
            Assert.DoesNotContain(encrypted, text);
            string body = encrypted.StartsWith(ApiKeySecrets.PrefixV2, StringComparison.Ordinal) ? encrypted[(encrypted.LastIndexOf('.') + 1)..] : encrypted;
            if (body.Length >= 16)
            {
                Assert.DoesNotContain(body[..16], text);
            }
        }
    }

    [GeneratedRegex(@"^enc:v2:[A-Za-z0-9_-]{22}\.1000\.[A-Za-z0-9+/]+={0,2}$")]
    private static partial Regex V2Format();

    // ── Format ───────────────────────────────────────────────────────────────

    [Fact]
    public void The_published_format_is_what_plain_cryptographic_primitives_read_and_write()
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(Password), salt, 1000, HashAlgorithmName.SHA256, 32);
        byte[] associated = Encoding.UTF8.GetBytes("WorkflowDesigner.Secret.v2");

        // Written by hand with the primitives of the specification (§5.2): the product reads it.
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] plain = Encoding.UTF8.GetBytes(Secret);
        byte[] cipher = new byte[plain.Length];
        byte[] tag = new byte[16];
        using (AesGcm aes = new(key, 16))
        {
            aes.Encrypt(nonce, plain, cipher, tag, associated);
        }

        string byHand = $"enc:v2:{PasswordSecretProtector.ToBase64Url(salt)}.1000.{Convert.ToBase64String([.. nonce, .. tag, .. cipher])}";
        MasterKeyProvider keys = TestKeys.NewUnlocked(Password);
        Assert.Equal(Secret, ApiKeySecrets.DecryptV2(keys, "p", "x", byHand));

        // Written by the product: the primitives read it.
        string ours = ApiKeySecrets.EncryptV2(new PasswordSecretProtector(keys, salt, 1000), Secret);
        Assert.Matches(V2Format(), ours);
        (_, _, byte[] payload) = Parse(ours);
        byte[] decrypted = new byte[payload.Length - 28];
        using (AesGcm aes = new(key, 16))
        {
            aes.Decrypt(payload.AsSpan(0, 12), payload.AsSpan(28), payload.AsSpan(12, 16), decrypted, associated);
        }

        Assert.Equal(Secret, Encoding.UTF8.GetString(decrypted));
        Assert.NotEqual(ours, ApiKeySecrets.EncryptV2(new PasswordSecretProtector(keys, salt, 1000), Secret));
    }

    [Fact]
    public void The_product_writes_600000_iterations_and_a_value_made_with_them_round_trips()
    {
        Assert.Equal(600_000, PasswordSecretProtector.DefaultIterations);
        MasterKeyProvider keys = MasterKeyProvider.ForPassword(Password);
        Assert.Equal(600_000, keys.Iterations);

        string value = ApiKeySecrets.EncryptV2(new PasswordSecretProtector(keys, PasswordSecretProtector.NewSalt(), keys.Iterations), Secret);

        Assert.StartsWith(ApiKeySecrets.PrefixV2, value);
        Assert.Equal(600_000, Parse(value).Iterations);
        Assert.Equal(Secret, ApiKeySecrets.DecryptV2(keys, "p", "x", value));
    }

    [Fact]
    public void Malformed_values_are_not_v2_values_and_iterations_are_bounded()
    {
        Assert.False(ApiKeySecrets.TryParseV2("enc:v2:abc", out _, out _, out _));
        Assert.False(ApiKeySecrets.TryParseV2("enc:v2:AAAAAAAAAAAAAAAAAAAAAA.5.AAAA", out _, out _, out _));
        Assert.False(ApiKeySecrets.TryParseV2("enc:v2:AAAAAAAAAAAAAAAAAAAAAA.999999999999.AAAA", out _, out _, out _));
        Assert.False(ApiKeySecrets.TryParseV2("enc:v1:AAAA", out _, out _, out _));
        Assert.True(ApiKeySecrets.IsEncrypted("enc:v1:x") && ApiKeySecrets.IsEncrypted("enc:v2:x") && !ApiKeySecrets.IsEncrypted("${X}"));

        // A hostile package cannot make a read derive for minutes: out-of-range iterations read as altered, without deriving.
        MasterKeyProvider keys = TestKeys.NewUnlocked(Password);
        ApiKeyDecryptionException ex = Assert.Throws<ApiKeyDecryptionException>(() => ApiKeySecrets.DecryptV2(keys, "p", "el proveedor 'p'", "enc:v2:AAAAAAAAAAAAAAAAAAAAAA.2000000000.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"));
        Assert.Equal(SecretFailure.Tampered, ex.Reason);
    }

    // ── Saving and reading ───────────────────────────────────────────────────

    [Fact]
    public async Task An_unlocked_save_writes_enc_v2_with_a_verifier_reads_masked_and_decrypts_for_the_engine()
    {
        await using TestWorkspace ws = new();
        ws.Keys.Unlock(Password);

        ConfigSaveResult result = ws.Environment.SaveWithReport(Environment(Secret));

        Assert.Empty(result.Warnings);
        string file = File.ReadAllText(ws.Store.ConfigPath);
        Assert.DoesNotContain(Secret, file);
        string stored = StoredKey(ws);
        Assert.Matches(V2Format(), stored);
        string verifier = ConfigSecrets.GetVerifier(Stored(ws))!;
        Assert.Matches(V2Format(), verifier);
        Assert.Contains("${SOME_VARIABLE}", file);

        JsonObject read = ws.Environment.Read();
        Assert.Equal(ConfigStore.Mask, read["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal("${SOME_VARIABLE}", read["Providers"]!["Env"]!["ApiKey"]!.GetValue<string>());
        Assert.DoesNotContain(ApiKeySecrets.PrefixV2, read["Providers"]!.ToJsonString());
        Assert.Equal(verifier, ConfigSecrets.GetVerifier(read));

        Assert.Equal(Secret, ws.Environment.ReadForEngine()!["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());

        // The mask keeps the stored value as it is.
        JsonObject edited = ws.Environment.Read();
        edited["Profiles"]!["default"]!["Model"] = "other-model";
        ws.Environment.Save(edited);
        Assert.Equal(stored, StoredKey(ws));
        Assert.Equal(verifier, ConfigSecrets.GetVerifier(Stored(ws)));
    }

    [Fact]
    public async Task One_salt_per_configuration_every_value_carries_it_and_the_derived_key_is_cached()
    {
        await using TestWorkspace ws = new();
        ws.Keys.Unlock(Password);
        JsonObject env = WithMcp(Environment(Secret), HeaderSecret);
        env["Providers"]!["Second"] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://localhost:3", ["ApiKey"] = "another-key" };

        ws.Environment.Save(env);

        JsonObject file = Stored(ws);
        string[] values =
        [
            file["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>(),
            file["Providers"]!["Second"]!["ApiKey"]!.GetValue<string>(),
            file["Mcp"]![0]!["Headers"]!["Authorization"]!.GetValue<string>(),
            ConfigSecrets.GetVerifier(file)!
        ];
        Assert.All(values, v => Assert.StartsWith(ApiKeySecrets.PrefixV2, v));
        byte[][] salts = [.. values.Select(v => Parse(v).Salt)];
        Assert.All(salts, s => Assert.Equal(salts[0], s));
        Assert.Equal(4, values.Select(v => Convert.ToBase64String(Parse(v).Payload)).Distinct().Count());
        Assert.All(values, v => Assert.Equal(1000, Parse(v).Iterations));

        Assert.True(ws.Keys.TryDeriveKey(salts[0], 1000, out byte[] first));
        Assert.True(ws.Keys.TryDeriveKey(salts[0], 1000, out byte[] second));
        Assert.Same(first, second);

        JsonObject engine = ws.Environment.ReadForEngine()!;
        Assert.Equal(HeaderSecret, engine["Mcp"]![0]!["Headers"]!["Authorization"]!.GetValue<string>());
        Assert.Equal("another-key", engine["Providers"]!["Second"]!["ApiKey"]!.GetValue<string>());
        Assert.DoesNotContain(HeaderSecret, ws.Environment.Read().ToJsonString());
    }

    [Fact]
    public async Task Without_a_password_new_keys_fall_back_to_the_users_own_encryption_with_a_warning_unless_required()
    {
        await using TestWorkspace ws = new();

        ConfigSaveResult result = ws.Environment.SaveWithReport(Environment(Secret));

        Assert.StartsWith(ApiKeySecrets.Prefix, StoredKey(ws));
        Assert.Null(ConfigSecrets.GetVerifier(Stored(ws)));
        Assert.Contains(result.Warnings, w => w.Contains("'Fake'") && w.Contains("enc:v1"));
        AssertClean(string.Join(" ", result.Warnings));

        await using TestWorkspace strict = new(configure: o => o.RequireMasterKeyForNewSecrets = true);
        string before = File.Exists(strict.Store.ConfigPath) ? File.ReadAllText(strict.Store.ConfigPath) : string.Empty;
        SecretsLockedException ex = Assert.Throws<SecretsLockedException>(() => strict.Environment.Save(Environment(Secret)));
        Assert.Equal("secrets_locked", ex.Code);
        Assert.Equal(before, File.Exists(strict.Store.ConfigPath) ? File.ReadAllText(strict.Store.ConfigPath) : string.Empty);
        AssertClean(ex.ToString());

        // Variables and an empty key never need the password.
        strict.Environment.Save(Environment("${FAKE_KEY}"));
        Assert.Equal("${FAKE_KEY}", StoredKey(strict));
    }

    [Fact]
    public async Task A_save_with_the_wrong_password_for_a_configuration_with_a_verifier_is_refused_and_writes_nothing()
    {
        await using TestWorkspace ws = new();
        ws.Keys.Unlock(Password);
        ws.Environment.Save(Environment(Secret));
        string before = File.ReadAllText(ws.Store.ConfigPath);

        ws.Keys.Lock();
        ws.Keys.Unlock("another password");
        WrongMasterKeyException ex = Assert.Throws<WrongMasterKeyException>(() => ws.Environment.Save(Environment("a-new-literal-key")));

        Assert.Equal("wrong_master_key", ex.Code);
        Assert.Equal(before, File.ReadAllText(ws.Store.ConfigPath));
        AssertClean(ex.ToString());
        Assert.DoesNotContain("another password", ex.ToString());
    }

    [Fact]
    public async Task A_value_with_another_salt_is_reencrypted_to_the_salt_of_the_configuration_on_save()
    {
        await using TestWorkspace ws = new();
        ws.Keys.Unlock(Password);
        ws.Environment.Save(Environment(Secret));
        byte[] salt = Parse(ConfigSecrets.GetVerifier(Stored(ws))!).Salt;

        // Another configuration (another salt) with the same password: a value copied from it keeps working and gets this salt.
        string foreign = ApiKeySecrets.EncryptV2(new PasswordSecretProtector(ws.Keys, PasswordSecretProtector.NewSalt(), 1000), "foreign-key");
        Assert.NotEqual(salt, Parse(foreign).Salt);
        JsonObject env = ws.Environment.Read();
        env["Providers"]!["Env"]!["ApiKey"] = foreign;
        ws.Environment.Save(env);

        string moved = StoredKey(ws, "Env");
        Assert.Equal(salt, Parse(moved).Salt);
        Assert.Equal("foreign-key", ws.Environment.ReadForEngine()!["Providers"]!["Env"]!["ApiKey"]!.GetValue<string>());
    }

    // ── Case 13: another machine, with and without the password ──────────────

    [Fact]
    public async Task A_package_with_enc_v2_runs_on_another_machine_with_the_password_and_not_without_it_or_with_another()
    {
        byte[] zip;
        await using (TestWorkspace origin = new(keys: TestKeys.NewUnlocked(Password)))
        {
            origin.Environment.Save(Environment(Secret));
            origin.Save();
            zip = origin.Packages.Export(origin.Id).Content;
        }

        // The other machine: another user (another DPAPI / key file), the same password.
        await using (TestWorkspace machine = new(protector: TestProtectors.OtherUser, keys: TestKeys.NewUnlocked(Password), respond: _ => "hello Ana"))
        {
            PackageSummary imported = machine.Packages.Import(new MemoryStream(zip), "imported");
            string runId = await machine.Runs.StartAsync(new RunRequest
            {
                PackageId = imported.Id, Source = PackageSource.Saved, Document = GreetDocument(), Input = JsonNode.Parse("""{ "name": "Ana" }""")
            });
            RunInfo info = await machine.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Equal(RunStatuses.Completed, info.Status);
            Assert.Equal(Secret, Assert.Single(machine.Llm.ApiKeys));
        }

        // Without the password: validation says the keys are locked; a run is refused with the typed error.
        await using (TestWorkspace locked = new(protector: TestProtectors.OtherUser))
        {
            PackageSummary imported = locked.Packages.Import(new MemoryStream(zip), "imported");
            PackageSession session = locked.Packages.Open(imported.Id!).Session!;
            ValidationResult validation = await locked.Validator.ValidateAsync(session, GreetDocument());
            Assert.False(validation.Ok);
            Assert.Contains("Claves bloqueadas", Assert.Single(validation.Errors).Message);
            Assert.Equal("secrets_locked", Assert.Single(validation.Errors).Code);
            SecretsLockedException ex = await Assert.ThrowsAsync<SecretsLockedException>(
                () => locked.Runs.StartAsync(new RunRequest { PackageId = imported.Id, Source = PackageSource.Saved, Document = GreetDocument() }));
            Assert.Equal(SecretFailure.Locked, ex.Reason);
            Assert.Equal("secrets_locked", ex.Code);
            Assert.Equal("Fake", ex.Provider);
            Assert.Equal(0, locked.Llm.Calls);
        }

        // With another password: «contraseña incorrecta», and nothing else is decrypted.
        await using (TestWorkspace wrong = new(protector: TestProtectors.OtherUser, keys: TestKeys.NewUnlocked("not the password")))
        {
            PackageSummary imported = wrong.Packages.Import(new MemoryStream(zip), "imported");
            PackageSession session = wrong.Packages.Open(imported.Id!).Session!;
            ValidationResult validation = await wrong.Validator.ValidateAsync(session, GreetDocument());
            Assert.Contains("Contraseña maestra incorrecta", Assert.Single(validation.Errors).Message);
            Assert.Equal("wrong_master_key", Assert.Single(validation.Errors).Code);
            WrongMasterKeyException ex = await Assert.ThrowsAsync<WrongMasterKeyException>(
                () => wrong.Runs.StartAsync(new RunRequest { PackageId = imported.Id, Source = PackageSource.Saved, Document = GreetDocument() }));
            Assert.Equal("wrong_master_key", ex.Code);
            Assert.DoesNotContain("not the password", ex.ToString());
            Assert.Equal(0, wrong.Llm.Calls);
        }
    }

    // ── Case 14: an altered value ────────────────────────────────────────────

    [Fact]
    public async Task An_altered_value_is_reported_with_the_provider_and_without_the_value()
    {
        await using TestWorkspace ws = new();
        ws.Keys.Unlock(Password);
        ws.Environment.Save(Environment(Secret));
        string tampered = Tamper(StoredKey(ws));
        JsonObject file = Stored(ws);
        file["Providers"]!["Fake"]!["ApiKey"] = tampered;
        File.WriteAllText(ws.Store.ConfigPath, file.ToJsonString());

        ApiKeyDecryptionException ex = Assert.Throws<ApiKeyDecryptionException>(() => ws.Environment.ReadForEngine());

        Assert.Equal(SecretFailure.Tampered, ex.Reason);
        Assert.Equal("secret_tampered", ex.Code);
        Assert.Equal("Fake", ex.Provider);
        Assert.Contains("El valor de el proveedor 'Fake' está alterado", ex.Message);
        AssertClean(ex.ToString(), tampered);

        ValidationResult validation = await ws.Validator.ValidateAsync(ws.Main, GreetDocument());
        Assert.False(validation.Ok);
        Assert.Contains("'Fake'", Assert.Single(validation.Errors).Message);
        AssertClean(validation.Errors[0].Message, tampered);

        WorkflowValidationException run = await Assert.ThrowsAsync<WorkflowValidationException>(() => ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = GreetDocument() }));
        Assert.Contains("alterado", run.Message);
        AssertClean(run.Message, tampered);
        Assert.Equal(0, ws.Llm.Calls);

        // The verifier opens, so this is not a wrong password: the rest of the configuration still reads.
        Assert.Equal(ConfigStore.Mask, ws.Environment.Read()["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
    }

    // ── Case 15: nothing secret in errors, logs or events ────────────────────

    [Fact]
    public async Task Neither_the_password_nor_the_key_nor_the_ciphertext_appear_in_errors_events_logs_or_listings()
    {
        CapturingLoggerProvider logs = new();
        await using TestWorkspace ws = new(respond: _ => "hello Ana", keys: TestKeys.NewUnlocked(Password), configure: options =>
        {
            Action<IServiceCollection>? previous = options.ConfigureEngineServices;
            options.ConfigureEngineServices = services =>
            {
                previous?.Invoke(services);
                services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
            };
        });
        ws.Environment.Save(WithMcp(Environment(Secret), HeaderSecret));
        ws.Save();
        string storedKey = StoredKey(ws);
        string storedHeader = Stored(ws)["Mcp"]![0]!["Headers"]!["Authorization"]!.GetValue<string>();
        string verifier = ConfigSecrets.GetVerifier(Stored(ws))!;
        string[] ciphertexts = [storedKey, storedHeader, verifier];
        StringBuilder everything = new();

        // A good run.
        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = GreetDocument(), Input = JsonNode.Parse("""{ "name": "Ana" }""") });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(RunStatuses.Completed, info.Status);
        Assert.Equal(Secret, Assert.Single(ws.Llm.ApiKeys));
        everything.AppendLine(WorkflowJson.Serialize(ws.Runs.GetEvents(runId)!.Snapshot())).AppendLine(WorkflowJson.Serialize(info));

        // The listings and the reads the API serves.
        // (The Secrets section of the read, with the verifier, is the one place a ciphertext is served: it holds no key.)
        JsonObject listing = ws.Environment.Read();
        listing.Remove("Secrets");
        everything.AppendLine(listing.ToJsonString());
        everything.AppendLine(WorkflowJson.Serialize(ws.Packages.List()));
        everything.AppendLine(WorkflowJson.Serialize(ws.Secrets.Status()));

        // Locked, wrong password, altered value: every error text and ToString.
        ws.Keys.Lock();
        SecretsLockedException locked = Assert.Throws<SecretsLockedException>(() => ws.Environment.ReadForEngine());
        everything.AppendLine(locked.ToString());
        ValidationResult lockedValidation = await ws.Validator.ValidateAsync(ws.Main, GreetDocument());
        everything.AppendLine(string.Join(" ", lockedValidation.Errors.Select(e => e.Message)));

        ws.Keys.Unlock("another password");
        everything.AppendLine(Assert.Throws<WrongMasterKeyException>(() => ws.Environment.ReadForEngine()).ToString());
        ValidationResult wrongValidation = await ws.Validator.ValidateAsync(ws.Main, GreetDocument());
        everything.AppendLine(string.Join(" ", wrongValidation.Errors.Select(e => e.Message)));
        everything.AppendLine((await Assert.ThrowsAsync<WrongMasterKeyException>(() => ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = GreetDocument() }))).ToString());

        ws.Keys.Lock();
        ws.Keys.Unlock(Password);
        string tampered = Tamper(storedKey);
        JsonObject file = Stored(ws);
        file["Providers"]!["Fake"]!["ApiKey"] = tampered;
        File.WriteAllText(ws.Store.ConfigPath, file.ToJsonString());
        everything.AppendLine(Assert.Throws<ApiKeyDecryptionException>(() => ws.Environment.ReadForEngine()).ToString());
        ValidationResult tamperedValidation = await ws.Validator.ValidateAsync(ws.Main, GreetDocument());
        everything.AppendLine(string.Join(" ", tamperedValidation.Errors.Select(e => e.Message)));
        everything.AppendLine((await Assert.ThrowsAsync<WorkflowValidationException>(() => ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = GreetDocument() }))).ToString());

        // Wrong password on save and the provider object itself.
        ws.Keys.Lock();
        ws.Keys.Unlock("a third password");
        everything.AppendLine(Assert.Throws<WrongMasterKeyException>(() => ws.Environment.Save(Environment("literal"))).ToString());
        everything.AppendLine(ws.Keys.ToString());
        everything.AppendLine(logs.Text);

        string text = everything.ToString();
        AssertClean(text, [.. ciphertexts, tampered]);
        Assert.DoesNotContain("another password", text);
        Assert.DoesNotContain("a third password", text);
    }

    // ── Case 16: migration from enc:v1 ───────────────────────────────────────

    [Fact]
    public async Task An_enc_v1_key_of_the_same_user_becomes_v2_when_the_package_is_saved_with_the_password_unlocked()
    {
        await using TestWorkspace ws = new();
        string v1 = ApiKeySecrets.Encrypt(ws.Protector, Secret);
        File.WriteAllText(ws.Store.ConfigPath, WithMcp(Environment(v1), ApiKeySecrets.Encrypt(ws.Protector, HeaderSecret)).ToJsonString());

        // Locked: saved as it is, with a warning (it keeps working on this machine and user).
        SaveResult locked = ws.Packages.Save(ws.Main);
        Assert.Equal(v1, StoredKey(ws));
        Assert.Contains(locked.Warnings!, w => w.Contains("'Fake'") && w.Contains("enc:v1"));
        Assert.Equal(Secret, ws.Environment.ReadForEngine()!["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());

        // Unlocked: the next save recrypts them.
        ws.Keys.Unlock(Password);
        SaveResult saved = ws.Packages.Save(ws.Main);
        Assert.True(saved.Changed);
        Assert.Empty(saved.Warnings!);
        Assert.StartsWith(ApiKeySecrets.PrefixV2, StoredKey(ws));
        Assert.StartsWith(ApiKeySecrets.PrefixV2, Stored(ws)["Mcp"]![0]!["Headers"]!["Authorization"]!.GetValue<string>());
        Assert.NotNull(ConfigSecrets.GetVerifier(Stored(ws)));
        JsonObject engine = ws.Environment.ReadForEngine()!;
        Assert.Equal(Secret, engine["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal(HeaderSecret, engine["Mcp"]![0]!["Headers"]!["Authorization"]!.GetValue<string>());
        string zipConfig = PackageArchive.Read(ws.Packages.Export(ws.Id).Content, ws.Reader).TryGetText(PackageFormat.ConfigEntry)!;
        Assert.DoesNotContain(ApiKeySecrets.Prefix, zipConfig);
        Assert.DoesNotContain(Secret, zipConfig);

        // Saving again changes nothing (no endless re-encryption).
        string stable = StoredKey(ws);
        SaveResult again = ws.Packages.Save(ws.Main);
        Assert.False(again.Changed);
        Assert.Equal(stable, StoredKey(ws));
    }

    [Fact]
    public async Task An_enc_v1_key_of_another_user_is_kept_with_a_warning_on_save_and_rejected_by_the_editor()
    {
        await using TestWorkspace ws = new();
        ws.Keys.Unlock(Password);
        string foreign = ApiKeySecrets.Encrypt(TestProtectors.OtherUser, Secret);
        File.WriteAllText(ws.Store.ConfigPath, Environment(foreign).ToJsonString());

        SaveResult saved = ws.Packages.Save(ws.Main);

        Assert.Equal(foreign, StoredKey(ws));
        string warning = Assert.Single(saved.Warnings!);
        Assert.Contains("another user or on another machine", warning);
        AssertClean(warning, foreign);

        EnvironmentValidationException ex = Assert.Throws<EnvironmentValidationException>(() => ws.Environment.Save(Environment(foreign)));
        Assert.Contains(ex.Errors, e => e.Contains("Cannot decrypt the API key of provider 'Fake'"));
        AssertClean(ex.Message, foreign);
    }

    [Fact]
    public async Task A_save_with_a_password_that_does_not_open_the_package_leaves_its_secrets_alone_with_a_warning()
    {
        await using TestWorkspace ws = new();
        ws.Keys.Unlock(Password);
        ws.Environment.Save(Environment(Secret));
        ws.Save();
        string before = File.ReadAllText(ws.Store.ConfigPath);

        ws.Keys.Lock();
        ws.Keys.Unlock("another password");
        JsonObject file = Stored(ws);
        file["Providers"]!["Env"]!["ApiKey"] = "a-literal-typed-by-hand";
        File.WriteAllText(ws.Store.ConfigPath, file.ToJsonString());
        SaveResult saved = ws.Packages.Save(ws.Main);

        string warning = Assert.Single(saved.Warnings!);
        Assert.Contains("no corresponde a este paquete", warning);
        Assert.Equal("a-literal-typed-by-hand", Stored(ws)["Providers"]!["Env"]!["ApiKey"]!.GetValue<string>());
        Assert.NotEqual(before, File.ReadAllText(ws.Store.ConfigPath));
    }

    // ── Case 17: export without keys ─────────────────────────────────────────

    [Fact]
    public async Task An_export_without_keys_has_no_enc_values_and_lists_the_variables_to_define()
    {
        await using TestWorkspace ws = new(keys: TestKeys.NewUnlocked(Password));
        JsonObject env = WithMcp(Environment(Secret), HeaderSecret);
        env["Mcp"]![0]!["EnvironmentVariables"] = new JsonObject { ["API_TOKEN"] = "token-123456", ["EMPTY_ONE"] = string.Empty, ["FROM_ENV"] = "${HOME_TOKEN}" };
        ws.Environment.Save(env);
        ws.Save();
        byte[] saved = ws.Packages.Export(ws.Id).Content;
        Assert.Contains(ApiKeySecrets.PrefixV2, PackageArchive.Read(saved, ws.Reader).TryGetText(PackageFormat.ConfigEntry)!);

        ExportedPackage export = ws.Packages.Export(ws.Id, SecretsExportMode.Strip);

        PackageContents contents = PackageArchive.Read(export.Content, ws.Reader);
        string config = contents.TryGetText(PackageFormat.ConfigEntry)!;
        Assert.DoesNotContain("enc:", config);
        Assert.DoesNotContain(Secret, config);
        Assert.DoesNotContain(HeaderSecret, config);
        Assert.DoesNotContain("token-123456", config);
        Assert.DoesNotContain("Secrets", config);
        Assert.Contains("${SOME_VARIABLE}", config);
        Assert.Contains("${HOME_TOKEN}", config);
        Assert.Equal(["WD_DOCS_API_TOKEN", "WD_DOCS_AUTHORIZATION", "WD_FAKE_APIKEY"], export.RequiredVariables);
        JsonObject exported = (JsonObject)JsonNode.Parse(config)!;
        Assert.Equal("${WD_FAKE_APIKEY}", exported["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal("${WD_DOCS_AUTHORIZATION}", exported["Mcp"]![0]!["Headers"]!["Authorization"]!.GetValue<string>());
        Assert.Equal(string.Empty, exported["Mcp"]![0]!["EnvironmentVariables"]!["EMPTY_ONE"]!.GetValue<string>());

        // The list matches the secrets exactly: one variable per secret that was there.
        Assert.Equal(3, export.RequiredVariables!.Count);
        Assert.Equal(contents.Manifest.Id, ws.Id);

        // The same package imported elsewhere has no secrets and does not claim to.
        await using TestWorkspace other = new();
        PackageSummary imported = other.Packages.Import(new MemoryStream(export.Content), "stripped");
        Assert.False(imported.HasSecrets);

        // «Empty» instead of variables.
        ExportedPackage emptied = ws.Packages.Export(ws.Id, SecretsExportMode.Strip, StripStyle.Empty);
        JsonObject emptyConfig = (JsonObject)JsonNode.Parse(PackageArchive.Read(emptied.Content, ws.Reader).TryGetText(PackageFormat.ConfigEntry)!)!;
        Assert.Equal(string.Empty, emptyConfig["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
        Assert.Empty(emptied.RequiredVariables!);
        Assert.Equal(3, emptied.Blanked!.Count);
        Assert.Contains("Proveedor 'Fake'", emptied.Blanked);

        // Keeping the secrets is the saved zip, byte for byte.
        Assert.Equal(saved, ws.Packages.Export(ws.Id, SecretsExportMode.Keep).Content);
    }

    [Fact]
    public void Colliding_variable_names_get_a_suffix()
    {
        JsonObject config = Environment("a-key");
        config["Providers"]!["Fa-ke"] = new JsonObject { ["BaseUrl"] = "http://x", ["ApiKey"] = "second" };
        config["Providers"]!["Fa_ke"] = new JsonObject { ["BaseUrl"] = "http://y", ["ApiKey"] = "third" };

        StripResult result = PackageSecrets.StripConfig(config);

        Assert.Equal(["WD_FAKE_APIKEY", "WD_FA_KE_APIKEY", "WD_FA_KE_APIKEY_2"], result.RequiredVariables);
        Assert.Equal(3, result.Replaced);
        Assert.Equal("${SOME_VARIABLE}", config["Providers"]!["Env"]!["ApiKey"]!.GetValue<string>());
    }

    // ── Case 18: no LLM, no password ─────────────────────────────────────────

    [Fact]
    public async Task A_workflow_without_llm_steps_runs_and_validates_without_the_password_even_with_encrypted_keys()
    {
        await using TestWorkspace ws = new(keys: TestKeys.NewUnlocked(Password));
        ws.Environment.Save(Environment(Secret));
        ws.Save();
        ws.Keys.Lock();
        Assert.False(ws.Keys.IsUnlocked);

        ValidationResult validation = await ws.Validator.ValidateAsync(ws.Main, ScriptDocument());
        Assert.True(validation.Ok, string.Join(" | ", validation.Errors.Select(e => e.Message)));

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = ScriptDocument(), Input = JsonNode.Parse("""{ "name": "Ana" }""") });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(RunStatuses.Completed, info.Status);
        Assert.Equal("Ana", info.Result!["echoed"]!.GetValue<string>());
        Assert.Equal(0, ws.Llm.Calls);

        // And the same package refuses a workflow with an LLM step.
        await Assert.ThrowsAsync<SecretsLockedException>(() => ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = GreetDocument() }));
    }

    // ── Unlock, lock and status ──────────────────────────────────────────────

    [Fact]
    public async Task Unlock_is_checked_against_the_verifiers_the_workspace_knows_and_the_first_time_accepts_any_password()
    {
        await using TestWorkspace ws = new();

        SecretsStatus first = ws.Secrets.Status();
        Assert.False(first.Unlocked);
        Assert.Null(first.Source);
        Assert.True(first.FirstTime);
        Assert.False(first.HasEncryptedSecrets);

        ws.Secrets.Unlock(Password);
        Assert.True(ws.Keys.IsUnlocked);
        Assert.Equal(MasterKeyProvider.FromSession, ws.Secrets.Status().Source);
        ws.Environment.Save(Environment(Secret));
        ws.Save();

        ws.Secrets.Lock();
        SecretsStatus locked = ws.Secrets.Status();
        Assert.False(locked.Unlocked);
        Assert.True(locked.HasEncryptedSecrets);
        Assert.False(locked.FirstTime);

        WrongMasterKeyException ex = Assert.Throws<WrongMasterKeyException>(() => ws.Secrets.Unlock("nope"));
        Assert.False(ws.Keys.IsUnlocked);
        Assert.DoesNotContain("nope", ex.ToString());

        ws.Secrets.Unlock(Password);
        Assert.True(ws.Keys.IsUnlocked);
        Assert.Equal(Secret, ws.Environment.ReadForEngine()!["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());

        // A wrong attempt while unlocked changes nothing.
        Assert.Throws<WrongMasterKeyException>(() => ws.Secrets.Unlock("nope"));
        Assert.True(ws.Keys.IsUnlocked);
        Assert.Equal(Secret, ws.Environment.ReadForEngine()!["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());

        // Verifiers are known from the saved packages, also after a restart (the index is rebuilt).
        using PackageStore restarted = ws.NewStore();
        Assert.Single(restarted.KnownVerifiers());
    }

    [Fact]
    public void The_password_comes_from_the_configuration_the_environment_or_the_session_and_lock_forgets_all_of_them()
    {
        MasterKeyProvider none = new(null, _ => null, 1000);
        Assert.False(none.IsUnlocked);
        Assert.Null(none.Source);

        MasterKeyProvider configured = new("from-config", name => name == MasterKeyProvider.EnvironmentVariable ? "from-env" : null, 1000);
        Assert.Equal(MasterKeyProvider.FromConfiguration, configured.Source);

        MasterKeyProvider environment = new(null, name => name == MasterKeyProvider.EnvironmentVariable ? "from-env" : null, 1000);
        Assert.Equal(MasterKeyProvider.FromEnvironment, environment.Source);
        Assert.True(environment.IsUnlocked);
        Assert.DoesNotContain("from-env", environment.ToString());

        environment.Lock();
        Assert.False(environment.IsUnlocked);
        Assert.False(environment.TryDeriveKey(new byte[16], 1000, out _));

        environment.Unlock("typed");
        Assert.Equal(MasterKeyProvider.FromSession, environment.Source);

        // Same password, same configuration salt: the two providers derive the same key.
        MasterKeyProvider a = TestKeys.NewUnlocked(Password);
        MasterKeyProvider b = TestKeys.NewUnlocked(Password);
        byte[] salt = PasswordSecretProtector.NewSalt();
        Assert.True(a.TryDeriveKey(salt, 1000, out byte[] keyA));
        Assert.True(b.TryDeriveKey(salt, 1000, out byte[] keyB));
        Assert.Equal(keyA, keyB);
        Assert.True(a.TryDeriveKey(salt, 2000, out byte[] other));
        Assert.NotEqual(keyA, other);
    }

    // ── Rekey ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Rekey_migrates_v1_values_and_changes_the_password_of_a_saved_package()
    {
        await using TestWorkspace ws = new(respond: _ => "hello Ana");
        string v1 = ApiKeySecrets.Encrypt(ws.Protector, Secret);
        File.WriteAllText(ws.Store.ConfigPath, Environment(v1).ToJsonString());
        ws.Save();
        string id = ws.Id;
        ws.Packages.Close(ws.Main);

        // v1 to v2 (--from-v1): the same package id, the values readable with the new password.
        RekeyReport migrated = ws.Packages.Rekey(id, new RekeyRequest { NewPassword = Password, Iterations = TestKeys.Iterations });
        Assert.True(migrated.Changed);
        Assert.Equal(1, migrated.Rekeyed);
        Assert.Empty(migrated.Failed);
        JsonObject config = (JsonObject)JsonNode.Parse(ws.Packages.ReadSaved(id).TryGetText(PackageFormat.ConfigEntry)!)!;
        Assert.StartsWith(ApiKeySecrets.PrefixV2, config["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
        Assert.StartsWith(ApiKeySecrets.PrefixV2, ConfigSecrets.GetVerifier(config)!);

        ws.Keys.Unlock(Password);
        PackageSession reopened = ws.Packages.Open(id).Session!;
        Assert.Equal(Secret, reopened.Config.ReadForEngine()!["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
        ws.Packages.Close(reopened, discard: true);

        // Change of password: old to new. The old one no longer opens it.
        RekeyReport changed = ws.Packages.Rekey(id, new RekeyRequest { OldPassword = Password, NewPassword = "the new password", Iterations = TestKeys.Iterations });
        Assert.True(changed.Changed);
        ws.Keys.Lock();
        ws.Keys.Unlock("the new password");
        PackageSession withNew = ws.Packages.Open(id).Session!;
        Assert.Equal(Secret, withNew.Config.ReadForEngine()!["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
        ws.Packages.Close(withNew, discard: true);
        ws.Keys.Lock();
        ws.Keys.Unlock(Password);
        PackageSession withOld = ws.Packages.Open(id).Session!;
        Assert.Throws<WrongMasterKeyException>(() => withOld.Config.ReadForEngine());
        ws.Packages.Close(withOld, discard: true);

        // A wrong old password changes nothing.
        byte[] bytes = ws.Packages.Export(id).Content;
        Assert.Throws<WrongMasterKeyException>(() => ws.Packages.Rekey(id, new RekeyRequest { OldPassword = "not it", NewPassword = "x", Iterations = TestKeys.Iterations }));
        Assert.Equal(bytes, ws.Packages.Export(id).Content);
    }

    [Fact]
    public async Task Rekey_of_a_loose_zip_reports_the_values_it_cannot_read_and_leaves_them_as_they_are()
    {
        await using TestWorkspace ws = new();
        string foreign = ApiKeySecrets.Encrypt(TestProtectors.OtherUser, "other-users-key");
        JsonObject env = Environment(ApiKeySecrets.Encrypt(ws.Protector, Secret));
        env["Providers"]!["Env"]!["ApiKey"] = foreign;
        File.WriteAllText(ws.Store.ConfigPath, env.ToJsonString());
        ws.Save();
        string zipPath = Path.Combine(ws.Root, "loose.zip");
        File.WriteAllBytes(zipPath, ws.Packages.Export(ws.Id).Content);

        RekeyReport report = PackageSecrets.RekeyFile(zipPath, new RekeyRequest { NewPassword = Password, Iterations = TestKeys.Iterations }, ws.Protector, ws.Reader);

        Assert.True(report.Changed);
        Assert.Equal(1, report.Rekeyed);
        Assert.Equal(["Proveedor 'Env'"], report.Failed);
        JsonObject config = (JsonObject)JsonNode.Parse(PackageArchive.Read(zipPath, ws.Reader).TryGetText(PackageFormat.ConfigEntry)!)!;
        Assert.StartsWith(ApiKeySecrets.PrefixV2, config["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal(foreign, config["Providers"]!["Env"]!["ApiKey"]!.GetValue<string>());
    }

    // ── Migration of the flat workspace (§11.3) ──────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_workspace_migration_recrypts_v1_keys_when_a_password_is_unlocked_and_reports_them_pending_when_not(bool unlocked)
    {
        await using TestWorkspace ws = new(keys: unlocked ? TestKeys.NewUnlocked(Password) : null);
        File.WriteAllText(Path.Combine(ws.Root, "environment.json"), Environment(ApiKeySecrets.Encrypt(ws.Protector, Secret)).ToJsonString());
        Directory.CreateDirectory(Path.Combine(ws.Root, "workflows"));
        File.WriteAllText(Path.Combine(ws.Root, "workflows", "legacyflow.yaml"), "name: legacyflow\nsteps:\n  - id: s\n    type: ScriptStep\n    script: return input;\n");

        MigrationReport report = ws.Migration.Run();

        Assert.Empty(report.Errors);
        Assert.Equal(!unlocked, report.EncryptedKeysPending);
        PackageSummary package = Assert.Single(ws.Packages.List(), p => p.Name == "legacyflow");
        string packageConfig = ws.Packages.ReadSaved(package.Id!).TryGetText(PackageFormat.ConfigEntry)!;
        string libraryConfig = PackageArchive.Read(Path.Combine(ws.Root, "library", "configs", "default.zip"), ws.Reader).TryGetText(PackageFormat.ConfigEntry)!;
        foreach (string config in new[] { packageConfig, libraryConfig })
        {
            Assert.Equal(unlocked, config.Contains(ApiKeySecrets.PrefixV2));
            Assert.Equal(!unlocked, config.Contains(ApiKeySecrets.Prefix));
            Assert.DoesNotContain(Secret, config);
        }

        if (unlocked)
        {
            PackageSession session = ws.Packages.Open(package.Id!).Session!;
            Assert.Equal(Secret, session.Config.ReadForEngine()!["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
        }
    }

    // ── Secrets of the package listing and the sample provider ───────────────

    [Fact]
    public async Task The_package_listing_flags_packages_with_secrets_of_either_version()
    {
        await using TestWorkspace ws = new(keys: TestKeys.NewUnlocked(Password));
        Assert.False(ws.Packages.Get(ws.Id).HasSecrets);
        ws.Environment.Save(Environment(Secret));
        ws.Save();
        Assert.True(ws.Packages.Get(ws.Id).HasSecrets);
        Assert.True(ws.Packages.HasEncryptedSecrets());
    }
}
