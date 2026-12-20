namespace AITaskAgent.Agents;

/// <summary>
/// The names of the templates of <see cref="AgentPromptProvider"/> (the file of each one is <c>&lt;name&gt;.md</c>) and,
/// for each one, the model it is rendered with (<see cref="AgentPromptModels"/>); a template with no model has no
/// placeholders.
/// </summary>
public static class AgentPromptNames
{
    /// <summary>The instructions of the agent creator. No model.</summary>
    public const string Creator = "creator";

    /// <summary>The task of the creator for <c>/create-agent</c> with a library. <see cref="AgentPromptModels.CreatorTask"/>.</summary>
    public const string CreatorTaskLibrary = "creator-task-library";

    /// <summary>The task of the creator for <c>/create-agent</c> without a library. <see cref="AgentPromptModels.CreatorTask"/>.</summary>
    public const string CreatorTaskConversation = "creator-task-conversation";

    /// <summary>The input of an agent the user called as a skill with no text. <see cref="AgentPromptModels.SkillCalled"/>.</summary>
    public const string SkillCalled = "skill-called";

    /// <summary>Wake-up section with one user message. <see cref="AgentPromptModels.UserMessages"/>.</summary>
    public const string WakeUserMessage = "wake-user-message";

    /// <summary>Wake-up section with several user messages. <see cref="AgentPromptModels.UserMessages"/>.</summary>
    public const string WakeUserMessages = "wake-user-messages";

    /// <summary>Wake-up section: questions of the principal that timed out. <see cref="AgentPromptModels.QuestionsTimedOut"/>.</summary>
    public const string WakeQuestionTimedOut = "wake-question-timed-out";

    /// <summary>One question of <see cref="WakeQuestionTimedOut"/>. <see cref="AgentPromptModels.QuestionTimedOut"/>.</summary>
    public const string WakeQuestionTimedOutItem = "wake-question-timed-out-item";

    /// <summary>What to do when a question got no answer in time. No model.</summary>
    public const string NoAnswerAdvice = "no-answer-advice";

    /// <summary>The input of an agent whose question got no answer in time. <see cref="AgentPromptModels.NoAnswer"/>.</summary>
    public const string AgentNoAnswer = "agent-no-answer";

    /// <summary>Wake-up section: finished processes. <see cref="AgentPromptModels.ItemList"/>.</summary>
    public const string WakeFinished = "wake-finished";

    /// <summary>One process of <see cref="WakeFinished"/>. <see cref="AgentPromptModels.FinishedProcess"/>.</summary>
    public const string WakeFinishedItem = "wake-finished-item";

    /// <summary>Under a finished process the principal already read. <see cref="AgentPromptModels.ProcessReference"/>.</summary>
    public const string WakeFinishedAlreadyRead = "wake-finished-already-read";

    /// <summary>Under a finished process, its result inline. <see cref="AgentPromptModels.ProcessOutcome"/>.</summary>
    public const string WakeFinishedResult = "wake-finished-result";

    /// <summary>Under a failed or cancelled process, its error inline. <see cref="AgentPromptModels.ProcessOutcome"/>.</summary>
    public const string WakeFinishedError = "wake-finished-error";

    /// <summary>Under a finished process, how to read its result. <see cref="AgentPromptModels.ProcessReference"/>.</summary>
    public const string WakeFinishedReference = "wake-finished-reference";

    /// <summary>Wake-up section: questions of agents to the coordinator. <see cref="AgentPromptModels.ItemList"/>.</summary>
    public const string WakeQuestions = "wake-questions";

    /// <summary>One question of <see cref="WakeQuestions"/>. <see cref="AgentPromptModels.AgentQuestion"/>.</summary>
    public const string WakeQuestionItem = "wake-question-item";

    /// <summary>The fragment <c>repeat</c> of a question already offered before. No model.</summary>
    public const string WakeQuestionStillUnanswered = "wake-question-still-unanswered";

    /// <summary>Wake-up section: notes of what the user did. <see cref="AgentPromptModels.ItemList"/>.</summary>
    public const string WakeNotes = "wake-notes";

    /// <summary>Note: the user removed a library agent. <see cref="AgentPromptModels.AgentNote"/>.</summary>
    public const string NoteAgentRemoved = "note-agent-removed";

    /// <summary>Note: the user kept an agent in the library. <see cref="AgentPromptModels.AgentNote"/>.</summary>
    public const string NoteAgentKept = "note-agent-kept";

    /// <summary>Note: the user created a library agent. <see cref="AgentPromptModels.AgentNote"/>.</summary>
    public const string NoteAgentCreatedLibrary = "note-agent-created-library";

    /// <summary>Note: the user created an agent for the conversation. <see cref="AgentPromptModels.AgentNote"/>.</summary>
    public const string NoteAgentCreatedConversation = "note-agent-created-conversation";

    /// <summary>Note: the user launched an agent directly with <c>/name task</c>. <see cref="AgentPromptModels.UserLaunchNote"/>.</summary>
    public const string NoteAgentLaunchedByUser = "note-agent-launched-by-user";

    /// <summary>The input of a finished agent re-activated with a message. <see cref="AgentPromptModels.CoordinatorMessage"/>.</summary>
    public const string CoordinatorMessage = "coordinator-message";

    /// <summary>Messages appended to a tool result while the agent works. <see cref="AgentPromptModels.ItemList"/>.</summary>
    public const string InboxWhileWorking = "inbox-while-working";

    /// <summary>Messages appended to the input of an activation. <see cref="AgentPromptModels.ItemList"/>.</summary>
    public const string InboxAtActivation = "inbox-at-activation";

    /// <summary>What a launched agent receives when the launch has <c>inputs</c>: its task, then them. <see cref="AgentPromptModels.TaskWithInputs"/>.</summary>
    public const string Inputs = "inputs";

    /// <summary>One input of <see cref="Inputs"/>. <see cref="AgentPromptModels.Input"/>.</summary>
    public const string InputsItem = "inputs-item";

    /// <summary>The fragment <c>origin</c> of an input from an earlier flow. No model.</summary>
    public const string InputsEarlierOrigin = "inputs-earlier-origin";

    /// <summary>What ends an agent's turn when it asks. <see cref="AgentPromptModels.AgentQuestionStop"/>.</summary>
    public const string AgentQuestionStop = "agent-question-stop";

    /// <summary>What ends the principal's turn when it asks the user. <see cref="AgentPromptModels.PrincipalQuestion"/>.</summary>
    public const string PrincipalQuestionAsked = "principal-question-asked";

    /// <summary>The options of a question, after it. <see cref="AgentPromptModels.ItemList"/>.</summary>
    public const string QuestionOptions = "question-options";

    /// <summary>The question that asks the user to confirm a plan. <see cref="AgentPromptModels.PlanQuestion"/>.</summary>
    public const string PlanConfirmQuestion = "plan-confirm-question";

    /// <summary>One agent step in the outline of a plan. <see cref="AgentPromptModels.PlanOutlineItem"/>.</summary>
    public const string PlanOutlineItem = "plan-outline-item";

    /// <summary>The fragment <c>parallel</c> of a step that runs at the same time as others. No model.</summary>
    public const string PlanOutlineParallel = "plan-outline-parallel";

    /// <summary>The option that runs a proposed plan (the answer the coordinator recognises). No model.</summary>
    public const string PlanOptionRun = "plan-option-run";

    /// <summary>The option that sends the plan back to the principal to change it. No model.</summary>
    public const string PlanOptionChange = "plan-option-change";

    /// <summary>What ends the principal's turn when it proposes a plan. <see cref="AgentPromptModels.PlanProposed"/>.</summary>
    public const string PlanConfirmAsked = "plan-confirm-asked";

    /// <summary>Note: the user approved a plan, which runs. <see cref="AgentPromptModels.PlanNote"/>.</summary>
    public const string NotePlanApproved = "note-plan-approved";

    /// <summary>Note: the user did not approve a plan; the message that came with it says why. <see cref="AgentPromptModels.PlanNote"/>.</summary>
    public const string NotePlanDeclined = "note-plan-declined";

    /// <summary>The task of an agent step of a plan with a brief. <see cref="AgentPromptModels.PlanBrief"/>.</summary>
    public const string PlanBrief = "plan-brief";

    /// <summary>One result of a plan that ends in several (a parallel block at the end). <see cref="AgentPromptModels.PlanResultItem"/>.</summary>
    public const string PlanResultItem = "plan-result-item";
}

/// <summary>The models the templates of <see cref="AgentPromptNames"/> are rendered with; each property is a placeholder.</summary>
public static class AgentPromptModels
{
    /// <summary>A section whose items were rendered one by one: <c>{{ items }}</c>.</summary>
    public sealed record ItemList(string Items);

    /// <summary><c>{{ request }}</c>: what the user asked with <c>/create-agent</c>.</summary>
    public sealed record CreatorTask(string Request);

    /// <summary><c>{{ skill }}</c>.</summary>
    public sealed record SkillCalled(string Skill);

    /// <summary><c>{{ messages }}</c>: the user messages, separated by a blank line.</summary>
    public sealed record UserMessages(string Messages);

    /// <summary><c>{{ items }}</c> and <c>{{ advice }}</c> (<see cref="AgentPromptNames.NoAnswerAdvice"/>).</summary>
    public sealed record QuestionsTimedOut(string Items, string Advice);

    /// <summary><c>{{ questionId }}</c>, <c>{{ question }}</c>.</summary>
    public sealed record QuestionTimedOut(string QuestionId, string Question);

    /// <summary><c>{{ advice }}</c>.</summary>
    public sealed record NoAnswer(string Advice);

    /// <summary><c>{{ processId }}</c>, <c>{{ agent }}</c>, <c>{{ status }}</c>, <c>{{ task }}</c>.</summary>
    public sealed record FinishedProcess(string ProcessId, string Agent, string Status, string Task);

    /// <summary><c>{{ processId }}</c> and <c>{{ readTool }}</c>.</summary>
    public sealed record ProcessReference(string ProcessId, string ReadTool);

    /// <summary><c>{{ processId }}</c> and <c>{{ text }}</c> (its result or its error).</summary>
    public sealed record ProcessOutcome(string ProcessId, string Text);

    /// <summary>
    /// <c>{{ processId }}</c>, <c>{{ agent }}</c>, <c>{{ questionId }}</c>, <c>{{ repeat }}</c>
    /// (<see cref="AgentPromptNames.WakeQuestionStillUnanswered"/> or empty), <c>{{ question }}</c>, <c>{{ answerTool }}</c>.
    /// </summary>
    public sealed record AgentQuestion(string ProcessId, string Agent, string QuestionId, string Repeat, string Question, string AnswerTool);

    /// <summary><c>{{ agent }}</c>, <c>{{ description }}</c> (empty when it does not apply), <c>{{ launchTool }}</c>.</summary>
    public sealed record AgentNote(string Agent, string Description, string LaunchTool);

    /// <summary><c>{{ agent }}</c>, <c>{{ processId }}</c>, <c>{{ task }}</c>: an agent the user launched with <c>/name task</c>.</summary>
    public sealed record UserLaunchNote(string Agent, string ProcessId, string Task);

    /// <summary><c>{{ message }}</c>.</summary>
    public sealed record CoordinatorMessage(string Message);

    /// <summary><c>{{ task }}</c> (as the principal wrote it), <c>{{ count }}</c> and <c>{{ items }}</c> (each input rendered).</summary>
    public sealed record TaskWithInputs(string Task, int Count, string Items);

    /// <summary>
    /// <c>{{ number }}</c>, <c>{{ count }}</c>, <c>{{ processId }}</c>, <c>{{ agent }}</c>, <c>{{ origin }}</c>
    /// (<see cref="AgentPromptNames.InputsEarlierOrigin"/> or empty), <c>{{ task }}</c>, <c>{{ result }}</c>.
    /// </summary>
    public sealed record Input(int Number, int Count, string ProcessId, string Agent, string Origin, string Task, string Result);

    /// <summary><c>{{ questionId }}</c>, <c>{{ target }}</c> (<c>user</c> or <c>coordinator</c>), <c>{{ question }}</c>, <c>{{ options }}</c>.</summary>
    public sealed record AgentQuestionStop(string QuestionId, string Target, string Question, string Options);

    /// <summary><c>{{ questionId }}</c>, <c>{{ askTool }}</c>, <c>{{ question }}</c>, <c>{{ options }}</c>.</summary>
    public sealed record PrincipalQuestion(string QuestionId, string AskTool, string Question, string Options);

    /// <summary><c>{{ title }}</c> and <c>{{ steps }}</c> (the outline, each agent step rendered with <see cref="AgentPromptNames.PlanOutlineItem"/>).</summary>
    public sealed record PlanQuestion(string Title, string Steps);

    /// <summary>
    /// <c>{{ number }}</c> (its place: <c>2</c>, or <c>1a</c>, <c>1b</c> for the branches of a parallel block),
    /// <c>{{ agent }}</c>, <c>{{ parallel }}</c> (<see cref="AgentPromptNames.PlanOutlineParallel"/> or empty), <c>{{ task }}</c>.
    /// </summary>
    public sealed record PlanOutlineItem(string Number, string Agent, string Parallel, string Task);

    /// <summary>
    /// <c>{{ processId }}</c> (the plan's), <c>{{ questionId }}</c>, <c>{{ runOption }}</c>, <c>{{ question }}</c>,
    /// <c>{{ options }}</c> (<see cref="AgentPromptNames.QuestionOptions"/>).
    /// </summary>
    public sealed record PlanProposed(string ProcessId, string QuestionId, string RunOption, string Question, string Options);

    /// <summary><c>{{ processId }}</c>, <c>{{ title }}</c> and <c>{{ runTool }}</c>.</summary>
    public sealed record PlanNote(string ProcessId, string Title, string RunTool);

    /// <summary><c>{{ brief }}</c> and <c>{{ task }}</c>.</summary>
    public sealed record PlanBrief(string Brief, string Task);

    /// <summary><c>{{ stepId }}</c>, <c>{{ processId }}</c>, <c>{{ agent }}</c>, <c>{{ result }}</c>.</summary>
    public sealed record PlanResultItem(string StepId, string ProcessId, string Agent, string Result);

    /// <summary>A model of the kind <paramref name="name"/> is rendered with, filled with sample values; an empty object for a template with none.</summary>
    public static object SampleFor(string name) => name switch
    {
        AgentPromptNames.CreatorTaskLibrary or AgentPromptNames.CreatorTaskConversation => new CreatorTask("x"),
        AgentPromptNames.SkillCalled => new SkillCalled("x"),
        AgentPromptNames.WakeUserMessage or AgentPromptNames.WakeUserMessages => new UserMessages("x"),
        AgentPromptNames.WakeQuestionTimedOut => new QuestionsTimedOut("x", "x"),
        AgentPromptNames.WakeQuestionTimedOutItem => new QuestionTimedOut("x", "x"),
        AgentPromptNames.AgentNoAnswer => new NoAnswer("x"),
        AgentPromptNames.WakeFinished or AgentPromptNames.WakeQuestions or AgentPromptNames.WakeNotes
            or AgentPromptNames.InboxWhileWorking or AgentPromptNames.InboxAtActivation or AgentPromptNames.QuestionOptions => new ItemList("x"),
        AgentPromptNames.WakeFinishedItem => new FinishedProcess("x", "x", "x", "x"),
        AgentPromptNames.WakeFinishedAlreadyRead or AgentPromptNames.WakeFinishedReference => new ProcessReference("x", "x"),
        AgentPromptNames.WakeFinishedResult or AgentPromptNames.WakeFinishedError => new ProcessOutcome("x", "x"),
        AgentPromptNames.WakeQuestionItem => new AgentQuestion("x", "x", "x", "x", "x", "x"),
        AgentPromptNames.NoteAgentRemoved or AgentPromptNames.NoteAgentKept
            or AgentPromptNames.NoteAgentCreatedLibrary or AgentPromptNames.NoteAgentCreatedConversation => new AgentNote("x", "x", "x"),
        AgentPromptNames.NoteAgentLaunchedByUser => new UserLaunchNote("x", "x", "x"),
        AgentPromptNames.CoordinatorMessage => new CoordinatorMessage("x"),
        AgentPromptNames.Inputs => new TaskWithInputs("x", 1, "x"),
        AgentPromptNames.InputsItem => new Input(1, 1, "x", "x", "x", "x", "x"),
        AgentPromptNames.AgentQuestionStop => new AgentQuestionStop("x", "x", "x", "x"),
        AgentPromptNames.PrincipalQuestionAsked => new PrincipalQuestion("x", "x", "x", "x"),
        AgentPromptNames.PlanConfirmQuestion => new PlanQuestion("x", "x"),
        AgentPromptNames.PlanOutlineItem => new PlanOutlineItem("x", "x", "x", "x"),
        AgentPromptNames.PlanConfirmAsked => new PlanProposed("x", "x", "x", "x", "x"),
        AgentPromptNames.NotePlanApproved or AgentPromptNames.NotePlanDeclined => new PlanNote("x", "x", "x"),
        AgentPromptNames.PlanBrief => new PlanBrief("x", "x"),
        AgentPromptNames.PlanResultItem => new PlanResultItem("x", "x", "x", "x"),
        _ => new { }
    };
}
