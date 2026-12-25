using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Attributes;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using System.ComponentModel;

namespace ExamplePlugin;

/// <summary>
/// The plugin's entry point (architecture §25.1, §25.2): the one <see cref="IExtension"/> of this assembly. <see cref="Register"/> adds the tagged
/// steps by scan; <see cref="ConfigurationType"/> makes the designer show <see cref="ExampleOptions"/> as the schema of the section
/// <c>Plugins.Example</c> of a package's <c>config.json</c>, which the engine exposes as <c>AITaskAgent:Plugins:Example:*</c>; <see cref="Info"/>
/// declares the same (here by discovery, it could be written by hand).
/// </summary>
public sealed class ExampleExtension : IExtension
{
    /// <inheritdoc/>
    public string Name => "Example";

    /// <inheritdoc/>
    public Type? ConfigurationType => typeof(ExampleOptions);

    /// <inheritdoc/>
    public void Register(IExtensionBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddStepsFromAssembly(typeof(ExampleExtension).Assembly);
    }

    /// <inheritdoc/>
    public ExtensionInfo Info() => ExtensionDiscovery.Describe(typeof(ExampleExtension).Assembly)
        .With(ExtensionEntry.For(ExtensionKinds.Configuration, typeof(ExampleOptions)));
}

/// <summary>The plugin's settings: <c>{ "Plugins": { "Example": { "Suffix": "!" } } }</c> in <c>config.json</c>.</summary>
public sealed class ExampleOptions
{
    /// <summary>Text appended to what the step produces.</summary>
    [Description("Text appended to the upper-cased text.")]
    public string Suffix { get; set; } = string.Empty;
}

/// <summary>Upper-cases <see cref="Text"/> (or the text of the previous step's result) and appends the configured suffix.</summary>
[StepTag("ExampleUppercase")]
[Description("Upper-cases the text (or the previous result's text) and appends the suffix of the Example plugin's configuration.")]
public sealed class UppercaseStep : StepBase
{
    /// <summary>Where the engine exposes the plugin's <c>Suffix</c> setting.</summary>
    public const string SuffixKey = "AITaskAgent:Plugins:Example:Suffix";

    /// <summary>Creates the step; the registry sets <see cref="StepBase.Name"/> from the YAML <c>id</c>.</summary>
    public UppercaseStep() : base("ExampleUppercase", typeof(IStepResult), typeof(JsonStepResult))
    {
        MaxRetries = 1;
    }

    /// <summary>Text to transform; empty = the previous result's value as text.</summary>
    [Description("Text to transform; empty means the previous step's result.")]
    public string? Text { get; set; }

    /// <inheritdoc/>
    protected override Task<IStepResult> ExecuteAsync(
        IStepResult input, PipelineContext context, int attempt, IStepResult? lastStepResult, CancellationToken cancellationToken)
    {
        string source = !string.IsNullOrEmpty(Text)
            ? Text
            : (input.Value as JToken)?.ToString() ?? input.Value?.ToString() ?? string.Empty;
        string suffix = context.ServiceProvider.GetService<IConfiguration>()?[SuffixKey] ?? string.Empty;
        return Task.FromResult<IStepResult>(new JsonStepResult(this, new JValue(source.ToUpperInvariant() + suffix)));
    }
}
