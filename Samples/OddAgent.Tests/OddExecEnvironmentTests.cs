using Newtonsoft.Json.Linq;
using YamlDotNet.Serialization;

namespace OddAgent.Tests;

/// <summary>
/// The <c>ExecStep</c>s of <c>workflow.yaml</c> (red/green of both lanes, regression, git add/commit) get a minimal environment from the framework; dotnet and
/// git need more (profile folders), and the model's key must not travel. The host fills <c>context.childEnv</c> with the very same rules as <c>run_command</c>
/// (<see cref="ChildEnvironment"/>) and the steps pass it with <c>env:</c>. Cause of the F2 stop: no <c>USERPROFILE</c> made the NuGet restore fail
/// (docs/odd-agent/IMPLEMENTACION.md, «Seguridad» and «Entorno de los ExecStep»).
/// </summary>
[Collection("OddFakePath")]
public sealed class OddExecEnvironmentTests
{
    private static readonly string[] ProbeNames =
    [
        "ODD_LLM_API_KEY", "ODD_HOST_RepoRoot", "ODD_TEST_PLAIN", "MY_APP_TOKEN", "NuGetPackageSourceCredentials_feed", "NUGET_FEED_OK", "NUGET_PACKAGES",
        "HTTP_PROXY", "HTTPS_PROXY", "GITHUB_PASSWORD"
    ];

    /// <summary>Every <c>type: ExecStep</c> node of the real workflow, by id.</summary>
    internal static Dictionary<string, Dictionary<object, object>> ExecSteps()
    {
        object? root = new DeserializerBuilder().Build().Deserialize<object>(File.ReadAllText(Path.Combine(OddHarness.PackageDirectory, "workflow.yaml")));
        Dictionary<string, Dictionary<object, object>> found = [];
        void Walk(object? node)
        {
            switch (node)
            {
                case Dictionary<object, object> map:
                    if (map.TryGetValue("type", out object? type) && (string?)type == "ExecStep")
                    {
                        found[(string)map["id"]] = map;
                    }

                    foreach (object value in map.Values.ToArray())
                    {
                        Walk(value);
                    }

                    break;
                case List<object> list:
                    foreach (object item in list)
                    {
                        Walk(item);
                    }

                    break;
            }
        }

        Walk(root);
        return found;
    }

    /// <summary>A one-step pipeline with the real step (its <c>env:</c> and options) whose command is the fake tool printing its environment.</summary>
    internal static string ProbePipeline(Dictionary<object, object> step, string repoRoot)
    {
        Dictionary<object, object> probe = new(step)
        {
            ["executable"] = "dotnet",
            ["args"] = new List<object> { "__print_env__" },
            ["workingDirectory"] = repoRoot,
            ["okExitCodes"] = new List<object> { 0 }
        };
        return new SerializerBuilder().Build().Serialize(new Dictionary<string, object> { ["name"] = "probe", ["steps"] = new List<object> { probe } });
    }

    private static Dictionary<string, string> Parse(string output)
    {
        Dictionary<string, string> env = new(StringComparer.OrdinalIgnoreCase);
        foreach (string line in output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith("ENV:", StringComparison.Ordinal)))
        {
            int eq = line.IndexOf('=');
            env[line[4..eq]] = line[(eq + 1)..];
        }

        return env;
    }

    [Fact]
    public void The_workflow_has_seven_ExecSteps_and_every_one_passes_the_child_environment()
    {
        Dictionary<string, Dictionary<object, object>> steps = ExecSteps();

        Assert.Equal(["git_add", "git_commit", "green_a", "green_b", "red_a", "red_b", "regression"], steps.Keys.Order(StringComparer.Ordinal).ToArray());
        foreach ((string id, Dictionary<object, object> step) in steps)
        {
            Dictionary<object, object> env = Assert.IsType<Dictionary<object, object>>(step["env"]);
            string[] names = [.. env.Keys.Select(k => (string)k)];

            // Exactly the variables of ChildEnvironment.StepVariables, each read from its own key of the dictionary the host builds.
            Assert.True(ChildEnvironment.StepVariables.Order(StringComparer.Ordinal).SequenceEqual(names.Order(StringComparer.Ordinal)), $"{id}: env differs from ChildEnvironment.StepVariables");
            foreach (string name in names)
            {
                Assert.Equal("{{ context.childenv." + ChildEnvironment.StepKey(name) + " }}", (string)env[name]);
                Assert.True(ChildEnvironment.IsAllowed(name, "x"), $"{id}: {name} would not pass the run_command rules");
            }

            Assert.False(step.ContainsKey("inheritEnvironment"), $"{id}: must not inherit the whole environment");
        }
    }

    [Fact]
    public async Task Every_ExecStep_of_the_flow_receives_the_profile_variables_and_no_secret()
    {
        Dictionary<string, string?> before = ProbeNames.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        using OddHarness h = new(new OddScenario());
        await h.PrepareAsync();
        try
        {
            Environment.SetEnvironmentVariable("ODD_LLM_API_KEY", "sk-secret-api-key-value");
            Environment.SetEnvironmentVariable("ODD_HOST_RepoRoot", "C:\\secret-repo");
            Environment.SetEnvironmentVariable("ODD_TEST_PLAIN", "plain-value-odd");
            Environment.SetEnvironmentVariable("MY_APP_TOKEN", "token-value-123");
            Environment.SetEnvironmentVariable("NuGetPackageSourceCredentials_feed", "Username=a;Password=b");
            Environment.SetEnvironmentVariable("NUGET_FEED_OK", "feed-ok-value");
            Environment.SetEnvironmentVariable("GITHUB_PASSWORD", "gh-pass-value");
            Environment.SetEnvironmentVariable("HTTP_PROXY", "http://user:proxy-pass@proxy.local:8080");
            Environment.SetEnvironmentVariable("HTTPS_PROXY", "http://proxy.local:8080");
            string packages = Path.Combine(h.Root, "pkgs");
            Environment.SetEnvironmentVariable("NUGET_PACKAGES", packages);

            // The dictionary is built every turn (PrepareContext), here after the secrets are in the process.
            h.Runtime.PrepareContext(h.Context);
            Dictionary<string, string> expected = ChildEnvironment.ForSteps().Properties().ToDictionary(p => p.Name, p => (string)p.Value!);

            foreach ((string id, Dictionary<object, object> step) in ExecSteps())
            {
                var result = await h.Runtime.CreatePipeline(ProbePipeline(step, h.RepoRoot)).ExecuteAsync(new JObject(), h.Context);
                Assert.False(result.HasError, $"{id}: {result.Error?.Message}");
                string output = (string)result.Value!;
                Dictionary<string, string> received = Parse(output);

                foreach (string variable in new[] { "USERPROFILE", "APPDATA", "LOCALAPPDATA" })
                {
                    if (expected[variable].Length > 0)
                    {
                        Assert.True(received.TryGetValue(variable, out string? got) && got == expected[variable], $"{id}: {variable} not received");
                    }
                }

                if (OperatingSystem.IsWindows())
                {
                    foreach (string variable in new[] { "USERPROFILE", "APPDATA", "LOCALAPPDATA", "ProgramFiles" })
                    {
                        Assert.True(received.TryGetValue(variable, out string? got) && got.Length > 0, $"{id}: {variable} missing");
                    }
                }

                Assert.Equal(packages, received["NUGET_PACKAGES"]);
                Assert.Equal("http://proxy.local:8080", received["HTTPS_PROXY"]);
                foreach (string leaked in new[] { "sk-secret-api-key-value", "secret-repo", "plain-value-odd", "token-value-123", "Password=b", "gh-pass-value", "proxy-pass", "feed-ok-value" })
                {
                    Assert.DoesNotContain(leaked, output, StringComparison.Ordinal);
                }

                Assert.DoesNotContain(received.Keys, k => k.StartsWith("ODD_", StringComparison.OrdinalIgnoreCase) || k.Contains("TOKEN", StringComparison.OrdinalIgnoreCase)
                    || k.Contains("PASSW", StringComparison.OrdinalIgnoreCase) || k.Contains("KEY", StringComparison.OrdinalIgnoreCase));
                Assert.False(received.ContainsKey("NuGetPackageSourceCredentials_feed"));
                Assert.False(received.ContainsKey("NUGET_FEED_OK"), "only the declared variables travel, not any NUGET_*");
            }
        }
        finally
        {
            foreach ((string name, string? value) in before)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    [Fact]
    public void ForSteps_applies_the_run_command_rules_and_the_home_fallback()
    {
        JObject built = ChildEnvironment.ForSteps(new Dictionary<string, string?>
        {
            ["USERPROFILE"] = "C:\\Users\\u", ["APPDATA"] = "C:\\Users\\u\\AppData\\Roaming", ["ProgramFiles(x86)"] = "C:\\Program Files (x86)",
            ["HTTP_PROXY"] = "http://u:p@proxy:1", ["HTTPS_PROXY"] = "http://proxy:2", ["ODD_LLM_API_KEY"] = "k",
            ["DOTNET_ROOT"] = "C:\\dotnet", ["MY_TOKEN"] = "t"
        });

        Assert.Equal("C:\\Users\\u", (string)built["USERPROFILE"]!);
        Assert.Equal("C:\\Users\\u", (string)built["HOME"]!);                    // stands in for USERPROFILE
        Assert.Equal("C:\\Program Files (x86)", (string)built["ProgramFilesX86"]!);
        Assert.Equal("", (string)built["HTTP_PROXY"]!);                          // URL with a password
        Assert.Equal("http://proxy:2", (string)built["HTTPS_PROXY"]!);
        Assert.Equal("", (string)built["NO_PROXY"]!);                            // absent: empty, so the template still renders
        Assert.Equal("", (string)built["NUGET_PACKAGES"]!);                      // absent: empty (the same as unset for NuGet, measured), never invented
        Assert.False(built.ContainsKey("DOTNET_ROOT"));                          // not forwarded on purpose (an empty one is not proven harmless)
        Assert.Equal("C:\\Users\\u", (string)built["DOTNET_CLI_HOME"]!);         // empty would break the restore: its default is the profile folder
        Assert.Equal(ChildEnvironment.StepVariables.Select(ChildEnvironment.StepKey).Order(StringComparer.Ordinal), built.Properties().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("ODD_LLM_API_KEY", built.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("MY_TOKEN", built.ToString(), StringComparison.Ordinal);

        // Unix: HOME stands in the other way round.
        JObject unix = ChildEnvironment.ForSteps(new Dictionary<string, string?> { ["HOME"] = "/home/u" });
        Assert.Equal("/home/u", (string)unix["USERPROFILE"]!);
    }

    [Fact]
    public async Task The_child_environment_is_in_every_context_and_the_host_does_not_persist_it()
    {
        using OddHarness h = new(new OddScenario());
        await h.PrepareAsync();

        Assert.True(h.Context.Metadata.TryGetValue(OddContextKeys.ChildEnv, out object? value) && value is JObject);
        Assert.DoesNotContain(".", OddContextKeys.ChildEnv, StringComparison.Ordinal);   // a template path cannot carry a dot
        Assert.True(h.Runtime.NewContext().Metadata.ContainsKey(OddContextKeys.ChildEnv));
    }
}
