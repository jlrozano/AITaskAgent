using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Cli.Tests;

/// <summary>
/// Packages with API keys: in clear (a loose YAML with <c>--config</c>) or <c>enc:v1:</c> of this user, never printed, never
/// left in clear in a temporary folder, and a clear error for a key that cannot be decrypted.
/// </summary>
public sealed class ApiKeyTests : IDisposable
{
    private const string Secret = "sk-cli-apikey-0123456789-SECRET";
    private readonly CliSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    private const string LlmWorkflow = """
        name: greet
        steps:
          - id: greet
            type: LlmStep
            userPrompt: hello
            useConversationHistory: false
        """;

    private static string ConfigJson(string apiKey, string baseUrl) => CliSandbox.ProviderConfig(apiKey, baseUrl);

    private Task<CliResult> Cli(params string[] args) => CliSandbox.InvokeAsync([.. args, "--data", _sandbox.Data]);

    [Fact]
    public async Task The_temporary_copy_of_the_config_file_holds_the_key_encrypted_and_is_deleted()
    {
        var config = _sandbox.Write("config.json", ConfigJson(Secret, "http://127.0.0.1:9"));
        var yaml = _sandbox.Write("double.yaml", Yaml.Double);

        string root;
        using (var loose = LooseYamlPackage.Create(yaml, config, null, null))
        {
            root = loose.Directory;
            var copy = await File.ReadAllTextAsync(Path.Combine(root, "config.json"));
            Assert.DoesNotContain(Secret, copy);
            var stored = JsonNode.Parse(copy)!["Providers"]!["p"]!["ApiKey"]!.GetValue<string>();
            Assert.StartsWith(ApiKeySecrets.Prefix, stored);
            Assert.Equal(Secret, ApiKeySecrets.Decrypt(SecretProtectors.ForCurrentUser(), "p", stored));
        }

        Assert.False(Directory.Exists(root));
        Assert.Contains(Secret, await File.ReadAllTextAsync(config));
    }

    [Fact]
    public async Task A_config_file_that_is_not_json_is_a_usage_error_that_does_not_quote_it()
    {
        var config = _sandbox.Write("config.json", "{ \"Providers\": { \"p\": { \"ApiKey\": " + Secret + " } } }");
        var result = await Cli("run", _sandbox.Write("double.yaml", Yaml.Double), "--config", config);

        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Contains("is not valid JSON", result.Err);
        Assert.DoesNotContain(Secret, result.Out + result.Err);
        Assert.DoesNotContain(Secret[..6], result.Out + result.Err);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task The_provider_receives_the_original_key_never_its_encrypted_form(bool encrypted, bool useWorkspace)
    {
        await using var provider = new LoopbackProvider();
        var key = encrypted ? ApiKeySecrets.Encrypt(SecretProtectors.ForCurrentUser(), Secret) : Secret;
        var config = ConfigJson(key, provider.BaseUrl);
        string[] args;
        if (useWorkspace)
        {
            // run <name> --workspace: the package of the workspace, read in place.
            _sandbox.Zip("ws/workflows/greet.zip", LlmWorkflow, config);
            args = ["run", "greet", "--workspace", _sandbox.PathOf("ws"), "--timeout", "60"];
        }
        else
        {
            // A literal key only fits a loose YAML (--config encrypts it in the temporary copy); an encrypted one, a zip.
            args = encrypted
                ? ["run", _sandbox.Zip("greet.zip", LlmWorkflow, config), "--timeout", "60"]
                : ["run", _sandbox.Write("greet.yaml", LlmWorkflow), "--config", _sandbox.Write("config.json", config), "--timeout", "60"];
        }

        var result = await Cli(args);

        // The loopback provider answers 401: the run fails after the provider was called with the key.
        Assert.True(result.ExitCode is ExitCodes.RunFailed, $"exit {result.ExitCode}: {result.Err}");
        Assert.NotEmpty(provider.Authorizations);
        Assert.All(provider.Authorizations, a => Assert.Equal("Bearer " + Secret, a));
        Assert.DoesNotContain(Secret, result.Out + result.Err);
        if (encrypted)
        {
            Assert.DoesNotContain(key[ApiKeySecrets.Prefix.Length..][..16], result.Out + result.Err);
        }
    }

    [Fact]
    public async Task Validate_a_package_decrypts_the_keys_of_its_configuration()
    {
        var foreign = ApiKeySecrets.Encrypt(new AesGcmSecretProtector(RandomNumberGenerator.GetBytes(32)), Secret);
        var bad = await CliSandbox.InvokeAsync(["validate", _sandbox.Zip("foreign.zip", LlmWorkflow, ConfigJson(foreign, "http://127.0.0.1:9"))]);
        Assert.Equal(ExitCodes.ValidationFailed, bad.ExitCode);
        Assert.Contains("Cannot decrypt the API key of provider 'p'", bad.Err);
        Assert.DoesNotContain(foreign[ApiKeySecrets.Prefix.Length..][..16], bad.Out + bad.Err);

        var mine = ApiKeySecrets.Encrypt(SecretProtectors.ForCurrentUser(), Secret);
        var ok = await CliSandbox.InvokeAsync(["validate", _sandbox.Zip("mine.zip", LlmWorkflow, ConfigJson(mine, "http://127.0.0.1:9"))]);
        Assert.True(ok.ExitCode == ExitCodes.Success, ok.Err);
        Assert.DoesNotContain(Secret, ok.Out + ok.Err + bad.Out + bad.Err);
    }

    [Fact]
    public async Task A_key_encrypted_elsewhere_fails_an_llm_workflow_with_a_clear_message()
    {
        var foreign = ApiKeySecrets.Encrypt(new AesGcmSecretProtector(RandomNumberGenerator.GetBytes(32)), Secret);
        var config = ConfigJson(foreign, "http://127.0.0.1:9");

        var llm = await Cli("run", _sandbox.Zip("greet.zip", LlmWorkflow, config));
        Assert.Equal(ExitCodes.ValidationFailed, llm.ExitCode);
        Assert.Contains("Cannot decrypt the API key of provider 'p'", llm.Err);
        Assert.DoesNotContain(foreign[ApiKeySecrets.Prefix.Length..][..16], llm.Out + llm.Err);

        // A workflow without LLM steps never reads the key.
        var script = await Cli("run", _sandbox.Zip("double.zip", Yaml.Double, config), "--input-json", """{ "n": 2 }""", "--events", "none");
        Assert.True(script.ExitCode == ExitCodes.Success, script.Err);
    }

    [Fact]
    public async Task The_master_key_options_are_parsed_and_never_printed_by_a_workflow_that_needs_no_key()
    {
        const string password = "correct horse battery staple";
        var zip = _sandbox.Zip("double.zip", Yaml.Double);
        var keyFile = _sandbox.Write("key.txt", password + "\nsecond line");

        var withFile = await Cli("run", zip, "--key-file", keyFile, "--input-json", """{ "n": 1 }""", "--events", "none");
        var withKey = await Cli("run", zip, "--key", password, "--input-json", """{ "n": 1 }""", "--events", "none");

        Assert.Equal(ExitCodes.Success, withFile.ExitCode);
        Assert.Equal(ExitCodes.Success, withKey.ExitCode);
        Assert.DoesNotContain(password, withFile.Out + withFile.Err + withKey.Out + withKey.Err);
        Assert.Equal(string.Empty, withFile.Err);
        // --key stays in the shell history: it warns, without echoing it.
        Assert.Contains("--key leaves the password", withKey.Err);

        var empty = _sandbox.Write("empty-key.txt", string.Empty);
        Assert.Equal(ExitCodes.Usage, (await Cli("run", zip, "--key-file", empty)).ExitCode);
    }
}

/// <summary>
/// A stand-in provider on a loopback port: it records the <c>Authorization</c> header of each request and answers
/// 401. No LLM, nothing leaves the machine.
/// </summary>
internal sealed class LoopbackProvider : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public LoopbackProvider()
    {
        _listener.Start();
        BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v1";
        _loop = Task.Run(AcceptAsync);
    }

    public string BaseUrl { get; }

    public ConcurrentQueue<string> Authorizations { get; } = new();

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }

            using (client)
            {
                var stream = client.GetStream();
                var buffer = new byte[64 * 1024];
                var text = new StringBuilder();
                while (!text.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var read = await stream.ReadAsync(buffer, _stop.Token);
                    if (read == 0)
                    {
                        break;
                    }

                    text.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                foreach (var line in text.ToString().Split("\r\n"))
                {
                    if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                    {
                        Authorizations.Enqueue(line["Authorization:".Length..].Trim());
                    }
                }

                const string body = "{\"error\":{\"message\":\"invalid key\",\"type\":\"invalid_request_error\"}}";
                var response = $"HTTP/1.1 401 Unauthorized\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response), _stop.Token);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _loop;
        }
        catch (Exception)
        {
            // Stopping.
        }

        _stop.Dispose();
    }
}
