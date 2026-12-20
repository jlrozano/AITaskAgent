using System.Text;
using System.Text.RegularExpressions;

namespace AITaskAgent.LLM.AspNetCore;

/// <summary>
/// Templates as <c>name.md</c> files in a folder, the layout <c>FileTemplateProvider</c> of AITaskAgent.Core reads (a name that
/// already ends in <c>.md</c> names the same file). It validates names on its own, so it is safe without the endpoints in front.
/// </summary>
public sealed partial class FolderLlmTemplateStore(string folder) : ILlmTemplateStore
{
    private const string Extension = ".md";
    private static readonly UTF8Encoding Utf8 = new(false);

    private readonly string _folder = Path.GetFullPath(folder);

    /// <summary>Whether <paramref name="name"/> is a valid template name: 1 to 80 characters of <c>[A-Za-z0-9._-]</c>, without <c>..</c>.</summary>
    public static bool IsValidName(string? name)
        => name != null && NameRegex().IsMatch(name) && !name.Contains("..", StringComparison.Ordinal);

    /// <inheritdoc />
    public Task<IReadOnlyList<LlmTemplateInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        List<LlmTemplateInfo> list = [];
        if (Directory.Exists(_folder))
        {
            foreach (string file in Directory.EnumerateFiles(_folder, "*" + Extension, SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (IsValidName(name))
                {
                    list.Add(new LlmTemplateInfo(name, new FileInfo(file).Length));
                }
            }
        }

        return Task.FromResult<IReadOnlyList<LlmTemplateInfo>>([.. list.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)]);
    }

    /// <inheritdoc />
    public async Task<string?> ReadAsync(string name, CancellationToken cancellationToken = default)
    {
        string path = PathOf(name);
        return File.Exists(path) ? await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken).ConfigureAwait(false) : null;
    }

    /// <inheritdoc />
    public async Task<long> WriteAsync(string name, string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        string path = PathOf(name);
        Directory.CreateDirectory(_folder);
        string temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temp, text, Utf8, cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }

        return Utf8.GetByteCount(text);
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        string path = PathOf(name);
        if (!File.Exists(path))
        {
            return Task.FromResult(false);
        }

        File.Delete(path);
        return Task.FromResult(true);
    }

    private string PathOf(string name)
    {
        if (!IsValidName(name))
        {
            throw new ArgumentException($"'{name}' is not a valid template name.", nameof(name));
        }

        string fileName = name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? name : name + Extension;
        string full = Path.GetFullPath(Path.Combine(_folder, fileName));
        if (!full.StartsWith(_folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{name}' is not a valid template name.", nameof(name));
        }

        return full;
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{1,80}\\z")]
    private static partial Regex NameRegex();
}
