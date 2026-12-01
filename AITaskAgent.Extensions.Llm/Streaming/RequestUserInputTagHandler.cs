using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Implementation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AITaskAgent.LLM.Streaming;

/// <summary>
/// <c>&lt;request_user_input&gt;</c>: the tag form of <see cref="RequestUserInputTool"/>, for providers
/// that do not run the framework's tools (the model writes the tag in its text instead). Same JSON body;
/// the request carries the question as its message, the body as <c>DataToReview</c> and the marker
/// <see cref="UserInputRequest.Marker"/>. The LLM step sees the request once the response's tags have
/// run and suspends its turn. Not registered by default.
/// </summary>
/// <remarks>
/// A body that is not a valid request (not JSON, no question) is not lost: the run suspends anyway with
/// the raw text as the message and the marker <see cref="UserInputRequest.RawMarker"/>, and a warning is
/// logged. A model that wrote a question badly still gets it asked, which is better than carrying on as
/// if it had not asked.
/// </remarks>
public sealed class RequestUserInputTagHandler(ILogger<RequestUserInputTagHandler>? logger = null) : TagHandlerBase
{
    private const string RequestedBy = "<" + UserInputRequest.Name + ">";

    /// <inheritdoc/>
    protected override ILogger Logger { get; } = (ILogger?)logger ?? NullLogger.Instance;

    /// <inheritdoc/>
    public override string TagName => UserInputRequest.Name;

    /// <inheritdoc/>
    public override string GetInstructions() =>
        $$"""
        ### <{{UserInputRequest.Name}}>
        Asks the user a question and pauses the execution; the answer arrives as a new user message. Use it only for a real
        ambiguity that changes the result, or before an action the user has not explicitly asked for. Group up to 4 questions
        in one tag with "questions". After the closing tag, write nothing else.
        The body is a JSON object matching this schema:
        {{UserInputRequest.Schema}}
        Example:
        <{{UserInputRequest.Name}}>
        {"question": "Which module should I analyse first?", "kind": "choice", "options": ["Billing", "Orders"]}
        </{{UserInputRequest.Name}}>
        """;

    /// <inheritdoc/>
    protected override Task<string?> InternalOnCompleteTagAsync(
        Dictionary<string, string> attributes, string content, PipelineContext context, CancellationToken cancellationToken)
    {
        var (request, error) = UserInputRequest.Parse(content, RequestedBy);
        if (request is null)
        {
            Logger.LogWarning("<{Tag}> body is not a valid request ({Error}); asking with the raw text instead", TagName, error);
            request = UserInputRequest.Raw(content, RequestedBy);
        }

        bool sent = PipelineSuspension.Request(context, request);
        return Task.FromResult<string?>(sent
            ? $"[{TagName}: {request.Message}] (sent; the execution pauses until the answer arrives)"
            : $"[{TagName}: not sent, another request for input is already pending]");
    }
}
