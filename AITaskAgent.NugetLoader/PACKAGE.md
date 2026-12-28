# AITaskAgent.NugetLoader

Loads AITaskAgent plugins while the application runs. `NugetResolver` resolves NuGet packages (feeds or a local folder of
`.nupkg` files) and pins them with a `nuget.lock.json`; `PluginLoader` installs a plugin package or a folder of DLLs,
registers its steps and hands the host the tools, hooks and templates it contributes, only after an `ITrustPolicy`
approves its exact content. Loading is all or nothing. It references `AITaskAgent.Abstractions` only.

## Install

```shell
dotnet add package AITaskAgent.NugetLoader --prerelease
```

## Minimal example

<!-- snippet: context
IServiceProvider serviceProvider = null!;
string dataDir = "";
-->
```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.NugetLoader;
using Microsoft.Extensions.DependencyInjection;

// The host's step registry (AddAITaskAgentCore() in AITaskAgent.Core registers it).
IStepRegistry registry = serviceProvider.GetRequiredService<IStepRegistry>();
var plugins = new PluginLoader(new PluginLoaderOptions
{
    Sources = ["https://api.nuget.org/v3/index.json"],   // folders or URLs; none = offline
    AllowNetwork = true,                                 // false (default): only the cache and existing locks
    CacheDirectory = Path.Combine(dataDir, "nuget"),
    InstallDirectory = dataDir                           // plugins.json and the plugin locks
}, registry, new AllowListTrust(new HashSet<string> { "Acme.Steps" }));

await plugins.LoadInstalledAsync();                                 // at start: from the cache
LoadReport report = await plugins.InstallAsync("Acme.Steps", "1.2.0");
foreach (LoadProblem problem in report.Problems)
    Console.WriteLine($"{problem.Code}: {problem.Message}");

public sealed class AllowListTrust(IReadOnlySet<string> allowedIds) : ITrustPolicy
{
    public ValueTask<bool> ApproveAsync(TrustRequest request, CancellationToken cancellationToken)
        => ValueTask.FromResult(allowedIds.Contains(request.Id) && request.NativeLibraries.Count == 0);
}
```

A plugin's code runs in the host process with its permissions: trust is the only barrier. Adding a plugin is live;
removing or updating one needs a restart.

## Documentation

- [Plugins](https://github.com/jlrozano/AITaskAgent/blob/master/docs/extensibility/plugins.md)
- [Full README](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.NugetLoader/README.md)

License: MIT.
