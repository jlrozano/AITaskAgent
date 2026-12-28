# Working with open-weight models

Models served through OpenAI-compatible endpoints — GLM, Nemotron, Llama, Qwen, DeepSeek and the
rest, whether on OpenRouter, Groq or a local Ollama — frequently ignore the `tool_calls` protocol.
Asked to call a tool, they write the call into the message text instead, each family in its own
notation. And several emit their chain of thought inline, wrapped in `<think>` tags.

Handled naively, both look like the model failing: no tool is invoked, and the reasoning ends up
pasted into the user-visible answer. The framework normalises both, so a step written against the
standard contract works with these models unchanged.

## Recovering tool calls from the message text

`ToolCallXmlParser` recognises five notations:

| Notation | Shape |
|---|---|
| GLM pipe-delimited | `<\|get_weather><arg_key>city<arg_value>Madrid<\|/get_weather\|>` |
| Named wrapper | `<tool_call>get_weather\n<city>Madrid</city></tool_call>` |
| Plain XML | `<get_weather><city>Madrid</city></get_weather>`, attributes and child elements alike |
| JSON in a wrapper | `<tool_call>{"name":"get_weather","arguments":{...}}</tool_call>` |
| Bare JSON | `{"name":...,"arguments":...}` as the whole (trimmed) content, object or array |

The notations are tried in that order and the first one that yields a call wins. In the named
wrapper the body is read as JSON or as `<arg_key>k<arg_value>v` pairs, open or closed
(`<arg_key>k</arg_key><arg_value>v</arg_value>`, a value may span lines), and the tool name may be
followed by a line break or directly by the body; any other body (such as the
child elements in the example) arrives as a single `content` argument. JSON calls also accept
`tool_name`, `parameters`/`input` and the OpenAI `function` shape.

Names are matched case-insensitively across `-` and `_`, so `<get-weather>` finds `get_weather`.

Once calls are found, `XmlToolCallNormalizer` removes their markup from the message text
(`ToolCallXmlParser.RemoveToolCallTags`) in every notation, JSON included; markup or JSON that
names no offered tool stays in the text.

Matching is deliberately exact, never by substring: `<file>` does **not** resolve to `view_file`.
Prose containing angle brackets would otherwise turn into phantom tool calls, which is a far worse
failure than missing one.

Only names in the tool set the step actually offers are considered, so a tag naming an unknown tool
stays as text.

## Separating reasoning from content

`ThinkTagReasoningExtractor` splits `<think>…</think>` out of the message into
`LlmResponse.Reasoning`, leaving `Content` with the answer alone.

It runs as a character-level state machine rather than a regex over the finished message, because in
streaming the tag arrives split across SSE chunks — `<th` in one, `ink>` in the next. A regex would
miss it and leak the opening tag into the visible output. Each candidate keeps its own parsing
state, so `n > 1` responses do not corrupt each other.

Reasoning is emitted as it arrives, through `LlmResponseEvent` with `IsThinking = true`, so a UI can
show the model thinking without mixing it into the answer.

## Buffering tool calls during streaming

A model that emits a tool call as text emits it token by token. Streaming it straight through would
show the user a half-written JSON object before anyone realises it was a tool call.

So the chat-completions provider (`OpenAILlmService`, and the Azure and OpenRouter services built on it)
buffers a possible tool call per candidate instead of forwarding it. Content that starts as JSON
(`{`, `[{`) or `<tool_call` is buffered from the start. When the step offers tools, the text is also
watched for the GLM and XML notations: text before a `<|tool>` or `<tool>` tag that names an offered
tool streams as usual, and from the tag on everything is buffered until the candidate closes; a tag
still being written (`<read_` at the end of a chunk) is held until the next chunk says whether it
names a tool, and so is trailing whitespace, because the non-streaming path trims the text around a
call it removes. When the candidate closes, the registered normalizers (`XmlToolCallNormalizer`
first) run on the streamed text plus the buffer, as they would on a non-streamed answer: the calls
they find become synthetic `ToolCallUpdate`s and what is left of the buffer is released as text. A
streamed answer therefore gives the same tool calls and the same content as a non-streamed one, and
the markup of a recognised call never reaches the consumer. Text after a call is released only when
the candidate closes. Nothing is lost either way. The one exception is a stream that closes without a
`finish_reason` in the middle of an embedded call whose JSON is incomplete: that call is discarded
with a warning instead of being guessed or shown as text.

A normalizer can change only text that has not been streamed yet: if it rewrites text the consumer
already received (other than leading whitespace), the streamed text stays as sent and a warning is
logged. The OpenAI Responses API service, native Ollama, Gemini, Claude Code and Copilot CLI do not
read tool calls from the message text, streamed or not.

## Extending it

Both stages are pluggable through `OpenAiPluginRegistry`:

<!-- snippet: context
class MyReasoningExtractor : IReasoningExtractor
{
    public ChunkResult ProcessChunk(string delta, TagExtractionContext ctx) => throw new NotImplementedException();
    public ChunkResult Flush(TagExtractionContext ctx) => throw new NotImplementedException();
    public LlmResponse NormalizeAssembled(LlmResponse response) => response;
}

class MyToolCallNormalizer : IResponseNormalizer
{
    public LlmResponse Normalize(LlmResponse response, NormalizationContext ctx) => response;
}
-->
```csharp
using OpenAILLmService.Normalization;

// MyReasoningExtractor and MyToolCallNormalizer are your own classes
OpenAiPluginRegistry.RegisterExtractor(new MyReasoningExtractor());   // IReasoningExtractor
OpenAiPluginRegistry.RegisterNormalizer(new MyToolCallNormalizer());  // IResponseNormalizer
```

- `IReasoningExtractor` works during streaming: `ProcessChunk` per delta, `Flush` at the end, and
  `NormalizeAssembled` for the non-streaming path. Extractors chain — one's output content is the
  next one's input — in registration order, after the built-in `<think>` extractor.
- `IResponseNormalizer` runs once the response is assembled (when a streamed candidate closes, on the
  text streamed plus what was held back), and receives the available tool names
  (`NormalizationContext`). Normalizers also run in registration order, after the built-in XML tool-call one.

Two are registered out of the box: `ThinkTagReasoningExtractor` and `XmlToolCallNormalizer`.

The registry is static and global, so registration affects every chat-completions provider instance
(`OpenAILlmService` and the Azure and OpenRouter services built on it) in the process, and there is no
way to unregister. The other providers never consult it.

## Configuration that helps

```jsonc
{
  "Providers": {
    "OpenRouter": { "ServiceType": "openrouter", "BaseUrl": "https://openrouter.ai/api/v1/", "ApiKey": "${OPENROUTER_API_KEY}" },
    "Groq":       { "ServiceType": "openai", "BaseUrl": "https://api.groq.com/openai/v1", "ApiKey": "${GROQ_API_KEY}" },
    "Ollama":     { "ServiceType": "openai", "BaseUrl": "http://localhost:11434/v1",      "ApiKey": "ollama" }
  },
  "Profiles": {
    "thinking": {
      "Provider": "OpenRouter",
      "Model": "minimax/minimax-m2.5:free",
      "Inference": { "Temperature": 0.7, "Options": { "enable_thinking": true } }
    }
  }
}
```

Anything a particular vendor understands goes in `Options` and is passed through to the request
verbatim (except the framework's own keys, such as `Temperature` or `MaxConcurrentRequests`) — no
framework change needed per parameter.

Two details the OpenAI provider handles for these endpoints: it sends
`stream_options: { include_usage: true }`, without which Ollama and several compatible servers never
report token usage while streaming; and when a stream ends with no text and no tool calls,
`completion_tokens <= 1` and a non-zero prompt, it logs a warning, because that almost always means
the prompt filled the context window and was truncated at the front.

### Ollama: native API or `/v1`

Through `/v1` (the `Ollama` entry above, served by `OpenAILlmService`) the context window cannot be set
per request: it is whatever the model's Modelfile or the server default says, and a longer prompt is
truncated silently. The native service `OllamaLlmService` (`ServiceType: "ollama"`) calls `/api/chat`
and sends the configured `num_ctx` with every request, and fails with `OllamaContextTooSmallException` when an answer
comes back empty because the prompt did not fit:

```jsonc
{
  "Providers": {
    "Ollama": { "ServiceType": "ollama", "BaseUrl": "http://localhost:11434", "Inference": { "Options": { "num_ctx": 32768 } } }
  }
}
```

The native service does not run the `OpenAiPluginRegistry` plug-ins described above; it reads Ollama's
`thinking` field and native tool calls instead. See the [Ollama README](../../OllamaLlmService/README.md).

## Repetition

Models that are struggling tend to call the same tool with the same arguments over and over. The
tool-calling loop tracks the calls of the last 10 rounds and stops when nothing is changing,
telling the model why so it can answer with what it has (see [Tools](tools.md#read-only-tools)).

Read-only tools get more rope than mutating ones — re-reading a file can be legitimate exploration,
repeating a write cannot — which is why a tool that only reads should say so:

<!-- snippet: in abstract class MyTool : LlmTool -->
```csharp
// member of a tool that derives from LlmTool (an ITool of your own implements IsReadOnly instead)
public override bool IsReadOnly => true;
```

## See also

- [Configuration](configuration.md) — providers, profiles and fallbacks
- [Tools](tools.md) — defining tools
- [OpenAILLmService README](../../OpenAILLmService/README.md) and [OllamaLlmService README](../../OllamaLlmService/README.md)
- `Samples/SimpleChatDemo` — four providers, vendor options and a fallback chain
