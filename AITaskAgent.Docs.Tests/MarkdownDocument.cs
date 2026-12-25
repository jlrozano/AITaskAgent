using System.Text.RegularExpressions;

namespace AITaskAgent.Docs.Tests;

/// <summary>
/// A hidden directive (<c>&lt;!-- snippet: kind argument --&gt;</c>) attached to the code block that follows it: the kind (skip,
/// signatures, name, with, context or in), the rest of its first line, and the lines after it up to <c>--&gt;</c> (the code of a
/// context) with the 1-based document line of the first of them.
/// </summary>
internal sealed record Directive(string Kind, string Argument, string Body, int BodyLine, int Line);

/// <summary>A fenced code block: the 1-based lines of its opening fence and of its first content line, its language and code.</summary>
internal sealed record CodeBlock(string File, int FenceLine, int Line, string Language, string Code, IReadOnlyList<Directive> Directives)
{
    public string Id => $"{File}:{FenceLine}";

    public bool IsCSharp => Language is "csharp" or "cs" or "c#";

    public Directive? Find(string kind) => Directives.FirstOrDefault(d => d.Kind == kind);
}

/// <summary>A named context (<c>&lt;!-- snippet-context: id</c> + code + <c>--&gt;</c>) that blocks reuse with <c>with id</c>.</summary>
internal sealed record NamedContext(string Name, string Code, int Line);

/// <summary>A link or image of the document outside code.</summary>
internal sealed record DocLink(string Target, int Line);

/// <summary>
/// Minimal Markdown reader for the checks: fenced blocks with their directives, named contexts, heading anchors (GitHub slugs) and
/// links. It does not try to be a full CommonMark parser; it reads what the documentation of this repository uses.
/// </summary>
internal sealed partial class MarkdownDocument
{
    public static readonly string[] DirectiveKinds = ["skip", "signatures", "name", "with", "context", "in"];

    private MarkdownDocument(string file) => File = file;

    public string File { get; }

    public List<CodeBlock> Blocks { get; } = [];

    public Dictionary<string, NamedContext> Contexts { get; } = new(StringComparer.Ordinal);

    public HashSet<string> Anchors { get; } = new(StringComparer.Ordinal);

    public List<DocLink> Links { get; } = [];

    /// <summary>Problems in the directives themselves (unknown kind, a directive with no block after it, ...).</summary>
    public List<string> DirectiveErrors { get; } = [];

    public static MarkdownDocument Parse(string file, string text)
    {
        var doc = new MarkdownDocument(file);
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var pending = new List<Directive>();
        var slugCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            var fence = FenceOpen().Match(line);
            if (fence.Success)
            {
                var indent = fence.Groups["indent"].Value.Length;
                var marker = fence.Groups["fence"].Value;
                var language = fence.Groups["info"].Value.Trim().Split(' ', 2)[0].ToLowerInvariant();
                var content = new List<string>();
                var j = i + 1;
                for (; j < lines.Length; j++)
                {
                    var t = lines[j].Trim();
                    if (t.Length >= marker.Length && t.All(c => c == marker[0]))
                    {
                        break;
                    }
                    content.Add(Dedent(lines[j], indent));
                }
                doc.Blocks.Add(new CodeBlock(file, i + 1, i + 2, language, string.Join('\n', content), [.. pending]));
                pending.Clear();
                i = j;
                continue;
            }

            if (trimmed.StartsWith("<!-- snippet", StringComparison.Ordinal))
            {
                var start = i;
                var first = trimmed["<!--".Length..].Trim();
                var body = new List<string>();
                var closedOnFirst = first.EndsWith("-->", StringComparison.Ordinal);
                if (closedOnFirst)
                {
                    first = first[..^3].Trim();
                }
                else
                {
                    for (i++; i < lines.Length && !lines[i].Contains("-->", StringComparison.Ordinal); i++)
                    {
                        body.Add(lines[i]);
                    }
                    if (i >= lines.Length)
                    {
                        doc.DirectiveErrors.Add($"{file}:{start + 1}: directive without -->");
                        break;
                    }
                    var tail = lines[i][..lines[i].IndexOf("-->", StringComparison.Ordinal)];
                    if (tail.Trim().Length > 0)
                    {
                        body.Add(tail);
                    }
                }
                var bodyText = string.Join('\n', body);

                var header = DirectiveHeader().Match(first);
                if (!header.Success)
                {
                    doc.DirectiveErrors.Add($"{file}:{start + 1}: unreadable directive '{first}'");
                    continue;
                }
                var rest = header.Groups["rest"].Value.Trim();
                if (header.Groups["context"].Success)
                {
                    if (rest.Length == 0 || !doc.Contexts.TryAdd(rest, new NamedContext(rest, bodyText, start + 2)))
                    {
                        doc.DirectiveErrors.Add($"{file}:{start + 1}: snippet-context without a name, or with a repeated name");
                    }
                    continue;
                }
                var parts = rest.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                var kind = parts.Length > 0 ? parts[0] : "";
                var argument = parts.Length > 1 ? parts[1].Trim() : "";
                if (!DirectiveKinds.Contains(kind))
                {
                    doc.DirectiveErrors.Add($"{file}:{start + 1}: unknown directive '{kind}' (known: {string.Join(", ", DirectiveKinds)})");
                    continue;
                }
                pending.Add(new Directive(kind, argument, bodyText, start + 2, start + 1));
                continue;
            }

            if (trimmed.Length == 0)
            {
                continue;
            }

            if (pending.Count > 0)
            {
                doc.DirectiveErrors.Add($"{file}:{pending[0].Line}: directive not followed by a code block");
                pending.Clear();
            }

            var heading = Heading().Match(line);
            if (heading.Success)
            {
                var slug = Slug(heading.Groups["text"].Value);
                var n = slugCounts.GetValueOrDefault(slug);
                slugCounts[slug] = n + 1;
                doc.Anchors.Add(n == 0 ? slug : $"{slug}-{n}");
            }

            foreach (Match anchor in HtmlAnchor().Matches(line))
            {
                doc.Anchors.Add(anchor.Groups["id"].Value);
            }

            var outsideCode = InlineCode().Replace(line, "");
            foreach (Match link in InlineLink().Matches(outsideCode))
            {
                doc.Links.Add(new DocLink(link.Groups["target"].Value, i + 1));
            }
            var reference = ReferenceLink().Match(outsideCode);
            if (reference.Success)
            {
                doc.Links.Add(new DocLink(reference.Groups["target"].Value, i + 1));
            }
        }

        if (pending.Count > 0)
        {
            doc.DirectiveErrors.Add($"{file}:{pending[0].Line}: directive not followed by a code block");
        }
        return doc;
    }

    /// <summary>GitHub's heading anchor: lower case, markup and punctuation dropped, spaces to hyphens.</summary>
    public static string Slug(string heading)
    {
        var text = MarkdownLinkInHeading().Replace(heading, "${text}");
        text = text.Replace("`", "", StringComparison.Ordinal);
        text = HtmlTag().Replace(text, "");
        var chars = text.Trim().ToLowerInvariant()
            .Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_')
            .Select(c => c == ' ' ? '-' : c);
        return new string([.. chars]);
    }

    private static string Dedent(string line, int indent)
    {
        var n = 0;
        while (n < indent && n < line.Length && line[n] == ' ')
        {
            n++;
        }
        return line[n..];
    }

    [GeneratedRegex(@"^(?<indent>\s*)(?<fence>`{3,}|~{3,})(?<info>[^`]*)$")]
    private static partial Regex FenceOpen();

    [GeneratedRegex(@"^snippet(?<context>-context)?:(?<rest>.*)$")]
    private static partial Regex DirectiveHeader();

    [GeneratedRegex(@"^\s{0,3}#{1,6}\s+(?<text>.+?)\s*#*\s*$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"<a\s+(?:name|id)=""(?<id>[^""]+)""")]
    private static partial Regex HtmlAnchor();

    [GeneratedRegex(@"`[^`]*`")]
    private static partial Regex InlineCode();

    [GeneratedRegex(@"!?\[(?:[^\[\]]|\[[^\]]*\])*\]\(\s*<?(?<target>[^)\s>]+)>?(?:\s+""[^""]*"")?\s*\)")]
    private static partial Regex InlineLink();

    [GeneratedRegex(@"^\s{0,3}\[[^\]]+\]:\s+<?(?<target>\S+?)>?(?:\s+""[^""]*"")?\s*$")]
    private static partial Regex ReferenceLink();

    [GeneratedRegex(@"\[(?<text>[^\]]*)\]\([^)]*\)")]
    private static partial Regex MarkdownLinkInHeading();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTag();
}
