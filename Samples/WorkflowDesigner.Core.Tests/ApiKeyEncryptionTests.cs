using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// API keys of <c>environment.json</c>: encrypted at rest, masked on read, decrypted only in memory for the engine,
/// and never present in events, errors or logs.
/// </summary>
public sealed class ApiKeyEncryptionTests
{
    private const string Secret = "sk-test-0123456789-SECRET";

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

    private static string StoredKey(TestWorkspace ws, string provider = "Fake")
        => JsonNode.Parse(File.ReadAllText(ws.Store.ConfigPath))!["Providers"]![provider]!["ApiKey"]!.GetValue<string>();

    private static void SetStoredKey(TestWorkspace ws, string value, string provider = "Fake")
    {
        JsonNode file = JsonNode.Parse(File.ReadAllText(ws.Store.ConfigPath))!;
        file["Providers"]![provider]!["ApiKey"] = value;
        File.WriteAllText(ws.Store.ConfigPath, file.ToJsonString());
    }

    private static WorkflowDocument GreetDocument() => new()
    {
        Name = "greeting",
        Steps =
        [
            new StepNode
            {
                Id = "greet",
                Type = "LlmStep",
                Properties = new JsonObject { ["userPrompt"] = "Say hi to {{input.name}}", ["useConversationHistory"] = false }
            }
        ]
    };

    [Fact]
    public void A_new_key_is_stored_encrypted_read_masked_and_decrypted_for_the_engine()
    {
        using TestWorkspaceSync ws = new();
        ws.Value.Environment.Save(Environment(Secret));

        string file = File.ReadAllText(ws.Value.Store.ConfigPath);
        Assert.DoesNotContain(Secret, file);
        Assert.StartsWith(ApiKeySecrets.Prefix, StoredKey(ws.Value));
        Assert.Contains("${SOME_VARIABLE}", file);

        JsonObject read = ws.Value.Environment.Read();
        Assert.Equal(ConfigStore.Mask, read["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal("${SOME_VARIABLE}", read["Providers"]!["Env"]!["ApiKey"]!.GetValue<string>());
        Assert.DoesNotContain(ApiKeySecrets.Prefix, read.ToJsonString());
        Assert.DoesNotContain(Secret, read.ToJsonString());

        JsonObject engine = ws.Value.Environment.ReadForEngine()!;
        Assert.Equal(Secret, engine["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal("${SOME_VARIABLE}", engine["Providers"]!["Env"]!["ApiKey"]!.GetValue<string>());
    }

    [Fact]
    public void Each_encryption_uses_fresh_randomness()
    {
        string a = ApiKeySecrets.Encrypt(TestProtectors.Default, Secret);
        string b = ApiKeySecrets.Encrypt(TestProtectors.Default, Secret);

        Assert.NotEqual(a, b);
        Assert.Equal(Secret, ApiKeySecrets.Decrypt(TestProtectors.Default, "p", a));
        Assert.Equal(Secret, ApiKeySecrets.Decrypt(TestProtectors.Default, "p", b));
    }

    [Fact]
    public void The_mask_keeps_the_encrypted_value_untouched()
    {
        using TestWorkspaceSync ws = new();
        ws.Value.Environment.Save(Environment(Secret));
        string before = StoredKey(ws.Value);

        JsonObject edited = ws.Value.Environment.Read();
        edited["Profiles"]!["default"]!["Model"] = "other-model";
        ws.Value.Environment.Save(edited);

        Assert.Equal(before, StoredKey(ws.Value));
        Assert.Contains("other-model", File.ReadAllText(ws.Value.Store.ConfigPath));
        Assert.Equal(Secret, ws.Value.Environment.ReadForEngine()!["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
    }

    [Fact]
    public void A_variable_replaces_a_stored_key_and_a_new_key_replaces_a_variable()
    {
        using TestWorkspaceSync ws = new();
        ws.Value.Environment.Save(Environment(Secret));
        ws.Value.Environment.Save(Environment("${FAKE_KEY}"));
        Assert.Equal("${FAKE_KEY}", StoredKey(ws.Value));

        ws.Value.Environment.Save(Environment("sk-another-key"));
        Assert.StartsWith(ApiKeySecrets.Prefix, StoredKey(ws.Value));
        Assert.Equal("sk-another-key", ws.Value.Environment.ReadForEngine()!["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
    }

    [Fact]
    public void A_key_written_in_clear_by_hand_is_used_masked_and_encrypted_on_the_next_save()
    {
        using TestWorkspaceSync ws = new();
        File.WriteAllText(ws.Value.Store.ConfigPath, Environment(Secret).ToJsonString());

        Assert.Equal(Secret, ws.Value.Environment.ReadForEngine()!["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
        JsonObject read = ws.Value.Environment.Read();
        Assert.DoesNotContain(Secret, read.ToJsonString());

        ws.Value.Environment.Save(read);

        Assert.DoesNotContain(Secret, File.ReadAllText(ws.Value.Store.ConfigPath));
        Assert.StartsWith(ApiKeySecrets.Prefix, StoredKey(ws.Value));
        Assert.Equal(Secret, ws.Value.Environment.ReadForEngine()!["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
    }

    [Fact]
    public void A_renamed_provider_with_the_mask_is_rejected_with_a_clear_message()
    {
        using TestWorkspaceSync ws = new();
        ws.Value.Environment.Save(Environment(Secret));
        string before = File.ReadAllText(ws.Value.Store.ConfigPath);

        JsonObject renamed = Environment(ConfigStore.Mask, provider: "Renamed");
        EnvironmentValidationException ex = Assert.Throws<EnvironmentValidationException>(() => ws.Value.Environment.Save(renamed));

        Assert.Contains(ex.Errors, e => e.Contains("'Renamed'") && e.Contains("renamed") && e.Contains("enter its key again"));
        Assert.Equal(before, File.ReadAllText(ws.Value.Store.ConfigPath));
        Assert.DoesNotContain(Secret, ex.Message);
    }

    [Fact]
    public void An_encrypted_value_sent_back_is_kept_when_it_decrypts_and_rejected_when_it_does_not()
    {
        using TestWorkspaceSync ws = new();
        string encrypted = ApiKeySecrets.Encrypt(TestProtectors.Default, Secret);
        ws.Value.Environment.Save(Environment(encrypted));
        Assert.Equal(encrypted, StoredKey(ws.Value));

        string foreign = ApiKeySecrets.Encrypt(TestProtectors.OtherUser, Secret);
        EnvironmentValidationException ex = Assert.Throws<EnvironmentValidationException>(() => ws.Value.Environment.Save(Environment(foreign)));
        Assert.Contains(ex.Errors, e => e.Contains("Cannot decrypt the API key of provider 'Fake'"));
        Assert.DoesNotContain(foreign, ex.Message);
        Assert.Equal(encrypted, StoredKey(ws.Value));
    }

    [Fact]
    public async Task A_tampered_value_fails_with_a_clear_error_that_does_not_quote_it()
    {
        await using TestWorkspace ws = new();
        ws.Environment.Save(Environment(Secret));
        string stored = StoredKey(ws);
        byte[] payload = Convert.FromBase64String(stored[ApiKeySecrets.Prefix.Length..]);
        payload[^1] ^= 0x5A;
        string tampered = ApiKeySecrets.Prefix + Convert.ToBase64String(payload);
        SetStoredKey(ws, tampered);

        ApiKeyDecryptionException ex = Assert.Throws<ApiKeyDecryptionException>(() => ws.Environment.ReadForEngine());
        AssertClean(ex.Message, tampered);
        Assert.Contains("'Fake'", ex.Message);

        // Validation reports it as an error; a run refuses to start (422 in the web API).
        ValidationResult validation = await ws.Validator.ValidateAsync(ws.Main, GreetDocument());
        Assert.False(validation.Ok);
        WorkflowError error = Assert.Single(validation.Errors);
        Assert.Contains("Cannot decrypt", error.Message);
        AssertClean(error.Message, tampered);

        WorkflowValidationException run = await Assert.ThrowsAsync<WorkflowValidationException>(() => ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = GreetDocument() }));
        Assert.Contains("Cannot decrypt", run.Message);
        AssertClean(run.Message, tampered);
        Assert.Equal(0, ws.Llm.Calls);

        // Garbage after the prefix is the same clear error.
        SetStoredKey(ws, ApiKeySecrets.Prefix + "%%not-base64%%");
        AssertClean(Assert.Throws<ApiKeyDecryptionException>(() => ws.Environment.ReadForEngine()).Message, "%%not-base64%%");
    }

    [Fact]
    public void A_value_encrypted_by_another_user_fails_with_a_clear_error()
    {
        using TestWorkspaceSync ws = new();
        ws.Value.Environment.Save(Environment(Secret));
        string stored = StoredKey(ws.Value);

        ConfigStore otherUser = new(ws.Value.Store, TestProtectors.OtherUser);
        ApiKeyDecryptionException ex = Assert.Throws<ApiKeyDecryptionException>(() => otherUser.ReadForEngine());

        Assert.Contains("another user or on another machine", ex.Message);
        Assert.Contains("Enter the key again", ex.Message);
        AssertClean(ex.Message, stored);
        AssertClean(ex.ToString(), stored);

        // Reading for the client still works (masked), so the user can re-enter the key.
        Assert.Equal(ConfigStore.Mask, otherUser.Read()["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_run_hands_the_decrypted_key_to_the_provider_and_nothing_else_sees_it()
    {
        CapturingLoggerProvider logs = new();
        await using TestWorkspace ws = new(respond: _ => "hello Ana", configure: options =>
        {
            Action<IServiceCollection>? previous = options.ConfigureEngineServices;
            options.ConfigureEngineServices = services =>
            {
                previous?.Invoke(services);
                services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
            };
        });
        ws.Environment.Save(Environment(Secret));
        string stored = StoredKey(ws);

        ValidationResult validation = await ws.Validator.ValidateAsync(ws.Main, GreetDocument());
        Assert.True(validation.Ok, string.Join(" | ", validation.Errors.Select(e => e.Message)));

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = GreetDocument(), Input = JsonNode.Parse("""{ "name": "Ana" }""") });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(info.Status == RunStatuses.Completed, info.Error);
        Assert.Equal(Secret, Assert.Single(ws.Llm.ApiKeys));

        string events = WorkflowJson.Serialize(ws.Runs.GetEvents(runId)!.Snapshot());
        AssertClean(events, stored);
        AssertClean(WorkflowJson.Serialize(info), stored);
        AssertClean(logs.Text, stored);
        AssertClean(File.ReadAllText(ws.Store.ConfigPath), Secret);
    }

    [Fact]
    public async Task A_failing_provider_does_not_leak_the_key_in_errors_events_or_logs()
    {
        CapturingLoggerProvider logs = new();
        await using TestWorkspace ws = new(respond: _ => throw new HttpRequestException("401 Unauthorized"), configure: options =>
        {
            Action<IServiceCollection>? previous = options.ConfigureEngineServices;
            options.ConfigureEngineServices = services =>
            {
                previous?.Invoke(services);
                services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
            };
        });
        ws.Environment.Save(Environment(Secret));
        string stored = StoredKey(ws);

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = GreetDocument(), Input = JsonNode.Parse("""{ "name": "Ana" }""") });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(RunStatuses.Failed, info.Status);
        Assert.Contains(Secret, ws.Llm.ApiKeys);
        AssertClean(WorkflowJson.Serialize(ws.Runs.GetEvents(runId)!.Snapshot()), stored);
        AssertClean(WorkflowJson.Serialize(info), stored);
        AssertClean(logs.Text, stored);
    }

    [Fact]
    public void The_windows_protector_round_trips_and_detects_tampering()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        DpapiSecretProtector dpapi = new();
        string a = ApiKeySecrets.Encrypt(dpapi, Secret);
        string b = ApiKeySecrets.Encrypt(dpapi, Secret);
        Assert.NotEqual(a, b);
        Assert.Equal(Secret, ApiKeySecrets.Decrypt(dpapi, "p", a));

        byte[] payload = Convert.FromBase64String(a[ApiKeySecrets.Prefix.Length..]);
        payload[^1] ^= 0x5A;
        string tampered = ApiKeySecrets.Prefix + Convert.ToBase64String(payload);
        AssertClean(Assert.Throws<ApiKeyDecryptionException>(() => ApiKeySecrets.Decrypt(dpapi, "p", tampered)).Message, tampered);

        // DPAPI output is not readable by the AES protector (another "machine").
        Assert.Throws<ApiKeyDecryptionException>(() => ApiKeySecrets.Decrypt(TestProtectors.Default, "p", a));
        Assert.IsType<DpapiSecretProtector>(SecretProtectors.ForCurrentUser());
    }

    [Fact]
    public async Task The_windows_protector_works_through_the_store()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        await using TestWorkspace ws = new(protector: new DpapiSecretProtector());
        ws.Environment.Save(Environment(Secret));

        Assert.DoesNotContain(Secret, File.ReadAllText(ws.Store.ConfigPath));
        Assert.Equal(Secret, ws.Environment.ReadForEngine()!["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
    }

    [Fact]
    public void The_key_file_protector_creates_a_256_bit_key_once_and_reuses_it()
    {
        string folder = Path.Combine(Path.GetTempPath(), "wfd-key-tests", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(folder, "nested", "secret.key");
        try
        {
            string encrypted = ApiKeySecrets.Encrypt(AesGcmSecretProtector.FromKeyFile(path), Secret);
            Assert.Equal(32, new FileInfo(path).Length);
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            }

            Assert.Equal(Secret, ApiKeySecrets.Decrypt(AesGcmSecretProtector.FromKeyFile(path), "p", encrypted));

            File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(32));
            Assert.Throws<ApiKeyDecryptionException>(() => ApiKeySecrets.Decrypt(AesGcmSecretProtector.FromKeyFile(path), "p", encrypted));

            File.WriteAllBytes(path, [1, 2, 3]);
            Assert.Throws<ApiKeyDecryptionException>(() => ApiKeySecrets.Decrypt(AesGcmSecretProtector.FromKeyFile(path), "p", encrypted));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Encrypt_literal_keys_leaves_variables_and_encrypted_values()
    {
        string encrypted = ApiKeySecrets.Encrypt(TestProtectors.Default, "already");
        JsonObject env = Environment(Secret);
        env["Providers"]!["Enc"] = new JsonObject { ["BaseUrl"] = "http://x", ["ApiKey"] = encrypted };

        Assert.Equal(1, ConfigStore.EncryptLiteralKeys(env, TestProtectors.Default));
        Assert.DoesNotContain(Secret, env.ToJsonString());
        Assert.Equal(encrypted, env["Providers"]!["Enc"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal("${SOME_VARIABLE}", env["Providers"]!["Env"]!["ApiKey"]!.GetValue<string>());
    }

    /// <summary>Neither the key nor its encrypted form (nor a fragment of the ciphertext) appears in <paramref name="text"/>.</summary>
    private static void AssertClean(string text, string encryptedOrValue)
    {
        Assert.DoesNotContain(Secret, text);
        Assert.DoesNotContain(encryptedOrValue, text);
        string body = encryptedOrValue.StartsWith(ApiKeySecrets.Prefix, StringComparison.Ordinal) ? encryptedOrValue[ApiKeySecrets.Prefix.Length..] : encryptedOrValue;
        if (body.Length >= 16)
        {
            Assert.DoesNotContain(body[..16], text);
        }
    }
}

/// <summary><see cref="TestWorkspace"/> for synchronous tests.</summary>
internal sealed class TestWorkspaceSync : IDisposable
{
    public TestWorkspace Value { get; } = new();

    public void Dispose() => Value.DisposeAsync().AsTask().GetAwaiter().GetResult();
}

/// <summary>Every log line written through it, with exceptions, as text.</summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _lines = new();

    public string Text => string.Join(System.Environment.NewLine, _lines);

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _lines);

    public void Dispose()
    {
    }

    private sealed class Logger(string category, ConcurrentQueue<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            lines.Enqueue($"scope {category}: {state}");
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            StringBuilder line = new($"{logLevel} {category}: {formatter(state, exception)}");
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
            {
                foreach ((string key, object? value) in values)
                {
                    line.Append($" [{key}={value}]");
                }
            }

            if (exception != null)
            {
                line.Append(' ').Append(exception);
            }

            lines.Enqueue(line.ToString());
        }
    }
}
