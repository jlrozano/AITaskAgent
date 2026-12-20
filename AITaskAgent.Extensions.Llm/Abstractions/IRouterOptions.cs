
namespace AITaskAgent.LLM.Abstractions
{
    /// <summary>
    /// Options a router can select from. The router's answer is checked against them.
    /// </summary>
    public interface IRouterOptions
    {
        /// <summary>
        /// Ids of the options the router can select.
        /// </summary>
        IList<string> Options { get; }
    }
}
