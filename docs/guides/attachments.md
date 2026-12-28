# Attachments

## Overview

A user message can carry binary attachments: images and PDF documents. They travel inside the
conversation as `MessageAttachment` records, and each provider service turns them into its own wire
format (an image part, an inline blob, a file on disk). The framework has no step-level attachment
property: you add attachments to the conversation as part of a user message.

Use attachments when the model has to look at the content itself (a screenshot, a scanned page, a
chart). When you already have the text of a document, sending it as text is cheaper and works with
every provider.

## Types

Both types live in `AITaskAgent.LLM.Models` (package `AITaskAgent.Extensions.Llm`).

<!-- snippet: signatures -->
```csharp
// Shape only (abridged: bodies, constants and attributes left out), not compilable as written.
public enum AttachmentKind { Image, Pdf }

public sealed record MessageAttachment
{
    public required AttachmentKind Kind { get; init; }
    public required string MediaType { get; init; }    // image/png, image/jpeg, image/webp, image/gif, application/pdf
    public required string DataBase64 { get; init; }   // base64, without a "data:" prefix
    public string? Name { get; init; }                 // optional file name (sent as filename for PDFs)

    public static MessageAttachment FromBytes(AttachmentKind kind, string mediaType, ReadOnlyMemory<byte> data, string? name = null);
    public static MessageAttachment FromBinaryData(AttachmentKind kind, string mediaType, BinaryData data, string? name = null);

    public BinaryData Data { get; }            // decoded content
    public string DataUrl { get; }             // data:{MediaType};base64,{DataBase64}
    public long ApproximateSizeBytes { get; }
    public int EstimateTokens();
}
```

`Message.Attachments` (`IReadOnlyList<MessageAttachment>?`) is `null` for a message without
attachments.

## Attaching to a message

```csharp
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;

var conversation = new ConversationContext();
var image = MessageAttachment.FromBytes(
    AttachmentKind.Image, "image/png", await File.ReadAllBytesAsync("invoice.png"), "invoice.png");

conversation.AddUserMessage("This is the invoice the customer sent.", [image]);
```

`AddUserMessage(content, attachments)` with a `null` or empty list behaves like
`AddUserMessage(content)`. You can also build the `Message` yourself and add it with
`conversation.AddMessage(...)`; attach to **user** messages only (see the provider table below).

### Using attachments with an LLM step

An LLM step always adds its own user message (its `Prompt`, or the rendered template) and has no
attachment property. There are two ways to get an attachment in front of the model:

1. **In the shared conversation (kept).** Add the user message with the attachment to the context's
   conversation before the step runs. The step's own prompt follows it as another user message, so
   phrase the prompt as the question about the attachment. The attachment stays in the history and is
   sent again with every later request of that conversation, until the sliding window drops it.

   ```csharp
   using AITaskAgent.LLM.Configuration;
   using AITaskAgent.LLM.Conversation.Context;
   using AITaskAgent.LLM.Models;
   using AITaskAgent.LLM.Results;
   using AITaskAgent.LLM.Steps;

   // agent: the LlmAgent the step runs as (see Configuration); image: the attachment built above.
   static (LlmPipelineContext Context, BaseLlmStep<LlmStringStepResult, LlmStringStepResult> Step) ReadInvoice(
       ConversationContext conversation, LlmAgent agent, MessageAttachment image)
   {
       var context = LlmPipelineContextFactory.Create(conversation);
       context.Conversation.AddUserMessage("Invoice received from the customer.", [image]);

       var step = new BaseLlmStep<LlmStringStepResult, LlmStringStepResult>(
           "ReadInvoice", agent, "Extract the invoice number, date and total from the attached image.");
       return (context, step);
   }
   ```

   A step that runs on a fresh conversation (`StatelessTemplateLlmStep`, a `YamlLlmStep` with
   `useConversationHistory: false`, or `SelectConversation` setting `UseHistory = false`) does not see
   attachments added to the shared history.

2. **For one turn only.** Add the attachment from the step's `OnConversationCreated` hook. It fires
   after the turn's bookmark is created and before the step adds its prompt, so the attachment is sent
   with the request (and with the retries of that turn). When the step finishes it rewinds to the
   bookmark and writes the canonical user/assistant pair, so the attachment does not remain in the
   history.

   ```csharp
   using AITaskAgent.LLM.Models;
   using AITaskAgent.LLM.Steps;

   static void AttachForOneTurn(BaseLlmStep step, MessageAttachment image) =>
       step.Hooks = new LlmStepHooks
       {
           OnConversationCreated = args =>
           {
               args.Conversation.AddUserMessage("Invoice received from the customer.", [image]);
               return Task.CompletedTask;
           }
       };
   ```

   The hook also fires again when a provider fallback restarts the turn; the fallback rewinds the
   conversation to the bookmark first, so the attachment is not duplicated.

## Provider support

| Provider service (`Name`) | Images | PDF | How they are sent |
|---------------------------|--------|-----|-------------------|
| `openai`, `azure-openai`, `openrouter` (chat completions) | Yes | **No** | `image_url` content parts with a data URL (`detail: auto`). A PDF fails the call with a `NotSupportedException` (not retried) |
| `openai-responses`, `azure-openai-responses` (Responses API) | Yes | Yes | `input_image` / `input_file` parts with a data URL; a PDF without `Name` is sent as `document.pdf` |
| `ollama` (native API) | Yes | **No** | Base64 strings in the message's `images` array. A PDF fails the call with a `NotSupportedException` (not retried) |
| `gemini` | Yes | Yes | Inline data parts (`InlineData` with the attachment's `MediaType`) |
| `claude-code` | Yes | Yes | Written as temporary files that the model opens with Claude Code's `Read` tool (default `Attachments: Files`); see the [claude-code README](../../ClaudeCodeLlmService/README.md) |
| `copilot-cli` | **No** | **No** | Not sent: the prompt carries only the text of the messages, and attachments are dropped with a warning in the log, not an error |

Notes per provider:

- **OpenAI-compatible and Ollama** only convert attachments on `user` messages; on any other role they
  are not sent.
- **Whether a model accepts images** is the model's business: the services send them whenever the
  message has them. A text-only model behind an OpenAI-compatible endpoint answers with the provider's
  own error.
- **claude-code** accepts images (png, jpeg, webp, gif), PDF, `application/json` and `text/*` media types. An attachment on an
  assistant or tool message, an unsupported media type, or one over `MaxAttachmentBytes` (default 20 MiB,
  decoded) fails the call with `NotSupportedException`; the attachments of a `system` message are dropped
  (only its text is sent). With `Attachments: Reject` any attachment fails the call. The temporary folder is deleted after the call.
- **Gemini** passes the media type through unchanged; the framework does not check it. It sends the
  attachments of a message whatever its role.

## Token budget

Attachments count against the conversation's sliding window with a fixed estimate, not by the length
of their base64 text:

| Kind | Estimate |
|------|----------|
| Image | `MessageAttachment.EstimatedTokensPerImage` = 1,000 tokens |
| PDF | `EstimatedTokensPerPdfPage` = 1,500 tokens per estimated page; pages = decoded bytes / `BytesPerEstimatedPdfPage` (50,000), minimum 1 |

This is only the framework's estimate for trimming the history. What the provider bills is reported in
the usage of the response.

## Logging and storage

- The base64 content is kept out of logs: `MessageAttachment.ToString()` prints kind, media type,
  name and size only, and the OpenAI-family, Ollama and Gemini services replace base64 payloads in
  their trace request logs with their length. If you write a provider service, do the same before logging a
  request body.
- Attachments are part of the `Message`, so a stored conversation keeps them: the YAML storage writes
  kind, media type, name and base64 explicitly. Expect large conversation files when you store images.
- The JSON view of messages that hooks receive (`ConfigureRequest`, `SelectConversation`) lists role,
  content, name, tool call id and tool calls; it does not include attachments.

## Pitfalls

- A PDF through chat completions or Ollama fails the call, without retries: the same request would fail
  again. Use a Responses or Gemini provider for PDFs, or send the text.
- An attachment added to the shared conversation is re-sent with every later request until the sliding
  window drops it (never, when it is among the first `KeepFirstNMessages` messages, which the window
  always keeps), and it is billed each time. Prefer the one-turn pattern when the model only needs it
  once.
- The token estimate is coarse; with a tight `AITaskAgent:Conversation:SlidingWindowMaxTokens` the
  window can drop an image earlier or later than you expect.

## See also

- [Conversation](conversation.md)
- [LLM Steps](llm-steps.md) (hooks)
- [Conversation storage](conversation-storage.md)
- [Custom LLM Providers](../extensibility/custom-llm-providers.md)
- Provider READMEs: [OpenAI-compatible](../../OpenAILLmService/README.md), [Ollama](../../OllamaLlmService/README.md), [Gemini](../../GeminiLlmService/README.md), [claude-code](../../ClaudeCodeLlmService/README.md)
