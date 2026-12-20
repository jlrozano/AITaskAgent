using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode;

/// <summary>A file Claude Code created or edited with its own <c>Write</c> or <c>Edit</c> tool inside a call (see <see cref="ClaudeCodeSettings.WritableDirs"/>).</summary>
/// <param name="Path">Full path, with <c>..</c> resolved; a relative path of the model is resolved against the base directory given, or the current one.</param>
/// <param name="Tool">The tool of the first successful write of the file in the call (<c>Write</c> or <c>Edit</c>).</param>
/// <param name="ToolUseId">The id of that tool call.</param>
public sealed record ClaudeCodeWrittenFile(string Path, string Tool, string ToolUseId);

/// <summary>
/// Which files Claude Code wrote in a call, read from the activity records the provider already publishes (<see cref="ClaudeCodeActivity"/>): a <c>Write</c> or
/// <c>Edit</c> result that is not an error. A denied or failed attempt (outside the writable folders, a file not read first) is not listed.
/// </summary>
public static class ClaudeCodeWrites
{
    /// <summary>Whether the result is a successful <c>Write</c> or <c>Edit</c>, and which file it wrote.</summary>
    public static bool TryGetWrittenFile(ClaudeCodeToolResult result, string? baseDirectory, out ClaudeCodeWrittenFile file)
    {
        file = null!;
        if (result.IsError || result.Origin != ClaudeCodeToolOrigin.ClaudeCode
            || !ClaudeCodeSettings.WriteTools.Contains(result.Name, StringComparer.Ordinal))
            return false;

        string? raw;
        try
        {
            raw = JObject.Parse(result.InputJson)["file_path"]?.Value<string>();
        }
        catch (Exception)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var path = System.IO.Path.IsPathFullyQualified(raw) || string.IsNullOrEmpty(baseDirectory)
            ? System.IO.Path.GetFullPath(raw)
            : System.IO.Path.GetFullPath(raw, baseDirectory);
        file = new ClaudeCodeWrittenFile(path, result.Name, result.ToolUseId);
        return true;
    }

    /// <summary>The files written by the results, in order and once each (a file written and then edited is listed with its first tool).</summary>
    public static IReadOnlyList<ClaudeCodeWrittenFile> From(IEnumerable<ClaudeCodeToolResult> results, string? baseDirectory = null)
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var files = new List<ClaudeCodeWrittenFile>();
        foreach (var result in results)
        {
            if (TryGetWrittenFile(result, baseDirectory, out var file) && seen.Add(file.Path))
                files.Add(file);
        }

        return files;
    }
}

/// <summary>
/// An activity observer (see <see cref="ClaudeCodeActivity.ObserverKey"/>) that collects the files Claude Code writes during the call and forwards every record
/// to an optional inner observer. Put it in <c>LlmRequest.Conversation.Metadata</c> before the call and read <see cref="Files"/> after it.
/// </summary>
public sealed class ClaudeCodeWriteRecorder(IClaudeCodeActivityObserver? inner = null, string? baseDirectory = null) : IClaudeCodeActivityObserver
{
    private readonly object _gate = new();
    private readonly List<ClaudeCodeToolResult> _results = [];

    /// <summary>The files written so far, once each, in order (see <see cref="ClaudeCodeWrites.From"/>).</summary>
    public IReadOnlyList<ClaudeCodeWrittenFile> Files
    {
        get
        {
            lock (_gate)
                return ClaudeCodeWrites.From(_results, baseDirectory);
        }
    }

    /// <summary>Forwards the tool call to the inner observer; this recorder keeps no calls.</summary>
    /// <param name="use">The tool call.</param>
    public void OnToolUse(ClaudeCodeToolUse use) => inner?.OnToolUse(use);

    /// <summary>Keeps the results of the write tools (<see cref="ClaudeCodeSettings.WriteTools"/>) for <see cref="Files"/>, and forwards every result to the inner observer.</summary>
    /// <param name="result">The result of the tool.</param>
    public void OnToolResult(ClaudeCodeToolResult result)
    {
        if (ClaudeCodeSettings.WriteTools.Contains(result.Name, StringComparer.Ordinal))
        {
            lock (_gate)
                _results.Add(result);
        }

        inner?.OnToolResult(result);
    }

    /// <summary>Forwards the text to the inner observer; this recorder does not keep it.</summary>
    /// <param name="text">The text of the block.</param>
    /// <param name="isThinking">True for a thinking block.</param>
    /// <param name="parentToolUseId">The call of the sub-agent that produced the text, null for the main loop.</param>
    public void OnAssistantText(string text, bool isThinking, string? parentToolUseId) => inner?.OnAssistantText(text, isThinking, parentToolUseId);
}
