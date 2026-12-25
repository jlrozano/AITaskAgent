namespace AITaskAgent.Core;

/// <summary>
/// Centralized constants for the AITaskAgent framework.
/// </summary>
public static partial class AITaskAgentConstants
{
    /// <summary>
    /// Validation type constants.
    /// </summary>
    public static class ValidationTypes
    {
        /// <summary>Structural validation (<c>IStepResult.ValidateAsync</c>, which runs the result validators).</summary>
        public const string Structural = "structural";

        /// <summary>Semantic validation (<c>IStep.ValidateAsync</c>, the step validators).</summary>
        public const string Semantic = "semantic";
    }
}

