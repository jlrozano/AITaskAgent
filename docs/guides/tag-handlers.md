# Tag Handlers

## Overview

A tag handler gives an LLM step an **in-text action**: the model types a tag such as
`<write_file path="notes.md">…</write_file>` in its reply, and the framework runs a handler with the
tag's attributes and body. The body never reaches the user or the conversation history: it is replaced
by a short placeholder that the handler returns (for example `[write_file: notes.md (1.2 KB)]`).

Use a tag instead of a [tool](tools.md) when the payload is long free text that the model writes better
inline than as an escaped JSON argument (a file, a note, a document), or when the provider does not run
the framework's tools. Use a tool when the model needs a result back before it continues: a tag returns
nothing to the model except its placeholder.

The types live in `AITaskAgent.LLM.Streaming` (package `AITaskAgent.Extensions.Llm`).

| Type | Role |
|------|------|
| `ITagHandler` | Contract: tag name, instructions for the model, and the action for one complete tag |
| `TagHandlerBase` | Base class that times the action and emits `TagCompletedEvent` |
| `ITagProgressAware` | Optional: tells the tool-loop repeat detector that a run added nothing new |
| `StreamingTagParser` | The scanner the LLM step runs over every response; you do not call it yourself |

## The contract

```csharp
public interface ITagHandler
{
    string TagName { get; }          // without angle brackets, e.g. "write_file"
    string GetInstructions();        // injected into the system prompt

    Task<string?> OnCompleteTagAsync(
        Dictionary<string, string> attributes,   // parsed from the opening tag
        string content,                          // the body
        PipelineContext context,                 // context of the step that received the response
        CancellationToken cancellationToken);
}
```

`OnCompleteTagAsync` is called **once per closed tag, with the complete body**. A handler never sees a
partial tag. The returned string replaces the tag both on screen and in the conversation history;
`null` is treated as an empty string. Because the placeholder is the only record of the action that
the model sees later, make it say what was done (path and size of a written file, the title of a saved
note), not just repeat a summary: a model that cannot tell from its history that an action completed
tends to do it again.

## Writing a handler

Derive from `TagHandlerBase` rather than implementing `ITagHandler` directly. The base class
implements `OnCompleteTagAsync` as a template method: it calls your `InternalOnCompleteTagAsync`,
measures it, logs the outcome and emits a `TagCompletedEvent` whether the action succeeded or threw.
To report a failure, throw.

<!-- snippet: name note-handler -->
```csharp
using System.Collections.Concurrent;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Streaming;
using AITaskAgent.Observability.Events;
using Microsoft.Extensions.Logging;

public sealed class NoteTagHandler(ILogger<NoteTagHandler> logger) : TagHandlerBase, ITagProgressAware
{
    private readonly ConcurrentDictionary<string, string> _notes = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, string> Notes => _notes;

    public override string TagName => "note";

    protected override ILogger Logger => logger;

    public override string GetInstructions() => """
        ### Tag: note
        Saves a note under a title. It is NOT a tool: type the tag literally in your reply.
        <note title="short title">
        the note text
        </note>
        Attributes go in double quotes. After the closing tag, say in one sentence what you noted.
        """;

    protected override Task<string?> InternalOnCompleteTagAsync(
        Dictionary<string, string> attributes,
        string content,
        PipelineContext context,
        CancellationToken cancellationToken)
    {
        if (!attributes.TryGetValue("title", out var title) || string.IsNullOrWhiteSpace(title))
            throw new InvalidOperationException("note tag requires a 'title' attribute");

        _notes[title] = content;
        return Task.FromResult<string?>($"[note saved: {title} ({content.Length} chars)]");
    }

    // Writing the same note again is not progress for the repeat detector.
    public bool CountsAsProgress(Dictionary<string, string> attributes, string content, PipelineContext context) =>
        !(attributes.TryGetValue("title", out var title)
          && _notes.TryGetValue(title, out var existing)
          && existing == content);

    // Adds handler-specific data to the completed event; placeholder is null when the action failed.
    protected override TagCompletedEvent EnrichCompletedEvent(
        TagCompletedEvent baseEvent, Dictionary<string, string> attributes, string content, string? placeholder) =>
        baseEvent with { AdditionalData = new() { ["title"] = attributes.GetValueOrDefault("title") ?? "unknown" } };
}
```

A handler instance is a live object that the step reuses for every response it receives, including
responses of concurrent runs that share the step. Keep it thread-safe, and keep per-run state in the
`PipelineContext` rather than in fields when runs must not see each other's data.

## Registering handlers

Handlers are registered per step through `BaseLlmStep.TagHandlers` (`List<ITagHandler>`, settable in
an object initializer):

<!-- snippet: with note-handler -->
<!-- snippet: context
ILoggerFactory loggerFactory = null!;
LlmAgent agent = null!;
-->
```csharp
var notes = new NoteTagHandler(loggerFactory.CreateLogger<NoteTagHandler>());

var step = new BaseLlmStep<LlmStringStepResult, LlmStringStepResult>(
    "Researcher", agent, "Research the topic the user asked about and keep notes.")
{
    TagHandlers = [notes]
};
```

There is no global registry and no DI registration: a handler only exists for the steps whose
`TagHandlers` list contains it. `YamlLlmStep` does not expose `TagHandlers` to YAML (handlers are live
objects), so tags are configured from C#.

## Lifecycle

1. **System prompt.** When `TagHandlers` is not empty, the step appends a section
   `## IN-TEXT ACTION TAGS (NOT TOOLS)` to the system prompt (after the tool guidelines and the skills
   section): a short
   explanation that tags are typed, not called, followed by each handler's `GetInstructions()`. The
   `BuildSystemMessage` hook runs before this, so it does not see that section.
2. **Opening tag.** The scanner reads the response as it arrives. As soon as it recognizes the opening
   tag of a registered handler it emits a `TagStartedEvent` (with the parsed attributes), before the
   body has arrived. Nothing is created or written at this point.
3. **Body.** While the tag is open nothing is emitted: in streaming the body is held back, so the user
   never sees it.
4. **Closing tag.** The handler runs once with the complete body; its placeholder is emitted where the
   tag closed. `TagHandlerBase` emits `TagCompletedEvent` (`Success`, `Duration`, `ErrorMessage`,
   `AdditionalData`).
5. **End of the response.** Anything still open belongs to a tag that never closed: its text comes back
   as plain text, the handler does **not** run, a warning is logged and a failed `TagCompletedEvent`
   closes the `TagStartedEvent`, so listeners never see an action start without an outcome.

Tags are processed when each response arrives, before the step executes the tool calls of that
response, and they are processed the same way whether the profile streams or not (a batch response is
scanned as a stream with one chunk). Both the reasoning channel and the content are scanned; a tag
cannot span the two. The placeholders of tags written in the reasoning are appended to the content,
which is what gets persisted.

## Tag syntax the scanner accepts

- The tag name starts with a letter or `_` and is matched case-insensitively against `TagName`.
- Attributes are `name="value"`, **double quotes only**; inside the quotes any character is allowed
  (paths with spaces, dots or slashes).
- The body ends at the first `</name>` of the same tag. Other elements inside the body (HTML, XML, a
  literal `<name>` example) are part of the body; the same tag cannot be nested.
- One line break right after the opening tag and one right before the closing tag are removed from
  the body, so a file written by a tag does not start with an empty line.
- Self-closing tags (`<name/>`) and single-quoted attributes are not recognized: the text passes
  through as plain text. Written with a space (`<name />`), the tag is taken as an opening tag: unless a
  `</name>` follows, it never closes and comes back as plain text at the end of the response (see
  Lifecycle, step 5).
- An opening tag whose name matches no registered handler is plain text.

## Errors and cancellation

- An exception from the handler does not fail the turn: the tag is replaced by
  `[Error processing tag {name}: {message}]`, the error is logged and (with `TagHandlerBase`) a failed
  `TagCompletedEvent` is emitted. The model sees that placeholder in its history, unless it wrote the tag
  in its reasoning, which is not kept.
- A cancellation of the turn propagates. A cancellation the handler raises on its own (its own timeout)
  is treated as a handler failure.
- If the model calls a tag's name as if it were a tool, the tool result it receives is the tag's
  `GetInstructions()` again, with a reminder to type the tag. If the tag already ran in that same
  response, it is told instead that the action is done and must not be repeated. This needs the step
  to offer at least one tool: with tags only, the result is just `Error: No tools available`.

## Tags and the repeat detector

The tool loop cuts a model that repeats the same read-only call (see
[Tools Advanced](tools-advanced.md)). A response that executed a tag counts as **progress** and restarts
that count: re-reading a file after writing a note about it is legitimate. A handler that can be run
again without adding anything implements `ITagProgressAware`. `CountsAsProgress` is called right
before `OnCompleteTagAsync` with the same arguments, must not throw or change state, and returns
`false` when that run adds nothing new. A probe that throws is logged and counts as progress.

## Built-in handlers

| Handler | Package | Tag | Registered by default |
|---------|---------|-----|-----------------------|
| `RequestUserInputTagHandler` | `AITaskAgent.Extensions.Llm` | `<request_user_input>` | No |
| `WriteFileTagHandler` | `AITaskAgent.Extensions.Llm.FileTools` (project `FileTools`, namespace `AITaskAgent.FileTools.Streaming`) | `<write_file>` | No |

- **`RequestUserInputTagHandler`** is the tag form of `RequestUserInputTool`, for providers that do not
  run the framework's tools. Its body is the same JSON request; the step suspends its turn once the
  response's tags have run, and the answer arrives as a new user message. A body that is not a valid
  request still suspends, with the raw text as the question, and logs a warning. See
  [Human-in-the-loop](human-in-the-loop.md).
- **`WriteFileTagHandler`** creates or overwrites one file with the body, inside the sandbox of
  `FileToolsConfiguration` (the same one the file tools use). The `path` attribute is required;
  `summary` is optional and shown in the placeholder. A new file is written as UTF-8 without BOM, an
  existing one keeps its encoding, and the write goes through a temporary file. See
  [File Tools](file-tools.md).

## Events

| Event | Emitted by | Main fields |
|-------|------------|-------------|
| `TagStartedEvent` | The scanner, at the opening tag | `TagName`, `Attributes` |
| `TagCompletedEvent` | `TagHandlerBase` after the action; the scanner for a tag that never closed | `TagName`, `Success`, `Duration`, `ErrorMessage`, `AdditionalData` |

Both carry `StepName`, the name of the LLM step whose response carried the tag (as the tool events), and the run's
`CorrelationId`; a scanner used outside a step puts `context.CurrentStepPath` instead. A handler
that implements `ITagHandler` directly gets `TagStartedEvent` from the scanner but emits no
`TagCompletedEvent` unless it sends one itself. See [Event System](event-system.md).

## Pitfalls

- Only the primary candidate (index 0) is scanned. When the provider returns several candidates, the
  other candidates' tags are left as text and never run, so an action happens at most once.
- The instructions are the only thing that teaches the model the syntax. Be concrete: a right/wrong
  pair and a complete example work better than an abstract description.
- The placeholder is the model's memory of the action. A vague placeholder leads to repeated actions.
- Tags are not available from YAML.

## See also

- [LLM Steps](llm-steps.md)
- [Tools](tools.md) and [Tools Advanced](tools-advanced.md)
- [File Tools](file-tools.md)
- [Human-in-the-loop](human-in-the-loop.md)
- [Event System](event-system.md)
