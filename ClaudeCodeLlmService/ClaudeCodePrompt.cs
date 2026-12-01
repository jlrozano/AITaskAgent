using System.Text;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Support;

namespace AITaskAgent.ClaudeCode;

/// <summary>
/// Maps a <see cref="LlmRequest"/> to what Claude Code receives: the system prompt (a file or the head of the prompt)
/// and one prompt on stdin. <c>claude -p</c> takes a single user prompt, so the whole conversation travels in every call
/// (the new messages only, when a session by conversation is resumed): a lone user message goes as it is (the usual stateless step), a longer history
/// goes as a labelled transcript. Attachments are not in the prompt: each one is a file and the prompt names it (<see cref="ClaudeCodeAttachmentPlan"/>).
/// </summary>
internal static class ClaudeCodePrompt
{
    internal const string JsonInstruction =
        "Respond with one single valid JSON object and nothing else: no prose before or after it and no code fences.";

    internal const string TranscriptHeader =
        "The conversation so far follows, oldest first, each turn under its role label. " +
        "Write only the next assistant turn, without a role label.";

    internal const string DefaultSystemPrompt = "You are a careful assistant. Follow the user's instructions exactly.";

    // Turns: the history without system messages that Prompt was rendered from (what a session by conversation fingerprints).
    // Attachments: where the files of the attachments of the turns go and what the prompt says about them (null: none, or the conversation has none).
    internal sealed record Built(string System, string Prompt, bool HadFrameworkTools, IReadOnlyList<Message>? Turns = null, ClaudeCodeAttachmentPlan? Attachments = null);

    /// <exception cref="NotSupportedException">The conversation carries an attachment that cannot be given to Claude Code (see <see cref="ClaudeCodeAttachmentPlan.Create"/>), or <see cref="AttachmentsMode.Reject"/> is set.</exception>
    public static Built Build(LlmRequest request, ClaudeCodeSettings? settings = null)
    {
        var tags = settings?.ToolMode == ToolMode.Tags;
        var history = request.Conversation.GetMessagesForRequest(
            maxTokens: request.SlidingWindowMaxTokens,
            useSlidingWindow: request.UseSlidingWindow);

        var systemParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
            systemParts.Add(request.SystemPrompt.Trim());

        var turns = new List<Message>();
        foreach (var message in history)
        {
            if (message.Attachments is { Count: > 0 } && settings?.Attachments == AttachmentsMode.Reject)
                throw new NotSupportedException(
                    $"The claude-code provider does not carry attachments (images, PDF) with {ClaudeCodeSettings.AttachmentsKey} {nameof(AttachmentsMode.Reject)}: the prompt goes as text over stdin. " +
                    "Put the content in the text, set the option to Files or use another provider for this step.");

            if (message.Role == LlmConstants.MessageRoles.System)
            {
                if (!string.IsNullOrWhiteSpace(message.Content)
                    && !systemParts.Any(p => string.Equals(p, message.Content.Trim(), StringComparison.Ordinal)))
                    systemParts.Add(message.Content.Trim());
            }
            else
            {
                turns.Add(message);
            }
        }

        if (request.ResponseFormat is { Type: ResponseFormatType.JsonObject } format)
        {
            var instruction = JsonInstruction;
            if (format.JsonSchema != null)
                instruction += "\nIt must conform to this JSON Schema:\n" + format.JsonSchema.ToJson();
            systemParts.Add(instruction);
        }

        var framework = request.Tools is { Count: > 0 };
        if (settings?.ToolMode == ToolMode.Tags && framework)
            systemParts.Add(ClaudeCodeToolTags.Catalog(request.Tools!));

        var system = systemParts.Count > 0? string.Join("\n\n", systemParts) : DefaultSystemPrompt;
        var attachments = ClaudeCodeAttachmentPlan.Create(turns, settings);
        return new Built(system, RenderPrompt(turns, settings?.ToolMode == ToolMode.Tags, plan: attachments), framework, turns, attachments);
    }

    /// <summary>
    /// The prompt of a second try: the same conversation (written as a transcript if it was a lone user message), the reply that could not be read as
    /// an assistant turn, and the note that says what was wrong.
    /// </summary>
    internal static string WithRejectedTurn(string prompt, string rejectedReply, string note)
    {
        var transcript = prompt.StartsWith(TranscriptHeader, StringComparison.Ordinal)
            ? prompt.TrimEnd()
            : TranscriptHeader + "\n\n[user]\n" + prompt.TrimEnd();
        return transcript + "\n\n[assistant]\n" + rejectedReply.Trim() + "\n" + note + "\n";
    }

    /// <param name="turns">The messages to write.</param>
    /// <param name="tags">Tool calls as tags (<see cref="ToolMode.Tags"/>).</param>
    /// <param name="context">The whole history when <paramref name="turns"/> is only its tail (a resumed session): the calls a result answers are looked up there.</param>
    /// <param name="plan">Where the attachments of the user messages are saved: each message is followed by one line per attachment.</param>
    internal static string RenderPrompt(IReadOnlyList<Message> turns, bool tags = false, IReadOnlyList<Message>? context = null, ClaudeCodeAttachmentPlan? plan = null)
    {
        if (turns.Count == 1 && turns[0].Role == LlmConstants.MessageRoles.User)
            return (turns[0].Content ?? "") + plan?.Announce(turns[0]);

        // With tags a result is labelled with the tool of the call it answers (the history keeps only the call id on the result).
        var toolNameById = tags
            ? (context ?? turns).SelectMany(t => t.ToolCalls ?? []).GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First().Name)
            : [];

        var text = new StringBuilder(TranscriptHeader).Append("\n\n");
        foreach (var message in turns)
        {
            switch (message.Role)
            {
                case LlmConstants.MessageRoles.Assistant:
                    text.Append("[assistant]\n");
                    if (!string.IsNullOrEmpty(message.Content))
                        text.Append(message.Content).Append('\n');
                    foreach (var call in message.ToolCalls ?? [])
                    {
                        if (tags)
                            text.Append(ClaudeCodeToolTags.Render(call)).Append('\n');
                        else
                            text.Append("[assistant tool call: ").Append(call.Name).Append('(').Append(call.Arguments).Append(")]\n");
                    }
                    break;
                case LlmConstants.MessageRoles.Tool:
                    var toolName = message.Name is { Length: > 0 } n ? n : message.ToolCallId is { } id && toolNameById.TryGetValue(id, out var byId) ? byId : null;
                    text.Append("[tool result").Append(toolName != null ? $": {toolName}" : "").Append("]\n").Append(message.Content ?? "").Append('\n');
                    break;
                default:
                    text.Append("[user]\n").Append(message.Content ?? "").Append(plan?.Announce(message)).Append('\n');
                    break;
            }

            text.Append('\n');
        }

        return text.ToString().TrimEnd() + "\n";
    }
}
