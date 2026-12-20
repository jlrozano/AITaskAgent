namespace AITaskAgent.Agents;

/// <summary>
/// The answer to a question a sub-agent addressed to the user, as the response a host resumes a flow closed at rest
/// with (see <see cref="AgentCoordinatorStep"/>): the restored coordinator takes it as
/// <see cref="AgentSession.AnswerQuestion"/>. A plain text response is a user message instead
/// (<see cref="AgentSession.PostUserMessage"/>), which is also what answers a question of the principal.
/// </summary>
/// <param name="ProcessId">The process that asked (<c>p-1</c>, <c>p-2</c>, ...).</param>
/// <param name="QuestionId">The question (<c>q-</c> plus 8 hex characters).</param>
/// <param name="Answer">The answer of the user.</param>
public sealed record AgentQuestionAnswer(string ProcessId, string QuestionId, string Answer);
