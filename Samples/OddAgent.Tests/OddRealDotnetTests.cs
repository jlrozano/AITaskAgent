using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using Newtonsoft.Json.Linq;
using YamlDotNet.Serialization;

namespace OddAgent.Tests;

/// <summary>
/// The F2 stop, reproduced and fixed WITHOUT a model: the real <c>OddRuntime</c> (real <c>AllowListExecPolicy</c>, no fake tools) runs the REAL <c>red_a</c> /
/// <c>green_a</c> <c>ExecStep</c>s of <c>workflow.yaml</c> against the real <c>dotnet</c>, and the REAL <c>check_red_a</c> / <c>check_green_a</c> scripts judge the output.
/// The restore is offline (packages already in the NuGet cache) and the flow carries no <c>--ignore-failed-sources</c>: whatever the restore needs must come from the
/// environment the flow passes. The tests do nothing when the SDK or the packages are not on the machine.
/// </summary>
[Collection("OddFakePath")]
public sealed class OddRealDotnetTests
{
    private const string Filter = "FullyQualifiedName~Slugify";

    /// <summary>The packages the generated test project uses (the versions of the TextTools example); the restore needs them in the global cache.</summary>
    private static readonly (string Id, string Version)[] Packages = [("microsoft.net.test.sdk", "17.14.1"), ("xunit", "2.9.3"), ("xunit.runner.visualstudio", "2.8.2")];

    private static bool OfflineRestoreIsPossible()
    {
        string cache = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        return Packages.All(p => Directory.Exists(Path.Combine(cache, p.Id, p.Version)));
    }

    private static OddRuntime CreateRuntime(string repo)
    {
        string docs = Path.Combine(repo, "docs");
        Directory.CreateDirectory(docs);
        OddSettings settings = new() { ApiKey = "dummy" };
        foreach (string role in OddRoles.All)
        {
            settings.Models[role] = OddRoles.Marker(role);
        }

        // The real exec policy (OddRuntimeOptions.ExecPolicy null); a model that is never called.
        return OddRuntime.Create(new OddRuntimeOptions
        {
            RepoRoot = repo,
            DocsRoot = docs,
            PackageDirectory = OddHarness.PackageDirectory,
            Settings = settings,
            LlmService = new ScriptedOddLlm(new OddScenario(), docs)
        });
    }

    /// <summary>Runs the real <c>ExecStep</c> <paramref name="stepId"/> of the workflow (optionally without its <c>env:</c>); returns the stdout, or the error message when the step failed.</summary>
    private static async Task<string> RunStep(OddRuntime runtime, string stepId, bool withEnv)
    {
        Dictionary<object, object> step = new(OddExecEnvironmentTests.ExecSteps()[stepId]);
        if (!withEnv)
        {
            step.Remove("env");
        }

        string yaml = new SerializerBuilder().Build().Serialize(new Dictionary<string, object> { ["name"] = "real", ["steps"] = new List<object> { step } });
        PipelineContext context = runtime.NewContext();
        context.Metadata["a_filter"] = new JValue(Filter);
        IStepResult result = await runtime.CreatePipeline(yaml).ExecuteAsync(new JObject(), context).WaitAsync(TimeSpan.FromMinutes(8));
        return result.HasError ? "STEP FAILED: " + result.Error!.Message : (string)result.Value!;
    }

    /// <summary>Runs the real <c>check_*</c> script of the workflow on <paramref name="output"/>: null when it accepts, else the error it raises.</summary>
    private static async Task<string?> Check(OddRuntime runtime, string checkId, string output)
    {
        string yaml = "name: check\nsteps:\n  - id: check\n    type: ScriptStep\n    script: |\n"
            + string.Join("\n", OddWorkflowScenarioTests.WorkflowScript(checkId).Split('\n').Select(l => "      " + l)) + "\n";
        PipelineContext context = runtime.NewContext();
        context.Metadata["slotA"] = new JObject { ["id"] = "T1", ["active"] = true };
        IStepResult result = await runtime.CreatePipeline(yaml).ExecuteAsync(new JValue(output), context).WaitAsync(TimeSpan.FromMinutes(1));
        return result.HasError ? result.Error!.Message : null;
    }

    /// <summary>Removes the temporary repository when the test ends (a build server still holding a file leaves it to the OS).</summary>
    private sealed class TempFolder(string path) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static string NewTempRepo()
    {
        string repo = Path.Combine(Path.GetTempPath(), "odd-real-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(repo);
        return repo;
    }

    private static void Write(string repo, string relative, string text)
    {
        string path = Path.Combine(repo, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>A two-project solution like TextTools: a library and an xunit project whose test uses <c>Slug.Slugify</c>, a symbol that does not exist yet.</summary>
    private static void CreateProject(string repo)
    {
        Write(repo, "Slug.slnx", "<Solution><Project Path=\"src/Slug/Slug.csproj\" /><Project Path=\"tests/Slug.Tests/Slug.Tests.csproj\" /></Solution>");
        Write(repo, "src/Slug/Slug.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable></PropertyGroup></Project>");
        Write(repo, "src/Slug/Slug.cs", "namespace Slug;\npublic static class Slug\n{\n}\n");
        Write(repo, "tests/Slug.Tests/Slug.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable><IsPackable>false</IsPackable></PropertyGroup>"
            + "<ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"17.14.1\" /><PackageReference Include=\"xunit\" Version=\"2.9.3\" /><PackageReference Include=\"xunit.runner.visualstudio\" Version=\"2.8.2\" /></ItemGroup>"
            + "<ItemGroup><ProjectReference Include=\"..\\..\\src\\Slug\\Slug.csproj\" /></ItemGroup><ItemGroup><Using Include=\"Xunit\" /></ItemGroup></Project>");
        Write(repo, "tests/Slug.Tests/SlugTests.cs", "namespace Slug.Tests;\npublic class SlugTests\n{\n    [Fact]\n    public void Slugify_lowercases_and_hyphenates() => Assert.Equal(\"hello-world\", Slug.Slugify(\"Hello, World!\"));\n}\n");
    }

    [Fact]
    public async Task The_flow_environment_lets_the_real_dotnet_restore_and_reach_RED_then_GREEN()
    {
        if (!OfflineRestoreIsPossible())
        {
            return;     // no SDK packages in the cache: nothing to verify offline (documented in IMPLEMENTACION.md)
        }

        string repo = NewTempRepo();
        using TempFolder cleanup = new(repo);
        CreateProject(repo);
        using OddRuntime runtime = CreateRuntime(repo);

        // Control: the framework's minimal environment, as before the fix, reproduces the F2 stop. The real check calls it what it is.
        string minimal = await RunStep(runtime, "red_a", withEnv: false);
        Assert.Contains("Value cannot be null", minimal, StringComparison.Ordinal);
        Assert.DoesNotContain("CS0117", minimal, StringComparison.Ordinal);
        string? controlVerdict = await Check(runtime, "check_red_a", minimal);
        Assert.Contains("Fallo de entorno o restore", controlVerdict, StringComparison.Ordinal);

        // With the flow's env: the restore works and the new symbol is reported as what it is (a compilation error, CS0117), which check_red rejects.
        string withEnv = await RunStep(runtime, "red_a", withEnv: true);
        Assert.False(withEnv.Contains("Value cannot be null", StringComparison.Ordinal), withEnv);
        Assert.True(withEnv.Contains("error CS0117", StringComparison.Ordinal), withEnv);
        string? compileVerdict = await Check(runtime, "check_red_a", withEnv);
        Assert.Contains("fallo de compilación", compileVerdict, StringComparison.Ordinal);
        Assert.Contains("CS0117", compileVerdict, StringComparison.Ordinal);

        // The skeleton the coder creates first (neutral wrong value): the RED is now a failure at run time and check_red accepts it.
        Write(repo, "src/Slug/Slug.cs", "namespace Slug;\npublic static class Slug\n{\n    public static string Slugify(string text) => \"\";\n}\n");
        string red = await RunStep(runtime, "red_a", withEnv: true);
        Assert.DoesNotContain("STEP FAILED", red, StringComparison.Ordinal);
        Assert.DoesNotContain("error CS", red, StringComparison.Ordinal);
        string? redVerdict = await Check(runtime, "check_red_a", red);
        Assert.True(redVerdict is null, redVerdict);

        // The implementation completes it: GREEN.
        Write(repo, "src/Slug/Slug.cs", "namespace Slug;\npublic static class Slug\n{\n    public static string Slugify(string text) => string.Join('-', text.ToLowerInvariant().Split([' ', ',', '!'], System.StringSplitOptions.RemoveEmptyEntries));\n}\n");
        string green = await RunStep(runtime, "green_a", withEnv: true);
        Assert.DoesNotContain("STEP FAILED", green, StringComparison.Ordinal);
        string? greenVerdict = await Check(runtime, "check_green_a", green);
        Assert.True(greenVerdict is null, greenVerdict);
    }

    /// <summary>
    /// One-off verification on a COPY of a real repository (set <c>ODD_VERIFY_REPO</c> to its folder; <c>ODD_VERIFY_OUT</c> optionally to a file for the output): the original
    /// is only read. Without the variable it does nothing. Accepts whatever state the copy is in (CS0117 of a test of a symbol that does not exist, a failing test or all green),
    /// and fails only if the output is an environment failure.
    /// </summary>
    [Fact]
    public async Task One_off_verification_on_a_copy_of_a_real_repository()
    {
        if (Environment.GetEnvironmentVariable("ODD_VERIFY_REPO") is not { Length: > 0 } source || !Directory.Exists(source))
        {
            return;
        }

        string repo = NewTempRepo();
        using TempFolder cleanup = new(repo);
        void Copy(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string file in Directory.GetFiles(from))
            {
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
            }

            foreach (string dir in Directory.GetDirectories(from).Where(d => Path.GetFileName(d) is not ("bin" or "obj" or ".git")))
            {
                Copy(dir, Path.Combine(to, Path.GetFileName(dir)));
            }
        }

        Copy(source, repo);
        using OddRuntime runtime = CreateRuntime(repo);
        string red = await RunStep(runtime, "red_a", withEnv: true);
        string? verdict = await Check(runtime, "check_red_a", red);
        if (Environment.GetEnvironmentVariable("ODD_VERIFY_OUT") is { Length: > 0 } outFile)
        {
            File.WriteAllText(outFile, "=== red_a (with the flow env) ===\n" + red + "\n=== check_red_a verdict ===\n" + (verdict ?? "RED observed (accepted)") + "\n");
        }

        Assert.DoesNotContain("Value cannot be null", red, StringComparison.Ordinal);
        Assert.DoesNotContain("STEP FAILED", red, StringComparison.Ordinal);
        Assert.False(verdict?.Contains("Fallo de entorno", StringComparison.Ordinal) ?? false, verdict);
        Assert.Matches(@"error CS\d+|Con error|Failed|Correctas|Passed", red);
    }
}
