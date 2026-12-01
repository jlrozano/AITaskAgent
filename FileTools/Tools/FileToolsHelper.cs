using System.Text;

namespace AITaskAgent.FileTools.Tools;

/// <summary>
/// Shared helper utilities for file tools.
/// Provides encoding-preserving reads/writes and line-range-aware content replacement.
/// </summary>
internal static class FileToolsHelper
{
    /// <summary>
    /// Reads the file at <paramref name="path"/> and reports the exact encoding (including
    /// whether it had a byte-order mark) it was read with, so a caller that rewrites the file can
    /// round-trip it instead of always falling back to UTF-8.
    /// </summary>
    /// <remarks>
    /// Decoded by <see cref="TextFileEncoding"/>: the BOM, else UTF-8 when the bytes are valid
    /// UTF-8, else <see cref="FileToolsConfiguration.DefaultEncoding"/>. The last case used to read
    /// as UTF-8 too, so editing an ISO-8859-1 file wrote U+FFFD in place of every accent.
    /// </remarks>
    public static Task<(string Content, Encoding Encoding)> ReadWithEncodingAsync(
        string path, CancellationToken ct) =>
        TextFileEncoding.ReadAllTextAsync(path, ct);

    /// <summary>
    /// The encoding to write <paramref name="path"/> with when its whole content is replaced: the one it is read with
    /// when it exists (<see cref="TextFileEncoding"/>, BOM included), else UTF-8 without BOM.
    /// </summary>
    public static async Task<Encoding> EncodingForWriteAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var (_, encoding) = await TextFileEncoding.ReadAllTextAsync(path, ct);
        return encoding;
    }

    /// <summary>Distinct characters listed in <see cref="DescribeUnencodable"/>; the rest are only counted.</summary>
    private const int UnencodableShown = 10;

    /// <summary>
    /// A tool error naming the characters of <paramref name="content"/> that <paramref name="encoding"/> cannot represent,
    /// or null when all of them fit. Writing them anyway turns each into <c>?</c> without a word: an emoji or <c>€</c>
    /// added to an ISO-8859-1 file used to be lost that way. The caller returns the error and writes nothing.
    /// </summary>
    public static string? DescribeUnencodable(string path, string content, Encoding encoding)
    {
        var strict = (Encoding)encoding.Clone();
        strict.EncoderFallback = EncoderFallback.ExceptionFallback;
        try
        {
            strict.GetByteCount(content);
            return null;
        }
        catch (EncoderFallbackException)
        {
            // Only now walk the text, to name every character that does not fit.
        }

        var unencodable = new List<Rune>();
        var seen = new HashSet<Rune>();
        foreach (var rune in content.EnumerateRunes())
        {
            if (seen.Contains(rune))
                continue;
            try
            {
                strict.GetByteCount(rune.ToString());
            }
            catch (EncoderFallbackException)
            {
                seen.Add(rune);
                unencodable.Add(rune);
            }
        }

        var shown = string.Join(", ", unencodable.Take(UnencodableShown).Select(r => $"'{r}' (U+{r.Value:X4})"));
        var more = unencodable.Count > UnencodableShown ? $" and {unencodable.Count - UnencodableShown} more" : "";
        return $"Error: {path} is encoded as {encoding.WebName}, which cannot represent {shown}{more}. " +
               "Nothing was written. Use characters that exist in that encoding (for example 'EUR' instead of '€', " +
               "or no emoji) and try again.";
    }

    /// <summary>
    /// Returns the line-ending style found in <paramref name="content"/> - <c>"\r\n"</c>,
    /// <c>"\n"</c> or <c>"\r"</c> - based on the first line break encountered, so a caller that
    /// edits the file in \n-space can convert back before writing instead of silently switching
    /// the whole file to LF. Defaults to <c>"\n"</c> when the content has no line breaks at all.
    /// </summary>
    public static string DetectLineEnding(string content)
    {
        for (var i = 0; i < content.Length; i++)
        {
            if (content[i] == '\r')
            {
                return i + 1 < content.Length && content[i + 1] == '\n' ? "\r\n" : "\r";
            }

            if (content[i] == '\n')
            {
                return "\n";
            }
        }

        return "\n";
    }

    /// <summary>
    /// Writes <paramref name="content"/> to <paramref name="path"/> atomically: the new content
    /// lands in a temp file next to the target first, then <see cref="File.Move(string, string, bool)"/>
    /// replaces the target in one filesystem operation. A crash or cancellation mid-write leaves
    /// either the old file untouched or the new one fully in place - never a truncated/corrupt
    /// target, which a direct <c>File.WriteAllTextAsync</c> to the destination could leave behind.
    /// </summary>
    public static async Task WriteAtomicAsync(
        string path, string content, Encoding encoding, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(path);
        var tempPath = Path.Combine(
            string.IsNullOrEmpty(directory) ? "." : directory,
            $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await File.WriteAllTextAsync(tempPath, content, encoding, ct);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tempPath); } catch { /* best effort cleanup */ }
            throw;
        }
    }

    /// <summary>
    /// Applies a single replacement chunk to <paramref name="fileContent"/>, confining the
    /// search for <paramref name="targetContent"/> to the line range
    /// [<paramref name="startLine"/>, <paramref name="endLine"/>] (1-indexed, inclusive).
    /// </summary>
    /// <param name="fileContent">
    /// The full file content, with its own line endings. Lines are split on <c>\n</c> (a <c>\r\n</c> pair is one break).
    /// </param>
    /// <param name="targetContent">Exact text to search for; <c>\r\n</c> and <c>\n</c> in it match either break in the file.</param>
    /// <param name="replacementContent">Text to replace the target with.</param>
    /// <param name="startLine">First line of the search window (1-indexed); below 1 counts as 1.</param>
    /// <param name="endLine">Last line of the search window (1-indexed); past the end counts as the last line.</param>
    /// <param name="allowMultiple">
    /// When <c>true</c>, all occurrences of the target inside the window are replaced.
    /// When <c>false</c>, more than one occurrence inside the window throws.
    /// </param>
    /// <returns>
    /// The file content after the replacement, or <c>null</c> when <paramref name="targetContent"/> was not found inside
    /// the specified range (the caller is responsible for converting this into an appropriate error message). Only the
    /// matched text changes: every other byte, line endings included, is the original. The line breaks of the
    /// replacement take the style of the matched text (or of the window, or of the file's first break), so a file with
    /// mixed CRLF/LF endings is not rewritten whole to one style.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the target is empty, when the range is impossible (<paramref name="startLine"/> after
    /// <paramref name="endLine"/> or after the last line), or when <paramref name="allowMultiple"/> is <c>false</c>
    /// and the target appears more than once within the search window.
    /// </exception>
    public static string? ApplyChunk(
        string fileContent,
        string targetContent,
        string replacementContent,
        int startLine,
        int endLine,
        bool allowMultiple)
    {
        // An empty target "matches" everywhere: string.Replace throws on it and IndexOf finds it at every position.
        if (targetContent.Length == 0)
            throw new InvalidOperationException("TargetContent is empty. Give the exact text to replace.");

        // Lines with their own terminator ("\r\n", "\n" or "" for the last one), like Split('\n') with "\r\n" as one break.
        var (lineStarts, breaks) = SplitKeepingBreaks(fileContent);
        var totalLines = lineStarts.Count;

        if (startLine > endLine)
            throw new InvalidOperationException(
                $"StartLine ({startLine}) is after EndLine ({endLine}). Give a range with StartLine <= EndLine.");
        if (startLine > totalLines)
            throw new InvalidOperationException(
                $"StartLine ({startLine}) is past the end of the file, which has {totalLines} lines.");

        // Clamp to valid indices (1-indexed → 0-indexed): a range a little off at either end is still usable.
        var start = Math.Max(0, startLine - 1);
        var end = Math.Clamp(endLine - 1, start, totalLines - 1);

        // The window in the file's own text, and the same window with every "\r\n" break as "\n" for the search.
        var windowFrom = lineStarts[start];
        var windowTo = lineStarts[end] + LineLength(fileContent, lineStarts, breaks, end);
        var original = fileContent[windowFrom..windowTo];
        var (fragment, toOriginal) = NormalizeWithMap(original);
        var normalizedTarget = targetContent.Replace("\r\n", "\n");
        var normalizedReplacement = replacementContent.Replace("\r\n", "\n");

        var matches = new List<int>();
        for (var at = fragment.IndexOf(normalizedTarget, StringComparison.Ordinal);
             at >= 0;
             at = fragment.IndexOf(normalizedTarget, at + normalizedTarget.Length, StringComparison.Ordinal))
        {
            matches.Add(at);
        }

        if (matches.Count == 0)
            return null; // target not found in range → caller emits error

        if (!allowMultiple && fragment.IndexOf(normalizedTarget, matches[0] + 1, StringComparison.Ordinal) >= 0)
            throw new InvalidOperationException(
                $"TargetContent appears more than once within the line range " +
                $"[{startLine}, {endLine}]. " +
                "Set AllowMultiple=true or narrow the range to target a unique occurrence.");

        var windowBreak = FirstBreak(breaks, start, end) ?? DetectLineEnding(fileContent);
        var sb = new StringBuilder(fileContent.Length + normalizedReplacement.Length);
        sb.Append(fileContent, 0, windowFrom);
        var copied = 0;
        foreach (var at in matches)
        {
            var from = toOriginal[at];
            var to = toOriginal[at + normalizedTarget.Length];
            sb.Append(original, copied, from - copied);
            var matchedBreak = DetectBreakIn(original, from, to) ?? windowBreak;
            sb.Append(matchedBreak == "\n" ? normalizedReplacement : normalizedReplacement.Replace("\n", matchedBreak));
            copied = to;
        }

        sb.Append(original, copied, original.Length - copied);
        sb.Append(fileContent, windowTo, fileContent.Length - windowTo);
        return sb.ToString();
    }

    /// <summary>Start index of every line and the break that ends it (<c>""</c> for the last line).</summary>
    private static (List<int> LineStarts, List<string> Breaks) SplitKeepingBreaks(string content)
    {
        var starts = new List<int> { 0 };
        var breaks = new List<string>();
        for (var i = content.IndexOf('\n'); i >= 0; i = content.IndexOf('\n', i + 1))
        {
            breaks.Add(i > 0 && content[i - 1] == '\r' ? "\r\n" : "\n");
            starts.Add(i + 1);
        }

        breaks.Add(string.Empty);
        return (starts, breaks);
    }

    /// <summary>Length of line <paramref name="index"/> without its break.</summary>
    private static int LineLength(string content, List<int> starts, List<string> breaks, int index)
    {
        var next = index + 1 < starts.Count ? starts[index + 1] : content.Length;
        return next - starts[index] - breaks[index].Length;
    }

    /// <summary>
    /// <paramref name="text"/> with every <c>\r\n</c> as <c>\n</c>, and for each index of the result (plus one past the
    /// end) the index in <paramref name="text"/> where that character starts.
    /// </summary>
    private static (string Normalized, int[] ToOriginal) NormalizeWithMap(string text)
    {
        var sb = new StringBuilder(text.Length);
        var map = new List<int>(text.Length + 1);
        for (var i = 0; i < text.Length; i++)
        {
            map.Add(i);
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                sb.Append('\n');
                i++;
                continue;
            }

            sb.Append(text[i]);
        }

        map.Add(text.Length);
        return (sb.ToString(), [.. map]);
    }

    /// <summary>The first line break inside <c>text[from..to)</c>, or null when there is none.</summary>
    private static string? DetectBreakIn(string text, int from, int to)
    {
        var nl = text.IndexOf('\n', from, to - from);
        if (nl < 0)
            return null;
        return nl > from && text[nl - 1] == '\r' ? "\r\n" : "\n";
    }

    /// <summary>The first non-empty break among lines <paramref name="start"/> to <paramref name="end"/>.</summary>
    private static string? FirstBreak(List<string> breaks, int start, int end)
    {
        for (var i = start; i <= end; i++)
        {
            if (breaks[i].Length > 0)
                return breaks[i];
        }

        return null;
    }
}
