namespace AITaskAgent.Configuration;

/// <summary>
/// What a stateful LLM step keeps in the conversation, once its turn ends with the final answer, of the tool calls and
/// results of that turn. Independent of <see cref="ConversationOptions.UseSlidingWindow"/>, which still decides which
/// messages a request sends. Inside the tool loop the model always sees the complete results.
/// </summary>
public enum ToolResultRetention
{
    /// <summary>
    /// The default and the behaviour before this option existed: the turn is rewritten as the canonical
    /// [user / assistant] pair and its tool calls and results are not kept.
    /// </summary>
    Discard,

    /// <summary>
    /// The turn keeps its tool calls, each followed by its result replaced by the tool's summary
    /// (<c>LlmTool.SummarizeResult</c>): later turns know what was read and with which arguments without carrying
    /// the whole results. The call/result pairing (tool_call_id) is kept.
    /// </summary>
    Summarize,

    /// <summary>The turn keeps its tool calls and their complete results.</summary>
    Full,
}

/// <summary>
/// Conversation management configuration options.
/// </summary>
public sealed class ConversationOptions
{
    /// <summary>Maximum tokens allowed in conversation context.</summary>
    public int MaxTokens { get; init; } = 8192;

    /// <summary>Enable bookmarks for conversation rollback.</summary>
    public bool UseBookmarks { get; init; } = true;

    /// <summary>Enable sliding window for context management.</summary>
    public bool UseSlidingWindow { get; init; } = true;

    /// <summary>Number of initial messages to always keep.</summary>
    public int KeepFirstNMessages { get; init; } = 2;

    /// <summary>Maximum tokens for sliding window.</summary>
    public int SlidingWindowMaxTokens { get; init; } = 8192;

    /// <summary>
    /// What a stateful LLM step keeps of its turn's tool traffic once the turn ends (<see cref="ToolResultRetention"/>;
    /// <see cref="ToolResultRetention.Discard"/> by default). A step can override it with <c>BaseLlmStep.ToolResultRetention</c>.
    /// </summary>
    public ToolResultRetention ToolResultRetention { get; init; } = ToolResultRetention.Discard;
}
