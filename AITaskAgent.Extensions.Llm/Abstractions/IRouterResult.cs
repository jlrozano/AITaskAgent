using AITaskAgent.Core.Abstractions;

namespace AITaskAgent.LLM.Abstractions
{
    /// <summary>
    /// Result of a router step, carrying the option it selected.
    /// </summary>
    public interface IRouterResult : IStepResult
    {
        /// <summary>
        /// Id of the selected option.
        /// </summary>
        string SelectedOption { get; }

    }
}
