using System.Collections.Concurrent;
using System.Text;
using AITaskAgent.LLM.Models;

namespace KitsDemo;

/// <summary>A file the user attached in the chat and has not sent yet. Kept in memory, per session.</summary>
public sealed record StoredAttachment(string Id, string Name, string Kind, string MediaType, byte[] Data)
{
    /// <summary>The framework attachment (image or PDF); null for a text file, which goes inline in the message.</summary>
    public MessageAttachment? ToMessageAttachment() => Kind switch
    {
        "image" => MessageAttachment.FromBytes(AttachmentKind.Image, MediaType, Data, Name),
        "pdf" => MessageAttachment.FromBytes(AttachmentKind.Pdf, MediaType, Data, Name),
        _ => null,
    };
}

/// <summary>What the sample accepts as an attachment: images and PDF (sent as framework attachments) and text files (put in the message).</summary>
public static class AttachmentRules
{
    public const int MaxBytes = 10 * 1024 * 1024;
    public const int MaxPerSession = 5;
    public const int MaxInlineTextChars = 100_000;

    private static readonly Dictionary<string, (string Kind, string MediaType)> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = ("image", "image/png"),
        [".jpg"] = ("image", "image/jpeg"),
        [".jpeg"] = ("image", "image/jpeg"),
        [".webp"] = ("image", "image/webp"),
        [".gif"] = ("image", "image/gif"),
        [".pdf"] = ("pdf", "application/pdf"),
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".csv", ".tsv", ".json", ".yaml", ".yml", ".xml", ".html", ".htm", ".css", ".js", ".ts", ".tsx", ".jsx",
        ".cs", ".py", ".sql", ".sh", ".ps1", ".log", ".ini", ".toml", ".diff", ".patch", ".java", ".go", ".rs", ".razor",
    };

    /// <summary>Kind and media type from the file name (the client's content type is not trusted); null when the type is not accepted.</summary>
    public static (string Kind, string MediaType)? Classify(string fileName)
    {
        string ext = Path.GetExtension(fileName);
        if (Known.TryGetValue(ext, out (string, string) known))
        {
            return known;
        }

        return TextExtensions.Contains(ext) ? ("text", "text/plain") : null;
    }

    /// <summary>The text of a text attachment as the block that goes after the user's message; null if it is not valid UTF-8.</summary>
    public static string? AsInlineBlock(StoredAttachment a)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(a.Data);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }

        bool cut = text.Length > MaxInlineTextChars;
        return $"[Attached file: {a.Name}]\n```\n{(cut ? text[..MaxInlineTextChars] : text)}\n```{(cut ? "\n[file cut]" : string.Empty)}";
    }
}

/// <summary>Pending attachments of one chat session.</summary>
internal sealed class AttachmentStore
{
    private readonly ConcurrentDictionary<string, StoredAttachment> _pending = new();

    public int Count => _pending.Count;

    public void Add(StoredAttachment a) => _pending[a.Id] = a;

    public bool Remove(string id) => _pending.TryRemove(id, out _);

    /// <summary>Takes (removes) the pending attachments with those ids, in that order; unknown ids are ignored.</summary>
    public List<StoredAttachment> Take(IEnumerable<string> ids)
    {
        List<StoredAttachment> taken = [];
        foreach (string id in ids.Distinct(StringComparer.Ordinal))
        {
            if (_pending.TryRemove(id, out StoredAttachment? a))
            {
                taken.Add(a);
            }
        }

        return taken;
    }
}
