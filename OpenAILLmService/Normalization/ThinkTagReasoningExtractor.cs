using AITaskAgent.LLM.Models;
using System.Collections.Concurrent;
using System.Text;

namespace OpenAILLmService.Normalization;

/// <summary>The answer text and the reasoning text found in one chunk of output.</summary>
public readonly struct ChunkResult
{
    // Every construction site sets only Content or only Reasoning (Flush included) - defaulting
    // the other to string.Empty here, not null, is what keeps HasContent/HasReasoning safe to
    // call unconditionally instead of throwing a NullReferenceException on the unset one.
    /// <summary>Answer text of the chunk, with the reasoning removed.</summary>
    public string Content   { get; init; } = string.Empty;
    /// <summary>Reasoning text of the chunk, taken from inside the reasoning tags.</summary>
    public string Reasoning { get; init; } = string.Empty;

    /// <summary>Creates an empty result.</summary>
    public ChunkResult() { }

    /// <summary>True when <see cref="Content"/> is not empty.</summary>
    public bool HasContent   => Content.Length > 0;
    /// <summary>True when <see cref="Reasoning"/> is not empty.</summary>
    public bool HasReasoning => Reasoning.Length > 0;
}

/// <summary>
/// The state of one stream: the parser position, the tag being read and the text held while a tag is matched.
/// Create one per stream and pass it to every chunk.
/// </summary>
public sealed class TagExtractionContext
{
    /// <summary>Where the parser stands in the tag matching.</summary>
    public ParserState State { get; set; } = ParserState.Text;

    /// <summary>The tag whose body is being read, or <c>null</c> outside a tag.</summary>
    public TagDefinition? CurrentTag { get; set; }

    /// <summary>Text held while a possible tag is matched; written out as plain text if the match fails.</summary>
    public StringBuilder MatchBuffer { get; } = new();

    /// <summary>Free-form values kept with the stream state.</summary>
    public Dictionary<string, object> StateBag { get; } = [];
}

/// <summary>
/// A pair of tags that delimits a part of the output, such as <c>&lt;think&gt;</c> and <c>&lt;/think&gt;</c>.
/// Only the pair named <c>think</c> is treated as reasoning.
/// </summary>
public sealed class TagDefinition
{
    /// <summary>Name of the pair. The name <c>think</c>, case-insensitive, marks its body as reasoning.</summary>
    public required string Name     { get; init; }
    /// <summary>Opening tag, matched case-insensitively.</summary>
    public required string OpenTag  { get; init; }
    /// <summary>Closing tag, matched case-insensitively.</summary>
    public required string CloseTag { get; init; }
}

/// <summary>Position of the streaming parser relative to the tag pairs.</summary>
public enum ParserState
{
    /// <summary>Outside any tag.</summary>
    Text,
    /// <summary>Reading text that may be an opening tag.</summary>
    OpenTagMatch,
    /// <summary>Inside a tag body.</summary>
    InsideTag,
    /// <summary>Reading text that may be the closing tag.</summary>
    CloseTagMatch
}

/// <summary>
/// Splits a stream into content and reasoning by a set of tag pairs. Opening tags are tried longest first.
/// </summary>
public sealed class ReasoningTagStreamParser
{
    private readonly TagDefinition[] _tags;

    /// <summary>Creates a parser for the given tag pairs.</summary>
    /// <param name="tags">The tag pairs to recognize.</param>
    /// <exception cref="System.ArgumentException">No tag pair was given.</exception>
    public ReasoningTagStreamParser(IEnumerable<TagDefinition> tags)
    {
        _tags = [.. tags.OrderByDescending(t => t.OpenTag.Length)];

        if (_tags.Length == 0)
            throw new ArgumentException("At least one tag must be provided.");
    }

    /// <summary>
    /// Processes one chunk of a stream. Text of a tag still being matched stays in <paramref name="ctx"/>
    /// until a later chunk or <see cref="Flush(TagExtractionContext)"/> releases it.
    /// </summary>
    /// <param name="delta">The chunk text.</param>
    /// <param name="ctx">The stream state, updated in place.</param>
    /// <returns>The content and reasoning found in this chunk.</returns>
    public ChunkResult ProcessChunk(string delta, TagExtractionContext ctx)
    {
        var content   = new StringBuilder();
        var reasoning = new StringBuilder();

        foreach (var c in delta)
        {
            switch (ctx.State)
            {
                case ParserState.Text:
                    HandleText(c, ctx, content);
                    break;

                case ParserState.OpenTagMatch:
                    HandleOpenMatch(c, ctx, content, reasoning);
                    break;

                case ParserState.InsideTag:
                    HandleInsideTag(c, ctx, content, reasoning);
                    break;

                case ParserState.CloseTagMatch:
                    HandleCloseMatch(c, ctx, content, reasoning);
                    break;
            }
        }

        return new ChunkResult
        {
            Content   = content.ToString(),
            Reasoning = reasoning.ToString()
        };
    }

    // ─────────────────────────────────────────────

    private static void HandleText(char c, TagExtractionContext ctx, StringBuilder content)
    {
        if (c != '<')
        {
            content.Append(c);
            return;
        }

        ctx.MatchBuffer.Clear();
        ctx.MatchBuffer.Append('<');
        ctx.State = ParserState.OpenTagMatch;
    }

    private void HandleOpenMatch(char c, TagExtractionContext ctx, StringBuilder content, StringBuilder reasoning)
    {
        ctx.MatchBuffer.Append(c);

        var match = TryMatchOpen(ctx.MatchBuffer.ToString(), out var tag, out var complete);

        if (!complete && match == MatchResult.Partial)
            return;

        if (match == MatchResult.Full)
        {
            ctx.CurrentTag = tag;
            ctx.State = ParserState.InsideTag;
            ctx.MatchBuffer.Clear();
            return;
        }

        content.Append(ctx.MatchBuffer);
        ctx.MatchBuffer.Clear();
        ctx.State = ParserState.Text;
    }

    private static void HandleInsideTag(char c, TagExtractionContext ctx, StringBuilder content, StringBuilder reasoning)
    {
        if (c != '<')
        {
            WriteByTag(ctx, c, content, reasoning);
            return;
        }

        ctx.MatchBuffer.Clear();
        ctx.MatchBuffer.Append('<');
        ctx.State = ParserState.CloseTagMatch;
    }

    private static void HandleCloseMatch(char c, TagExtractionContext ctx, StringBuilder content, StringBuilder reasoning)
    {
        ctx.MatchBuffer.Append(c);

        var match = TryMatchClose(ctx.MatchBuffer.ToString(), ctx.CurrentTag!, out var complete);

        if (!complete && match == MatchResult.Partial)
            return;

        if (match == MatchResult.Full)
        {
            ctx.CurrentTag = null;
            ctx.State = ParserState.Text;
            ctx.MatchBuffer.Clear();
            return;
        }

        WriteByTag(ctx, ctx.MatchBuffer.ToString(), content, reasoning);
        ctx.MatchBuffer.Clear();
        ctx.State = ParserState.InsideTag;
    }

    // ─────────────────────────────────────────────

    private static void WriteByTag(TagExtractionContext ctx, char c, StringBuilder content, StringBuilder reasoning)
    {
        if (ctx.CurrentTag != null && IsReasoningTag(ctx.CurrentTag))
            reasoning.Append(c);
        else
            content.Append(c);
    }

    private static void WriteByTag(TagExtractionContext ctx, string value, StringBuilder content, StringBuilder reasoning)
    {
        if (ctx.CurrentTag != null && IsReasoningTag(ctx.CurrentTag))
            reasoning.Append(value);
        else
            content.Append(value);
    }

    private static bool IsReasoningTag(TagDefinition tag)
        => tag.Name.Equals("think", StringComparison.OrdinalIgnoreCase);

    // ─────────────────────────────────────────────

    private enum MatchResult { None, Partial, Full }

    private MatchResult TryMatchOpen(string buffer, out TagDefinition? tag, out bool complete)
    {
        tag = null;
        complete = false;

        foreach (var t in _tags)
        {
            if (t.OpenTag.StartsWith(buffer, StringComparison.OrdinalIgnoreCase))
            {
                if (t.OpenTag.Equals(buffer, StringComparison.OrdinalIgnoreCase))
                {
                    tag = t;
                    complete = true;
                    return MatchResult.Full;
                }

                return MatchResult.Partial;
            }
        }

        return MatchResult.None;
    }

    private static MatchResult TryMatchClose(string buffer, TagDefinition tag, out bool complete)
    {
        complete = false;

        if (tag.CloseTag.StartsWith(buffer, StringComparison.OrdinalIgnoreCase))
        {
            if (tag.CloseTag.Equals(buffer, StringComparison.OrdinalIgnoreCase))
            {
                complete = true;
                return MatchResult.Full;
            }

            return MatchResult.Partial;
        }

        return MatchResult.None;
    }

    // ─────────────────────────────────────────────
    // FLUSH
    // ─────────────────────────────────────────────

    /// <summary>
    /// Ends a stream: returns the text still held in the match buffer. Held text read inside a tag, including a
    /// partial closing tag, comes back as reasoning; any other held text comes back as content.
    /// </summary>
    /// <param name="ctx">The stream state; its match buffer is cleared.</param>
    /// <returns>The held text, as content or reasoning.</returns>
    public static ChunkResult Flush(TagExtractionContext ctx)
    {
        var pending = ctx.MatchBuffer.ToString();
        ctx.MatchBuffer.Clear();

        // A half-read closing tag ("</thi") is still inside the tag: it is reasoning, not content.
        return ctx.State switch
        {
            ParserState.InsideTag or ParserState.CloseTagMatch => new ChunkResult { Reasoning = pending },
            _                                                  => new ChunkResult { Content   = pending }
        };
    }

    // ─────────────────────────────────────────────
    // NON-STREAMING
    // ─────────────────────────────────────────────

    /// <summary>
    /// Moves the reasoning out of an assembled response. The response is returned as it is when no reasoning is found.
    /// </summary>
    /// <param name="response">The assembled response.</param>
    /// <returns>The response with its reasoning in <c>Reasoning</c>, or the same response.</returns>
    public LlmResponse NormalizeAssembled(LlmResponse response)
    {
        if (string.IsNullOrEmpty(response.Content))
            return response;

        var ctx = new TagExtractionContext();

        var result = ProcessChunk(response.Content, ctx);
        var flushed = Flush(ctx);

        var content   = result.Content + flushed.Content;
        var reasoning = result.Reasoning + flushed.Reasoning;

        if (reasoning.Length == 0)
            return response;

        return response with
        {
            Content   = content,
            Reasoning = reasoning
        };
    }
}

// ─────────────────────────────────────────────

/// <summary>Extracts reasoning written inside <c>&lt;think&gt;</c> tags.</summary>
public sealed class ThinkTagReasoningExtractor : IReasoningExtractor
{
    private readonly ReasoningTagStreamParser _parser = new([
        new TagDefinition
        {
            Name     = "think",
            OpenTag  = "<think>",
            CloseTag = "</think>"
        }
    ]);

    /// <inheritdoc />
    public ChunkResult ProcessChunk(string delta, TagExtractionContext ctx)
        => _parser.ProcessChunk(delta, ctx);

    /// <inheritdoc />
    public ChunkResult Flush(TagExtractionContext ctx)
        => ReasoningTagStreamParser.Flush(ctx);

    /// <inheritdoc />
    public LlmResponse NormalizeAssembled(LlmResponse response)
        => _parser.NormalizeAssembled(response);
}