# Conversation

## Overview

`ConversationContext` manages message history for LLM interactions with features like bookmarks and sliding windows.

## Creating a Conversation

```csharp
// Via DI (recommended)
var conversation = services.GetRequiredService<ConversationContext>();

// Manual creation
var conversation = new ConversationContext(
    maxTokens: 4000,
    tokenCounter: text => text.Length / 4,   // Approximate
    logger: loggerFactory.CreateLogger<ConversationContext>()
);
```

The DI registration is **transient** and pre-configured with the `AITaskAgent:Conversation` section
(`config.Conversation`): `MaxTokens` plus `ConversationOptions`, so `KeepFirstNMessages` and
`UseBookmarks` are respected, with the registered `ILlmService.EstimateTokenCount` as the token
counter (falling back to `NullLlmService` when no provider is registered). The 4000 limit is only
the fallback of `LlmPipelineContextFactory` when no `AITaskAgentOptions` is available. A context
you construct by hand without the `conversationOptions` argument keeps the defaults (2 and `true`).

To persist and reload conversations between runs, see [Conversation storage](conversation-storage.md)
(`IConversationStorage`).

## Adding Messages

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

```csharp
conversation.Metadata["Gemini.EnableGoogleSearch"] = true;
```

## Bookmarks

Save and restore conversation state for retry scenarios:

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

```csharp
// Get messages with sliding window
var messages = conversation.GetMessagesForRequest(
    maxTokens: 8192,
    fromBookmark: null,      // when set (and UseBookmarks is on), returns only the messages after that bookmark
    useSlidingWindow: true   // false: the whole history, maxTokens ignored
);

// Keeps first N messages (ConversationOptions.KeepFirstNMessages) + recent messages
var messages = conversation.History.GetMessagesWithSlidingWindow(
    keepFirstN: 2,
    maxTokens: 8192
);
```

## MessageHistory

Low-level access to message management:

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

```csharp
var context = LlmPipelineContextFactory.Create(conversation);

// Access conversation
context.Conversation.AddUserMessage("Query");

// Clone for parallel branches
var branchContext = context.CloneForBranch();
// Each branch gets isolated conversation copy
```

To continue a stored conversation, build the context from the registered `IConversationStorage`:

```csharp
var context = await LlmPipelineContextFactory.CreateForConversationAsync(serviceProvider, conversationId);
// ... run the pipeline with context ...
```

When the storage does not know the id, the context starts with a new, empty conversation with that
id. Saving `context.Conversation` back when the run ends is up to you; see
[Conversation storage](conversation-storage.md).

## Token Counting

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
