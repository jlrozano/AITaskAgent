# AITaskAgent.Core

The AITaskAgent engine: typed steps, pipelines, execution context, flow-control steps (`GroupStep`, `ParallelStep`,
`LoopStep`, `SwitchStep`, `SuspendStep`, `ExecStep`), the middleware chain (timeouts, retries, observability), events and
OpenTelemetry instrumentation (spans, metrics and an opt-in bridge that turns events into spans). It knows nothing about LLMs: LLM support is `AITaskAgent.Extensions.Llm`.

## Install

```shell
dotnet add package AITaskAgent.Core --prerelease
```

It depends on `AITaskAgent.Abstractions`. The example below also uses the generic host, which is not a dependency of the
package: add `Microsoft.Extensions.Hosting` too.

## Minimal example

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// The generic host registers the IConfiguration and the logging the engine reads.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddAITaskAgentCore();
using IHost host = builder.Build();
host.Services.UseAITaskAgentCore();

var pipeline = host.Services.GetRequiredService<IPipeline>();
var upper = new DelegatedStep<StepResult<string>, StepResult<string>>(
    "Upper",
    (self, input, context, attempt, lastResult) =>
        Task.FromResult(new StepResult<string>(self, input.Value!.ToUpperInvariant())));

var result = await pipeline.ExecuteAsync("Greeting", [upper], new StepResult<string>(new EmptyStep("Seed"), "hello"));
Console.WriteLine(result.Value);   // HELLO
```

Options (timeouts, observability, storage) are read from the `AITaskAgent` configuration section.

## Documentation

- [Core concepts](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/core-concepts.md), [Steps](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/steps.md), [Middlewares](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/middlewares.md)
- [Event system](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/event-system.md), [OpenTelemetry](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/opentelemetry.md), [Resilience](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/resilience.md), [Configuration](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/configuration.md)
- [Full README](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.Core/README.md)

License: MIT.
