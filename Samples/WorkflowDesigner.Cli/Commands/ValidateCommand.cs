using AITaskAgent.NugetLoader;
using WorkflowDesigner.Core.Engine;
using Microsoft.Extensions.DependencyInjection;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;

namespace WorkflowDesigner.Cli.Commands;

/// <summary>
/// <c>validate &lt;package.zip | folder | workflow.yaml&gt;</c>: compiles the workflow of a package without running it. A zip is
/// extracted to a temporary folder that is deleted at the end; a loose YAML takes <c>--config</c>, <c>--schemas</c> and
/// <c>--prompts</c> as in <c>run</c>.
/// </summary>
internal static class ValidateCommand
{
    private const string Usage =
        "validate <package.zip | folder | workflow.yaml> [--config <config.json> --schemas <dir> --prompts <dir>] [--key-file <file> | --key <text>] [--nuget-cache <dir>] [--plugins <dir>]... [--data <dir>]";

    private static readonly OptionSpec[] Options =
        [new("config", true), new("schemas", true), new("prompts", true), new("nuget-cache", true), new("data", true), PluginSummary.Option, .. MasterKey.Options];

    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var parsed = CliArguments.Parse(args, Options);
        if (parsed.HelpRequested)
        {
            await stdout.WriteLineAsync(Help.ForCommand(Usage));
            return ExitCodes.Success;
        }

        if (parsed.Positionals.Count != 1)
        {
            throw new UsageException("validate needs exactly one package (a .zip, a folder dumped by 'package unpack', or a workflow .yaml).");
        }

        var target = parsed.Positionals[0];
        var isYaml = target.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || target.EndsWith(".yml", StringComparison.OrdinalIgnoreCase);
        if (!isYaml && (parsed.Has("config") || parsed.Has("schemas") || parsed.Has("prompts")))
        {
            throw new UsageException("--config, --schemas and --prompts only go with a loose workflow .yaml: a package carries its own.");
        }

        var isFolder = !isYaml && Directory.Exists(target);
        if (!isFolder && !File.Exists(target))
        {
            throw new UsageException($"File '{target}' does not exist.");
        }

        var key = MasterKey.Resolve(parsed, stderr);
        // Validating never reaches the network: the NuGet cache is read, not filled (the host is given no sources).
        // The installed plugins load from their recorded hash (--data, else the default data folder; the host's own one is throwaway).
        await using var host = CliHost.OpenTemporary(key, nugetSources: null, nugetCache: parsed.Get("nuget-cache"), plugins: parsed.GetAll("plugins"),
            pluginTrust: NeverTrust.Instance, pluginsData: parsed.Get("data"));
        await host.LoadPluginsAsync(stderr);
        var store = host.Packages;

        LooseYamlPackage? loose = null;
        ExtractedPackage? extracted = null;
        string? extractionFolder = null;
        try
        {
            string label;
            if (isYaml)
            {
                loose = LooseYamlPackage.Create(target, parsed.Get("config"), parsed.Get("schemas"), parsed.Get("prompts"));
                extracted = store.OpenFolder(loose.Directory);
                label = target;
            }
            else if (isFolder)
            {
                // Validate a copy, so nothing a validation might leave behind (temporary files, cache) lands in the user's folder.
                extractionFolder = TempFolders.NewPath();
                PackageArchive.ExtractTo(PackageArchive.FromDirectory(Path.GetFullPath(target)), extractionFolder);
                extracted = store.OpenFolder(extractionFolder);
                label = Path.Combine(target, PackageFormat.WorkflowEntry);
            }
            else
            {
                // Reads and validates the zip (RN-01..05); the extraction is the CLI's temporary folder.
                extractionFolder = TempFolders.NewPath();
                extracted = store.ExtractFile(target, extractionFolder);
                label = $"{target}!{PackageFormat.WorkflowEntry}";
            }

            var result = await host.Services.GetRequiredService<WorkflowValidator>().ValidatePackageAsync(extracted);

            foreach (var warning in result.Warnings)
            {
                var step = warning.StepId != null ? $" [step '{warning.StepId}']" : string.Empty;
                await stderr.WriteLineAsync($"{label}: warning: {warning.Message}{step}");
            }

            foreach (var warning in ConfigSummary.Of(ConfigJson.Of(PackageArchive.FromDirectory(extracted.Directory))).StdioWarnings())
            {
                await stderr.WriteLineAsync(warning);
            }

            // Validating never runs a command; the line says what a run of this package would execute.
            var commands = ExecSummary.Of(extracted.Workspace.ReadWorkflow(), host.Services.GetRequiredService<YamlReader>(), host.Services.GetRequiredService<StepCatalog>());
            foreach (var warning in ExecSummary.Warnings(commands))
            {
                await stderr.WriteLineAsync(warning);
            }

            // Compiling the package's C# executes nothing either; the lines say what a run would execute.
            var csharp = CSharpSummary.Of(extracted.Workspace.ReadWorkflow(), extracted.Workspace.ReadSharedCSharp(), host.Services.GetRequiredService<YamlReader>(), host.Services.GetRequiredService<StepCatalog>());
            foreach (var warning in CSharpSummary.Warnings(csharp))
            {
                await stderr.WriteLineAsync(warning);
            }

            foreach (var warning in ScriptSummary.Warnings(PackageScripts.Describe(host.Options, extracted)))
            {
                await stderr.WriteLineAsync(warning);
            }

            foreach (var warning in NugetSummary.Warnings(extracted.Manifest, extracted.Workspace.ReadNugetLock()))
            {
                await stderr.WriteLineAsync(warning);
            }

            // Plugin code runs in this process too: say which one a run of this package would use.
            var catalogForPlugins = host.Services.GetRequiredService<StepCatalog>();
            foreach (var warning in PluginSummary.Warnings(PluginSummary.Of(extracted.Workspace.ReadWorkflow(), host.Services.GetRequiredService<YamlReader>(), catalogForPlugins)))
            {
                await stderr.WriteLineAsync(warning);
            }

            if (result.Ok)
            {
                await stdout.WriteLineAsync($"{target}: valid");
                return ExitCodes.Success;
            }

            await ErrorFormatter.WriteAsync(stderr, label, result.Errors);

            // Without the master password, or with a wrong one, the workflow could not be checked at all: exit 2 as 'run' does
            // (specification §5.3). The validator reports it as an ordinary error and tells the cases apart by its Code.
            return result.Errors.Any(e => e.Code is "secrets_locked" or "wrong_master_key")
                ? ExitCodes.Usage
                : ExitCodes.ValidationFailed;
        }
        finally
        {
            extracted?.Dispose();
            loose?.Dispose();
            if (extractionFolder != null)
            {
                TempFolders.TryDelete(extractionFolder);
            }
        }
    }
}

/// <summary>Compiler-style lines for workflow errors: <c>file:line:column: error: message [step 'id']</c>.</summary>
internal static class ErrorFormatter
{
    public static string Format(string file, WorkflowError error)
    {
        // A line of the package's shared C# is a line of that file, not of the workflow.
        file = error.File ?? file;
        var location = error.Line is { } line
            ? error.Column is { } column ? $"{file}:{line}:{column}" : $"{file}:{line}"
            : file;
        var step = error.StepId != null ? $" [step '{error.StepId}']" : string.Empty;
        return $"{location}: error: {error.Message}{step}";
    }

    public static async Task WriteAsync(TextWriter writer, string file, IReadOnlyList<WorkflowError> errors)
    {
        foreach (var error in errors)
        {
            await writer.WriteLineAsync(Format(file, error));
        }

        await writer.WriteLineAsync($"{errors.Count} error(s).");
    }
}
