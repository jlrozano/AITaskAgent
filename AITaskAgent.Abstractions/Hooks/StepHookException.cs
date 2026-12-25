namespace AITaskAgent.Core.Hooks;

/// <summary>
/// A hook or validator bound from outside (YAML, a registry) threw. Wraps the original exception and names
/// the hook and the step. Like any exception that reaches the retry middleware, it finishes the step as a
/// fatal error (no retry; the step's <c>IFallbackable</c>, if any, is still asked) carried as the error's
/// original exception, instead of escaping the step.
/// </summary>
public sealed class StepHookException(string hook, string stepName, Exception inner)
    : Exception($"Hook '{hook}' of step '{stepName}' failed: {inner.Message}", inner)
{
    /// <summary>Name of the hook or validator that threw.</summary>
    public string Hook { get; } = hook;

    /// <summary>Name of the step the hook is bound to.</summary>
    public string StepName { get; } = stepName;
}
