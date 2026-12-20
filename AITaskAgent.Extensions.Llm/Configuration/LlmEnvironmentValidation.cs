using Microsoft.Extensions.Configuration;

namespace AITaskAgent.LLM.Configuration;

/// <summary>
/// Checks an LLM environment (the <c>AITaskAgent:LlmProviders</c> section) without binding it and without throwing: every
/// problem at once, where the startup stops at the first one. The rules are the startup's own (the same code binds
/// <c>IOptions&lt;LlmEnvironment&gt;</c>), so an environment with no errors starts, and the first error is the message the
/// startup would throw. Warnings are what the framework accepts and then ignores, or accepts with a doubt.
/// </summary>
/// <remarks>
/// The services are the <see cref="Abstractions.ILlmService"/> instances registered in DI, as at startup.
/// <c>AddAITaskAgentLlm()</c> (and <c>AddAITaskAgent()</c>) register the default implementation, and so does
/// <c>AddLlmEnvironmentValidator()</c> for a host that only edits configuration.
/// </remarks>
public interface ILlmEnvironmentValidator
{
    /// <summary>Validates an environment.</summary>
    /// <param name="environment">
    /// The environment section itself (<c>configuration.GetSection("AITaskAgent:LlmProviders")</c>), read the way the startup
    /// reads it. A section that does not exist has no problems: the startup binds nothing either.
    /// </param>
    /// <param name="options">How to read it; null: as the startup does.</param>
    LlmEnvironmentValidationResult Validate(IConfiguration environment, LlmEnvironmentValidationOptions? options = null);
}

/// <summary>Options of <see cref="ILlmEnvironmentValidator.Validate"/>.</summary>
public sealed record LlmEnvironmentValidationOptions
{
    /// <summary>
    /// True (default): <c>${NAME}</c> references are expanded from the process environment, as the startup does, so a
    /// reference to a variable that does not exist stays literal and a typed setting holding it is an error. False: references
    /// stay literal and count as a value that is present; in a typed setting (a number, a flag, a list) they are not checked.
    /// A server that validates what a client sends uses false, so the request cannot read the process environment.
    /// </summary>
    public bool ExpandEnvironmentVariables { get; init; } = true;
}

/// <summary>How serious a problem is.</summary>
public enum LlmEnvironmentProblemSeverity
{
    /// <summary>The startup would refuse the environment (or a host that only accepts what it can run refuses it).</summary>
    Error,

    /// <summary>The startup accepts it, but ignores the value or guesses what was meant.</summary>
    Warning
}

/// <summary>A problem of an environment.</summary>
/// <param name="Severity">Error or warning.</param>
/// <param name="Path">
/// Where, relative to the environment section, in configuration form (<c>Providers:Main:BaseUrl</c>,
/// <c>Profiles:writer:Fallbacks:0</c>); empty for the section itself.
/// </param>
/// <param name="Message">What is wrong, in English; for an error, the message the startup throws when it is the first one.</param>
public sealed record LlmEnvironmentProblem(LlmEnvironmentProblemSeverity Severity, string Path, string Message)
{
    /// <summary>An error at <paramref name="path"/>.</summary>
    public static LlmEnvironmentProblem Error(string path, string message) => new(LlmEnvironmentProblemSeverity.Error, path, message);

    /// <summary>A warning at <paramref name="path"/>.</summary>
    public static LlmEnvironmentProblem Warning(string path, string message) => new(LlmEnvironmentProblemSeverity.Warning, path, message);

    /// <summary>Whether it is an error.</summary>
    public bool IsError => Severity == LlmEnvironmentProblemSeverity.Error;

    /// <inheritdoc/>
    public override string ToString() => Message;

    internal static string Join(string path, string child)
        => string.IsNullOrEmpty(path) ? child : string.IsNullOrEmpty(child) ? path : path + ":" + child;
}

/// <summary>What <see cref="ILlmEnvironmentValidator.Validate"/> found, in the order it found it.</summary>
public sealed class LlmEnvironmentValidationResult
{
    /// <summary>A result with the given problems.</summary>
    public LlmEnvironmentValidationResult(IEnumerable<LlmEnvironmentProblem> problems)
    {
        ArgumentNullException.ThrowIfNull(problems);
        Problems = [.. problems];
        Errors = [.. Problems.Where(p => p.IsError)];
        Warnings = [.. Problems.Where(p => !p.IsError)];
    }

    /// <summary>A result without problems.</summary>
    public static LlmEnvironmentValidationResult Valid { get; } = new([]);

    /// <summary>Every problem, errors and warnings, in the order found.</summary>
    public IReadOnlyList<LlmEnvironmentProblem> Problems { get; }

    /// <summary>The errors, in order: the first one is the startup's.</summary>
    public IReadOnlyList<LlmEnvironmentProblem> Errors { get; }

    /// <summary>The warnings, in order.</summary>
    public IReadOnlyList<LlmEnvironmentProblem> Warnings { get; }

    /// <summary>True when there are no errors (warnings allowed).</summary>
    public bool IsValid => Errors.Count == 0;
}
