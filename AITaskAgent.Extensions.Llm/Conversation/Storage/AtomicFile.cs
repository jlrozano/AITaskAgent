namespace AITaskAgent.LLM.Conversation.Storage;

/// <summary>Whole-file writes that never leave a half-written file behind.</summary>
internal static class AtomicFile
{
    /// <summary>
    /// Writes <paramref name="text"/> to a temporary file next to <paramref name="path"/> and then moves it over the
    /// target. A failure or a crash mid-write leaves the previous file as it was, instead of the truncated one that
    /// writing the target in place left.
    /// </summary>
    public static async Task WriteAllTextAsync(string path, string text, CancellationToken cancellationToken)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string temp = Path.Combine(directory, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temp, text, cancellationToken);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }
}
