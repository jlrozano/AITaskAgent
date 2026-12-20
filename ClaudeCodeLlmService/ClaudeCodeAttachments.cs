using System.Text;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;

namespace AITaskAgent.ClaudeCode;

/// <summary>What the provider does with the attachments (images, PDF) of a message.</summary>
public enum AttachmentsMode
{
    /// <summary>
    /// The default: each attachment is saved as a temp file with a name the provider chose, the folder is readable (<c>--add-dir</c>) and the prompt tells the
    /// model to open the file with the Read tool of Claude Code (it reads images and PDFs). The tool is enabled for the call even if the profile has none.
    /// </summary>
    Files,

    /// <summary>The call fails (<c>NotSupported</c>, not retriable): the behaviour before attachments were supported.</summary>
    Reject
}

/// <summary>
/// The attachments of one call: where each one is saved, what the prompt says about it and the temp folder that holds them. The plan is made when the prompt
/// is built (the prompt names the paths), the files are written only for the messages that travel in the call (<see cref="Materialize"/>: a resumed session
/// already saw the earlier ones) and the folder is deleted with the command that used it.
/// </summary>
internal sealed class ClaudeCodeAttachmentPlan
{
    /// <summary>The built-in tool that opens the files; enabled for a call that carries attachments.</summary>
    internal const string ReadTool = "Read";

    private const int MaxNameChars = 80;

    private readonly Dictionary<MessageAttachment, Item> _items = new(ReferenceEqualityComparer.Instance);

    private sealed record Item(int Number, string FileName, string MediaType, string? OriginalName);

    private ClaudeCodeAttachmentPlan(string directory) => Directory = Path.GetFullPath(directory);

    /// <summary>The folder of this call's files (not created until <see cref="Materialize"/>).</summary>
    public string Directory { get; }

    public int Count => _items.Count;

    /// <summary>
    /// The plan for the attachments of <paramref name="turns"/>; null when there are none.
    /// </summary>
    /// <exception cref="NotSupportedException">A media type the provider cannot give to Read, an attachment over the limit, or attachments on a message that is not the user's.</exception>
    public static ClaudeCodeAttachmentPlan? Create(IReadOnlyList<Message> turns, ClaudeCodeSettings? settings)
    {
        ClaudeCodeAttachmentPlan? plan = null;
        var number = 0;
        var limit = settings?.MaxAttachmentBytes ?? ClaudeCodeSettings.DefaultMaxAttachmentBytes;
        foreach (var message in turns)
        {
            if (message.Attachments is not { Count: > 0 } attachments)
                continue;
            if (message.Role != LlmConstants.MessageRoles.User)
                throw new NotSupportedException($"The claude-code provider carries attachments only on user messages (a {message.Role} message has {attachments.Count}).");

            foreach (var attachment in attachments)
            {
                number++;
                var extension = ExtensionOf(attachment.MediaType)
                    ?? throw new NotSupportedException(
                        $"The claude-code provider cannot give an attachment of type '{attachment.MediaType}' to Claude Code: it takes images (png, jpeg, webp, gif), PDF and text files. " +
                        "Put the content in the text or use another provider for this step.");
                var size = DecodedSize(attachment.DataBase64);
                if (size > limit)
                    throw new NotSupportedException(
                        $"An attachment ({attachment.MediaType}, {size} bytes) is over {ClaudeCodeSettings.MaxAttachmentBytesKey} ({limit} bytes). " +
                        $"Raise the option, shrink the attachment or use another provider for this step.");

                plan ??= new ClaudeCodeAttachmentPlan(Path.Combine(ClaudeCodeSessionIndex.TempRoot(settings?.TempDirectory), "attachments", Guid.NewGuid().ToString("N")));
                // A name of the provider's own: the one the caller gave can carry a path, '..' or control characters. It only appears in the prompt, as text.
                plan._items[attachment] = new Item(number, $"att-{number}{extension}", NormalizeMediaType(attachment.MediaType), SanitizeName(attachment.Name));
            }
        }

        return plan;
    }

    /// <summary>The text that goes after the message: one line per attachment of it (empty when it has none).</summary>
    public string Announce(Message message)
    {
        if (message.Attachments is not { Count: > 0 } attachments)
            return "";
        var text = new StringBuilder();
        foreach (var attachment in attachments)
        {
            if (!_items.TryGetValue(attachment, out var item))
                continue;
            var path = Path.Combine(Directory, item.FileName).Replace('\\', '/');
            text.Append("\n[Attached file: ").Append(path).Append(" (").Append(item.MediaType);
            if (item.OriginalName != null)
                text.Append(", original name \"").Append(item.OriginalName).Append('"');
            text.Append("). Read it with the Read tool before answering.]");
        }

        return text.ToString();
    }

    /// <summary>Writes the files of the attachments of <paramref name="sent"/> (skipping any already there); the folder is created even when nothing is written, so <c>--add-dir</c> always names a real one.</summary>
    /// <exception cref="NotSupportedException">The content is not valid base64.</exception>
    public void Materialize(IEnumerable<Message> sent)
    {
        System.IO.Directory.CreateDirectory(Directory);
        foreach (var message in sent)
        {
            foreach (var attachment in message.Attachments ?? [])
            {
                if (!_items.TryGetValue(attachment, out var item))
                    continue;
                var path = Path.Combine(Directory, item.FileName);
                if (File.Exists(path))
                    continue;
                byte[] bytes;
                try
                {
                    bytes = Convert.FromBase64String(attachment.DataBase64);
                }
                catch (FormatException)
                {
                    throw new NotSupportedException($"An attachment ({attachment.MediaType}) is not valid base64.");
                }

                File.WriteAllBytes(path, bytes);
            }
        }
    }

    /// <summary>Deletes the folder; a failure is a Debug log, never an exception (the call already ended).</summary>
    public void Delete(ILogger? logger)
    {
        try
        {
            if (System.IO.Directory.Exists(Directory))
                System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogDebug(ex, "claude-code: could not delete the attachments folder {Directory}.", Directory);
        }
    }

    /// <summary>The extension for the file, from the media type; null when the type is not one the provider hands to Read.</summary>
    internal static string? ExtensionOf(string? mediaType) => NormalizeMediaType(mediaType) switch
    {
        "image/png" => ".png",
        "image/jpeg" or "image/jpg" => ".jpg",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        "application/pdf" => ".pdf",
        "text/markdown" => ".md",
        "text/csv" => ".csv",
        "text/html" => ".html",
        "application/json" => ".json",
        var t when t.StartsWith("text/", StringComparison.Ordinal) => ".txt",
        _ => null
    };

    private static string NormalizeMediaType(string? mediaType) =>
        (mediaType ?? "").Split(';', 2)[0].Trim().ToLowerInvariant();

    /// <summary>Bytes the base64 text decodes to (from its length and padding: nothing is decoded).</summary>
    internal static long DecodedSize(string base64)
    {
        var padding = base64.EndsWith("==", StringComparison.Ordinal) ? 2 : base64.EndsWith('=') ? 1 : 0;
        return Math.Max(0, base64.Length / 4L * 3 - padding);
    }

    /// <summary>
    /// The last segment of the name with letters, digits, space and <c>. - _ ( )</c> only (anything else becomes <c>_</c>), at most
    /// <see cref="MaxNameChars"/> characters; null when nothing is left. It is written inside quotes in the prompt, so no quote, bracket or line break survives.
    /// </summary>
    internal static string? SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        var last = name[(name.LastIndexOfAny(['/', '\\']) + 1)..].Trim();
        var text = new StringBuilder();
        foreach (var c in last)
        {
            if (text.Length >= MaxNameChars)
                break;
            text.Append(char.IsLetterOrDigit(c) || c is ' ' or '.' or '-' or '_' or '(' or ')' ? c : '_');
        }

        var clean = text.ToString().Trim();
        return clean.Length == 0 || clean.All(c => c is '_' or '.' or ' ') ? null : clean;
    }
}
