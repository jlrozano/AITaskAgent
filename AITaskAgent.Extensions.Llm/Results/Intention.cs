using System.ComponentModel;

namespace AITaskAgent.LLM.Results;

/// <summary>
/// Detailed result of analyzing user intention using dynamic options.
/// </summary>
[Description("Result of analyzing user intention and classifying it into dynamically provided categories.")]
public sealed class Intention
{
    /// <summary>
    /// Id of the option the model chose. <c>LlmIntentionResult</c> accepts only the ids of its step's options (ignoring case) when
    /// that step implements <c>IRouterOptions</c>.
    /// </summary>
    [Description("Select EXACTLY ONE from the 'Available Options' listed in the prompt. Use the exact option name. Do not invent new options.")]
    public string SelectedOption { get; init; } = string.Empty;

    /// <summary>
    /// Why the option was chosen, based on the user's message.
    /// </summary>
    [Description("Detailed explanation of why this option was chosen based on the user's message.")]
    public string SelectionReason { get; init; } = string.Empty;

    /// <summary>
    /// Feedback for the user, with clarification questions when more information is needed.
    /// </summary>
    [Description("User-facing feedback. For AMBIGUOUS / NeedMoreInfo=true, include a single closed clarification question and a list of chip-like options the UI can render.")]
    public UserFeedbackInfo UserFeedback { get; init; } = new();

    /// <summary>
    /// Optimized, detailed prompt for the next step.
    /// </summary>
    [Description("An optimized and detailed prompt for the next step, expanding on what the user is asking for.")]
    public string DetailedPrompt { get; init; } = string.Empty;

    /// <summary>
    /// Extra information taken from the message, as the system prompt specifies.
    /// </summary>
    [Description("Additional information extracted from the user message as specified in the system prompt.")]
    public Dictionary<string, object> ExtraInformation { get; init; } = [];
}

/// <summary>
/// Feedback shown to the user, with optional choice chips.
/// </summary>
[Description("User-facing feedback payload. Used to render a friendly message and optional choice chips.")]
public sealed class UserFeedbackInfo
{
    /// <summary>
    /// Message for the user. It acknowledges the request and says what happens next.
    /// </summary>
    [Description("Friendly message to show the user acknowledging their request and/or explaining what happens next.")]
    public string Message { get; init; } = string.Empty;
    /// <summary>
    /// True when more information is needed to fulfill the request.
    /// </summary>
    [Description("True if more information is needed to fulfill the request.")]
    public bool NeedMoreInfo { get; init; }
    /// <summary>
    /// Clarification questions, when more information is needed.
    /// </summary>
    [Description("If NeedMoreInfo=true, provide a single closed clarification question and optional choice chips for the user to select from.")]
    public List<Question>? Questions { get; init; }
    /// <summary>
    /// True when the user may answer in free text instead of a chip. True by default.
    /// </summary>
    [Description("If true, the user may also answer with free text instead of selecting a chip.")]
    public bool AllowFreeText { get; init; } = true;
}

/// <summary>
/// A choice the UI renders as a chip.
/// </summary>
[Description("A single selectable option that can be rendered as a chip/button.")]
public sealed class UserChoiceChip
{
    /// <summary>
    /// Stable id of the chip, such as an intent name.
    /// </summary>
    [Description("Stable id for the chip (e.g., QUERY, DISCOVERY, PLANNING, ORCHESTRATION).")]
    public string Id { get; init; } = string.Empty;

    /// <summary>
    /// Short text shown on the chip.
    /// </summary>
    [Description("Short label to display to the user.")]
    public string Label { get; init; } = string.Empty;

    /// <summary>
    /// Optional text that helps the user choose.
    /// </summary>
    [Description("Optional short description to help the user choose.")]
    public string? Description { get; init; }
}

/// <summary>
/// A closed clarification question and its choices.
/// </summary>
public sealed class Question
{
    /// <summary>
    /// The clarification question. Short and closed.
    /// </summary>
    [Description("Ask ONE closed clarification question here. Keep it short and action-oriented.")]
    public string? ClarificationQuestion { get; init; }
    /// <summary>
    /// True when more than one choice may be selected. False by default.
    /// </summary>
    [Description("True if multiples choices can be selected. False otherwise.")]
    public bool Multiple { get; init; } = false;
    /// <summary>
    /// Choices the UI renders for the question.
    /// </summary>
    [Description("If NeedMoreInfo=true, provide choices the UI can render as chips. The user's selection should map to a valid next intent (e.g., QUERY, DISCOVERY, PLANNING, ORCHESTRATION).")]
    public List<UserChoiceChip>? ChoiceChips { get; init; }
}
