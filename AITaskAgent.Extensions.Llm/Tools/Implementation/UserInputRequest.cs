using AITaskAgent.Core.Execution;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.LLM.Tools.Implementation;

/// <summary>
/// The body shared by the <c>request_user_input</c> tool (<see cref="RequestUserInputTool"/>) and tag
/// (<see cref="Streaming.RequestUserInputTagHandler"/>): a question, optionally with options or up to
/// four questions, as JSON. Whoever resumes the run gets that JSON as <c>DataToReview</c> and can draw
/// it as a card; the answer is free (text or JSON) and reaches the model as a user message.
/// </summary>
public static class UserInputRequest
{
    /// <summary>Tool and tag name.</summary>
    public const string Name = "request_user_input";

    /// <summary>Marker (<c>SuspendInfo</c>) of a request built from a valid body.</summary>
    public const string Marker = "user-input";

    /// <summary>Marker of a request whose tag body was not valid JSON: the raw text is the question.</summary>
    public const string RawMarker = "user-input-raw";

    /// <summary>Kinds of question: options to pick from, approve/reject, or free text.</summary>
    public static readonly IReadOnlyList<string> Kinds = ["choice", "approval", "clarification"];

    /// <summary>JSON Schema of the body.</summary>
    public const string Schema = """
    {
      "type": "object",
      "properties": {
        "question": { "type": "string", "description": "The question (with 'questions', it may be a summary)." },
        "kind": { "type": "string", "enum": ["choice", "approval", "clarification"] },
        "header": { "type": "string", "description": "Short title of the card." },
        "multiSelect": { "type": "boolean", "description": "Several options can be picked." },
        "options": { "type": "array", "maxItems": 4, "items": { "type": "string" }, "description": "Simple options (2 to 4) of a single question." },
        "questions": {
          "type": "array",
          "maxItems": 4,
          "description": "Up to 4 questions in a single request.",
          "items": {
            "type": "object",
            "properties": {
              "question": { "type": "string" },
              "header": { "type": "string", "description": "Short label of the question." },
              "multiSelect": { "type": "boolean" },
              "options": {
                "type": "array",
                "minItems": 2,
                "maxItems": 4,
                "items": {
                  "type": "object",
                  "properties": {
                    "label": { "type": "string" },
                    "description": { "type": "string" },
                    "recommended": { "type": "boolean" }
                  },
                  "required": ["label"]
                }
              }
            },
            "required": ["question"]
          }
        }
      },
      "required": ["question"]
    }
    """;

    /// <summary>
    /// Builds the request from a body. Null and an error text for the model when the body is not a JSON
    /// object, has no <c>question</c>, names an unknown <c>kind</c> or has more than four questions.
    /// </summary>
    public static (SuspensionRequest? Request, string? Error) Parse(string body, string requestedBy)
    {
        JObject json;
        try
        {
            json = JToken.Parse(body) as JObject
                ?? throw new JsonReaderException("the body is not a JSON object");
        }
        catch (JsonReaderException ex)
        {
            return (null, $"Error: the request is not a JSON object ({ex.Message}). Send {{\"question\": \"...\"}} at least.");
        }

        // Only a JSON string: Value<string> would turn a number into its text and throw on an object or array.
        if (json["question"] is not JValue { Type: JTokenType.String } questionToken
            || (string?)questionToken is not { } question
            || string.IsNullOrWhiteSpace(question))
        {
            return (null, "Error: 'question' is required and must be a non-empty string.");
        }

        if (json["kind"] is { Type: not JTokenType.Null } kind
            && (kind.Type != JTokenType.String || !Kinds.Contains((string)kind!)))
        {
            return (null, $"Error: 'kind' must be one of {string.Join(", ", Kinds)}.");
        }

        if (json["questions"] is JArray { Count: > 4 })
        {
            return (null, "Error: at most 4 questions in one request; group or drop the rest.");
        }

        return (new SuspensionRequest
        {
            Message = question,
            DataToReview = json,
            Marker = Marker,
            RequestedBy = requestedBy
        }, null);
    }

    /// <summary>The request for a tag body that is not valid: nothing is lost, the text itself is the question.</summary>
    public static SuspensionRequest Raw(string body, string requestedBy) => new()
    {
        Message = body.Trim(),
        DataToReview = body,
        Marker = RawMarker,
        RequestedBy = requestedBy
    };
}
