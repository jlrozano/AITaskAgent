
namespace AITaskAgent.LLM.Abstractions
{
    /// <summary>
    /// Options a router can select from. When the step that produced an <c>LlmIntentionResult</c> implements this
    /// interface, the selected option is validated against them (ignoring case).
    /// </summary>
    public interface IRouterOptions
    {
        /// <summary>
        /// Ids of the options the router can select.
        /// </summary>
        IList<string> Options { get; }
    }
}
