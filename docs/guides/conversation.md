# Conversation

## Overview

`ConversationContext` manages message history for LLM interactions with features like bookmarks and sliding windows.

<!-- snippet-context: conv
ConversationContext conversation = null!;
-->

## Creating a Conversation

<!-- snippet: context
IServiceProvider services = null!;
ILoggerFactory loggerFactory = null!;
-->
```csharp
// Via DI (recommended)
var conversation = services.GetRequiredService<ConversationContext>();

// Manual creation
var manual = new ConversationContext(
    maxTokens: 4000,
    tokenCounter: text => text.Length / 4,   // Approximate
    logger: loggerFactory.CreateLogger<ConversationContext>()
);
```

The DI registration is **transient** and pre-configured with the `AITaskAgent:Conversation` section
(`config.Conversation`): `MaxTokens` plus `ConversationOptions`, so `KeepFirstNMessages` and
`UseBookmarks` are respected, with the registered `ILlmService.EstimateTokenCount` as the token
counter (falling back to `NullLlmService` when no provider is registered). The conversation of a
context built by `LlmPipelineContextFactory` (the pipeline's default context, `Create()`, and a new
conversation from `CreateForConversationAsync`) is built the same way. That limit is only the default of `GetRecentMessages` and `GetMessagesWithSlidingWindow`
when they are called without one: the requests of LLM steps use `SlidingWindowMaxTokens`. A context
you construct by hand without the `conversationOptions` argument keeps the defaults (2 and `true`).

To persist and reload conversations between runs, see [Conversation storage](conversation-storage.md)
(`IConversationStorage`).

## Adding Messages

<!-- snippet: with conv -->
```csharp
// User message
conversation.AddUserMessage("What is the weather?");

// Assistant response
conversation.AddAssistantMessage("The weather is sunny.");

// System message
conversation.AddSystemMessage("You are a helpful assistant.");

// Tool response
conversation.AddToolMessage(toolCallId: "call_123", content: "25°C");

// With tool calls
conversation.AddAssistantMessageWithToolCalls(new[] {
    new ToolCall { Id = "call_123", Name = "weather", Arguments = "{}" }
});

// User message with images or PDFs (a null or empty list is the same as the plain overload)
conversation.AddUserMessage("What does this chart show?",
    [MessageAttachment.FromBytes(AttachmentKind.Image, "image/png", File.ReadAllBytes("chart.png"), "chart.png")]);

// Any message, with full control over its fields
conversation.AddMessage(new Message { Role = "user", Content = "Hello" });

// Replace one message in place (e.g. swap a consumed tool result for a summary)
conversation.ReplaceMessage(index: 3, new Message { Role = "tool", ToolCallId = "call_123", Content = "(summarized)" });
```

`ReplaceMessage` keeps the message count and the bookmarks unchanged and throws
`ArgumentOutOfRangeException` for an index outside the history. Which providers accept attachments,
and how they weigh in the token budget, is covered in [Attachments](attachments.md).

## Metadata

`ConversationContext.Metadata` (`Dictionary<string, object?>`) travels with the conversation in every
request, so providers read per-conversation switches from it. The Gemini service reads
`Gemini.CachedContentName`, `Gemini.EnableGoogleSearch`, `Gemini.IncludeThoughts` and
`Gemini.ThinkingBudget` (see the [Gemini README](../../GeminiLlmService/README.md)); the claude-code
service keeps its session state there. `Clone()` copies the dictionary (a shallow copy: the values are
shared).

<!-- snippet: with conv -->
```csharp
conversation.Metadata["Gemini.EnableGoogleSearch"] = true;
```

## Bookmarks

Save and restore conversation state for retry scenarios:

<!-- snippet: with conv -->
<!-- snippet: context
bool validated = false;
string originalPrompt = "", correctedResponse = "";
-->
```csharp
// Create bookmark before LLM call
var bookmark = conversation.CreateBookmark();

// ... LLM interaction ...

if (!validated)
{
    // Restore to bookmark (removes all messages after)
    conversation.RestoreBookmark(bookmark);
    
    // Add clean messages
    conversation.AddUserMessage(originalPrompt);
    conversation.AddAssistantMessage(correctedResponse);
}
```

## Sliding Window

Manage context size by keeping recent messages:

![The window keeps the first N messages and the most recent that fit, dropping the middle](../assets/images/sliding-window-shape.png)

<!-- Source: docs/assets/diagrams/sliding-window-shape.excalidraw -->

The first N messages are charged against `maxTokens` too, and the backwards walk stops at the
first message that does not fit — it does not skip it and keep looking for a smaller one. Three
rules keep the request valid even over budget: the tool results that directly follow the head travel
with it; the last group (the last message, plus the assistant tool-call message it answers when it
is a tool result) is always sent; and a leading tool result whose assistant tool-call message was
cut is dropped too. Tool-call names and arguments count towards the token estimate.

<!-- snippet: with conv -->
```csharp
// Get messages with sliding window
var messages = conversation.GetMessagesForRequest(
    maxTokens: 8192,
    fromBookmark: null,      // when set (and UseBookmarks is on), returns only the messages after that bookmark
    useSlidingWindow: true   // false: the whole history, maxTokens ignored
);

// Keeps first N messages (ConversationOptions.KeepFirstNMessages) + recent messages
var windowed = conversation.History.GetMessagesWithSlidingWindow(
    keepFirstN: 2,
    maxTokens: 8192
);
```

## Tool result retention

A stateful LLM step (one that writes to the shared conversation) rewrites its turn when it finishes: it rewinds to the bookmark it took at the start and writes the canonical pair, the user message and the final answer. What it keeps of the tool calls and results of that turn is `ConversationOptions.ToolResultRetention`, independent of `UseSlidingWindow` (which still decides which messages a request sends):

| Value | After the turn |
|---|---|
| `Discard` (default) | Only [user / assistant]: the tool traffic is dropped, as before this option existed. |
| `Summarize` | [user / assistant with its tool calls / tool result → summary / … / final answer]. Each result is replaced in place (`ConversationContext.ReplaceMessage`) by the summary of the tool that produced it. |
| `Full` | The same shape with the complete results. |

Inside the tool loop the model always sees the complete results; the retention applies only once the turn has its final answer, and only on success (an error rewinds as always, a suspended turn keeps its traffic for the resume). The kept traffic preserves the pairing providers require: every assistant message with tool calls is followed by the results of those calls with their `tool_call_id`; calls that got no result and the messages added inside the turn (retry feedback, the final-answer prompt) are left out. Bookmarks taken before the turn keep their position. A summarized message carries `Metadata["toolResultSummarized"] = true` and no `Native` object.

The summary comes from the tool, without an LLM: `LlmTool.SummarizeResult(argumentsJson, result)`, whose default (`LlmTool.DefaultResultSummary`) is `[tool result summarized] name(arguments) → N chars: start…` with the arguments and the start bounded. A tool overrides it to say what matters of its result in one line (ids, counts, the state it read); a tool that implements `ITool` directly gets the default. A summary that throws is replaced by the default one with a warning.

Set it for every step with `AITaskAgent:Conversation:ToolResultRetention` (`"Summarize"`) or for one step:

<!-- snippet: context
LlmAgent agent = null!;
-->
```csharp
var step = new TemplateLlmStep<LlmStringStepResult, LlmStringStepResult>("Chat", agent) { ToolResultRetention = ToolResultRetention.Summarize }; // per step; null takes the option
```

Summarized results are a record of what was read, not a fresh copy: a later turn that needs the data again should call the tool again.

## MessageHistory

Low-level access to message management:

<!-- snippet: with conv -->
```csharp
// Add message
conversation.History.AddMessage(new Message
{
    Role = "user",
    Content = "Hello"
});

// Get all messages
var all = conversation.History.Messages;

// Get recent messages
var recent = conversation.History.GetRecentMessages(maxTokens: 4000);

// Clone history
var clone = conversation.Clone();
```

## PipelineContext Integration

Conversation is part of `LlmPipelineContext` (`AITaskAgent.LLM.Conversation.Context`), the context LLM steps require; the base
`PipelineContext` has no conversation:

<!-- snippet: with conv -->
```csharp
var context = LlmPipelineContextFactory.Create(conversation);

// Access conversation
context.Conversation.AddUserMessage("Query");

// Clone for parallel branches
var branchContext = context.CloneForBranch();
// Each branch gets isolated conversation copy
```

To continue a stored conversation, build the context from the registered `IConversationStorage`:

<!-- snippet: context
IServiceProvider serviceProvider = null!;
string conversationId = "";
-->
```csharp
var context = await LlmPipelineContextFactory.CreateForConversationAsync(serviceProvider, conversationId);
// ... run the pipeline with context ...
```

When the storage does not know the id, the context starts with a new, empty conversation with that
id. Saving `context.Conversation` back when the run ends is up to you; see
[Conversation storage](conversation-storage.md).

## Token Counting

<!-- snippet: context
ILlmService llmService = null!;
-->
```csharp
// Custom token counter
var conversation = new ConversationContext(
    maxTokens: 4000,
    tokenCounter: llmService.EstimateTokenCount
);

// Check token usage
var totalTokens = conversation.History.GetTotalTokenCount();
```

## See also

- [Conversation storage](conversation-storage.md)
- [Attachments](attachments.md)
- [LLM Steps](llm-steps.md): how a step bookmarks, retries and rewrites its turn
