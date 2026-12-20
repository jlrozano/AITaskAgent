using System.Text;
using AITaskAgent.Core.Commands;
using AITaskAgent.LLM.Skills;
using AITaskAgent.LLM.Support;
using Newtonsoft.Json.Linq;

namespace KitsDemo.Agents;

/// <summary>Where a skill of the demo comes from.</summary>
public enum DemoSkillOrigin
{
    /// <summary>Shipped with the demo (the <c>skills</c> folder of the output): read only.</summary>
    Builtin,

    /// <summary>The user's (<c>App_Data/skills</c>): created, edited and deleted from the Configuration tab.</summary>
    User,
}

/// <summary>A skill as the demo lists it: the effective definition, where it comes from and, for a user copy of a shipped skill, the shipped one.</summary>
/// <param name="Skill">The definition in effect (the user's wins over a shipped one of the same name).</param>
/// <param name="Origin">Where <paramref name="Skill"/> comes from.</param>
/// <param name="Folder">Its folder (absolute).</param>
/// <param name="Shipped">The shipped skill it hides, when a user skill has the name of one; null otherwise.</param>
public sealed record DemoSkillEntry(SkillDefinition Skill, DemoSkillOrigin Origin, string Folder, SkillDefinition? Shipped)
{
    /// <summary>A user skill that hides a shipped one («customized»): deleting it brings the shipped one back.</summary>
    public bool Customized => Origin == DemoSkillOrigin.User && Shipped is not null;
}

/// <summary>What the editor saves of a skill: the frontmatter fields it knows and the body.</summary>
/// <param name="Name">The name (folder and <c>name</c> field).</param>
/// <param name="Description">The description.</param>
/// <param name="ArgumentHint">The <c>argument-hint</c>, or null.</param>
/// <param name="UserInvocable">The <c>user-invocable</c> flag.</param>
/// <param name="DisableModelInvocation">The <c>disable-model-invocation</c> flag; null writes the first format's
/// <c>invocation: explicit</c> instead (not listed to the principal, still grantable to agents).</param>
/// <param name="Body">The instructions (Markdown).</param>
public sealed record SkillDraft(string Name, string Description, string? ArgumentHint, bool UserInvocable, bool? DisableModelInvocation, string Body);

/// <summary>A change to the user skills that cannot be made; <see cref="Code"/> says why.</summary>
/// <param name="code">One of the <c>Skills*</c> codes of <see cref="DemoSkillStore"/>.</param>
/// <param name="message">The reason in English (the parser's message for <see cref="DemoSkillStore.InvalidCode"/>).</param>
public sealed class SkillStoreException(string code, string message) : Exception(message)
{
    /// <summary>Why: <see cref="DemoSkillStore.InvalidCode"/>, <see cref="DemoSkillStore.ExistsCode"/>, <see cref="DemoSkillStore.NotFoundCode"/>,
    /// <see cref="DemoSkillStore.NotEditableCode"/> or <see cref="DemoSkillStore.TooLargeCode"/>.</summary>
    public string Code { get; } = code;
}

/// <summary>
/// The skills of the demo: the shipped ones (<c>skills</c> in the output folder, read only) and the user's
/// (<c>App_Data/skills</c>, <c>KitsDemo:Agents:UserSkillsDirectory</c>), which win on a name collision. It is the skill
/// registry the flows, the <c>/</c> menu and the Configuration tab read; it reloads both folders whenever a
/// <c>SKILL.md</c> in them changes (a stamp of paths, sizes and times), so a skill saved from the tab, or by hand, reaches
/// the next flow without a restart.
/// </summary>
/// <remarks>
/// <para>
/// Writes only happen inside the user folder: names follow the rule of skills (<see cref="SlashInput.IsValidName"/>:
/// lowercase letters, digits and single hyphens, so no separator nor <c>..</c>), every path is checked to stay inside the
/// folder, links are neither followed nor copied, a <c>SKILL.md</c> is at most <see cref="MaxSkillFileBytes"/> and a
/// duplicated folder at most <see cref="MaxCopyBytes"/> in <see cref="MaxCopyFiles"/> files. Each <c>SKILL.md</c> is
/// written aside and moved into place, and is parsed with the framework's parser (<see cref="SkillDefinition.Parse"/>)
/// before: what the parser refuses is never written.
/// </para>
/// <para>Skills registered in code (<see cref="Register"/>) are kept on top of both folders.</para>
/// </remarks>
public sealed class DemoSkillStore : ISkillRegistry
{
    /// <summary>The draft does not parse (the message is the parser's).</summary>
    public const string InvalidCode = "skills.invalid";

    /// <summary>A skill with that name already exists.</summary>
    public const string ExistsCode = "skills.exists";

    /// <summary>There is no skill with that name.</summary>
    public const string NotFoundCode = "skills.notFound";

    /// <summary>The skill is shipped: it is only duplicated, never written.</summary>
    public const string NotEditableCode = "skills.notEditable";

    /// <summary>The <c>SKILL.md</c>, or the folder to copy, is over its limit.</summary>
    public const string TooLargeCode = "skills.tooLarge";

    /// <summary>Largest <c>SKILL.md</c> the editor writes, in bytes (the loader's own limit).</summary>
    public const int MaxSkillFileBytes = 256 * 1024;

    /// <summary>Largest folder a duplicate copies, in bytes.</summary>
    public const long MaxCopyBytes = 4 * 1024 * 1024;

    /// <summary>Most files a duplicate copies.</summary>
    public const int MaxCopyFiles = 200;

    private const string SkillFile = "SKILL.md";

    private readonly Lock _gate = new();
    private readonly ILogger? _logger;
    private readonly Dictionary<string, SkillDefinition> _registered = new(StringComparer.Ordinal);
    private string? _stamp;
    private IReadOnlyList<DemoSkillEntry> _entries = [];

    /// <param name="shippedDirectory">The shipped skills (read only).</param>
    /// <param name="userDirectory">The user skills (created on the first write).</param>
    /// <param name="logger">For the skills that cannot be read.</param>
    public DemoSkillStore(string shippedDirectory, string userDirectory, ILogger<DemoSkillStore>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shippedDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(userDirectory);
        ShippedDirectory = Path.GetFullPath(shippedDirectory);
        UserDirectory = Path.GetFullPath(userDirectory);
        _logger = logger;
    }

    /// <summary>The shipped skills (absolute).</summary>
    public string ShippedDirectory { get; }

    /// <summary>The user skills (absolute).</summary>
    public string UserDirectory { get; }

    /// <summary>Every skill of both folders as it is in effect, sorted by name.</summary>
    public IReadOnlyList<DemoSkillEntry> Entries()
    {
        lock (_gate)
        {
            string stamp = Stamp();
            if (!string.Equals(stamp, _stamp, StringComparison.Ordinal))
            {
                _entries = Load();
                _stamp = stamp;
            }

            return _entries;
        }
    }

    /// <summary>The skill called <paramref name="name"/> of either folder, or null.</summary>
    public DemoSkillEntry? Find(string name) => Entries().FirstOrDefault(e => string.Equals(e.Skill.Name, name, StringComparison.Ordinal));

    // ------------------------------------------------------------------ ISkillRegistry

    /// <inheritdoc/>
    public void Register(SkillDefinition skill)
    {
        ArgumentNullException.ThrowIfNull(skill);
        lock (_gate)
        {
            _registered[skill.Name] = skill;
        }
    }

    /// <inheritdoc/>
    /// <remarks>Only a skill registered in code: the folders are changed through the editor.</remarks>
    public bool Remove(string name)
    {
        lock (_gate)
        {
            return _registered.Remove(name);
        }
    }

    /// <inheritdoc/>
    public SkillDefinition? GetSkill(string name) => All().GetValueOrDefault(name);

    /// <inheritdoc/>
    public IReadOnlyList<SkillDefinition> GetAllSkills() => [.. All().Values.OrderBy(s => s.Name, StringComparer.Ordinal)];

    /// <inheritdoc/>
    public IReadOnlyList<SkillDefinition> GetSkills(params string[] names)
    {
        ArgumentNullException.ThrowIfNull(names);
        Dictionary<string, SkillDefinition> all = All();
        return [.. names.Select(n => all.GetValueOrDefault(n)).OfType<SkillDefinition>()];
    }

    /// <inheritdoc/>
    public IReadOnlyList<SlashEntry> GetSlashEntries() =>
        [.. GetAllSkills().Select(s => new SlashEntry(SlashEntryKind.Skill, s.Name, s.Description, s.ArgumentHint is { Length: > 0 } hint ? $"/{s.Name} {hint}" : null) { UserInvocable = s.UserInvocable })];

    // ------------------------------------------------------------------ editor

    /// <summary>
    /// The text of the <c>SKILL.md</c> of <paramref name="draft"/>: the fields it knows in a fixed order (text double-quoted,
    /// <c>disable-model-invocation</c> only when set), then <paramref name="metadata"/> (fields the editor does not show,
    /// kept as they were), then the body.
    /// </summary>
    public static string Compose(SkillDraft draft, IReadOnlyDictionary<string, JToken>? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(draft);
        StringBuilder sb = new();
        sb.Append("---\n");
        sb.Append("name: ").Append(MarkdownFrontmatter.Quote(draft.Name.Trim())).Append('\n');
        sb.Append("description: ").Append(MarkdownFrontmatter.Quote(OneLine(draft.Description))).Append('\n');
        if (!string.IsNullOrWhiteSpace(draft.ArgumentHint))
        {
            sb.Append(SkillDefinition.ArgumentHintField).Append(": ").Append(MarkdownFrontmatter.Quote(OneLine(draft.ArgumentHint))).Append('\n');
        }

        sb.Append(SkillDefinition.UserInvocableField).Append(": ").Append(draft.UserInvocable ? "true" : "false").Append('\n');
        if (draft.DisableModelInvocation is { } disable)
        {
            sb.Append(SkillDefinition.DisableModelInvocationField).Append(": ").Append(disable ? "true" : "false").Append('\n');
        }
        else
        {
            // The only way a file says "not listed, but grantable": without any field the skill is listed to the model.
            sb.Append(SkillDefinition.InvocationField).Append(": explicit\n");
        }

        foreach ((string key, JToken value) in metadata ?? new Dictionary<string, JToken>())
        {
            sb.Append(key).Append(": ").Append(value switch
            {
                JValue { Type: JTokenType.Null } => "null",
                JValue { Type: JTokenType.String } text => MarkdownFrontmatter.Quote((string?)text ?? string.Empty),
                _ => value.ToString(Newtonsoft.Json.Formatting.None),
            }).Append('\n');
        }

        sb.Append("---\n\n");
        sb.Append((draft.Body ?? string.Empty).ReplaceLineEndings("\n").Trim('\n'));
        sb.Append('\n');
        return sb.ToString();

        static string OneLine(string text) => text.ReplaceLineEndings(" ").Trim();
    }

    /// <summary>Creates a user skill; a skill of that name in either folder refuses it (<see cref="DuplicateAsync"/> customizes a shipped one).</summary>
    /// <exception cref="SkillStoreException">Invalid, too large, or the name exists.</exception>
    public async Task<DemoSkillEntry> CreateAsync(SkillDraft draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        string name = ValidName(draft.Name);
        if (Find(name) is not null || Directory.Exists(UserFolder(name)))
        {
            throw new SkillStoreException(ExistsCode, $"There is already a skill '{name}'.");
        }

        string text = Checked(Compose(draft), name);
        string folder = UserFolder(name);
        Directory.CreateDirectory(folder);
        await WriteAtomicAsync(folder, text, cancellationToken);
        return Reloaded(name);
    }

    /// <summary>
    /// Rewrites a user skill from <paramref name="draft"/>, keeping the frontmatter fields the editor does not show. A
    /// different <see cref="SkillDraft.Name"/> renames it (folder included) when no skill has that name.
    /// </summary>
    /// <exception cref="SkillStoreException">Not a user skill, invalid, too large, or the new name exists.</exception>
    public async Task<DemoSkillEntry> UpdateAsync(string name, SkillDraft draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        DemoSkillEntry entry = UserEntry(name);
        string newName = ValidName(draft.Name);
        string text = Checked(Compose(draft, entry.Skill.Metadata), newName);
        string folder = entry.Folder;
        if (!string.Equals(newName, entry.Skill.Name, StringComparison.Ordinal))
        {
            string target = UserFolder(newName);
            if (Find(newName) is not null || Directory.Exists(target))
            {
                throw new SkillStoreException(ExistsCode, $"There is already a skill '{newName}'.");
            }

            Directory.Move(folder, target);
            folder = target;
        }

        await WriteAtomicAsync(folder, text, cancellationToken);
        return Reloaded(newName);
    }

    /// <summary>Changes the flags of a user skill in its file (null keeps one); the rest of the file stays as it is.</summary>
    /// <exception cref="SkillStoreException">Not a user skill.</exception>
    public async Task<DemoSkillEntry> SetFlagsAsync(string name, bool? userInvocable, bool? modelInvocable, CancellationToken cancellationToken = default)
    {
        DemoSkillEntry entry = UserEntry(name);
        SkillDefinition s = entry.Skill;
        // "Model can use it" is "not disable-model-invocation: true": turned on, the flag goes back to false (the default).
        bool? disable = modelInvocable switch
        {
            null => s.DisableModelInvocation,
            false => true,
            true => s.DisableModelInvocation == true ? false : s.DisableModelInvocation,
        };
        SkillDraft draft = new(s.Name, s.Description, s.ArgumentHint, userInvocable ?? s.UserInvocable, disable, s.Instructions);
        await WriteAtomicAsync(entry.Folder, Checked(Compose(draft, s.Metadata), s.Name), cancellationToken);
        return Reloaded(s.Name);
    }

    /// <summary>Deletes a user skill and its folder (a customized one gives its place back to the shipped skill); false when there is none.</summary>
    public bool Delete(string name)
    {
        if (!SlashInput.IsValidName(name) || Find(name) is not { Origin: DemoSkillOrigin.User } entry)
        {
            return false;
        }

        string folder = Inside(entry.Folder);
        if (new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            // A link to somewhere else: remove the link, never what it points to.
            Directory.Delete(folder);
        }
        else
        {
            Directory.Delete(folder, recursive: true);
        }

        Invalidate();
        return true;
    }

    /// <summary>Copies a shipped skill (its whole folder, without links) to the user folder, where it can be edited and hides the shipped one.</summary>
    /// <exception cref="SkillStoreException">Not a shipped skill, already customized, or too large.</exception>
    public async Task<DemoSkillEntry> DuplicateAsync(string name, CancellationToken cancellationToken = default)
    {
        if (!SlashInput.IsValidName(name) || Find(name) is not { } entry)
        {
            throw new SkillStoreException(NotFoundCode, $"There is no skill '{name}'.");
        }

        if (entry.Origin == DemoSkillOrigin.User)
        {
            throw new SkillStoreException(ExistsCode, $"'{name}' is already a user skill.");
        }

        string target = UserFolder(name);
        if (Directory.Exists(target))
        {
            throw new SkillStoreException(ExistsCode, $"The folder of '{name}' already exists among the user skills.");
        }

        List<(string Source, string Relative)> files = [];
        long bytes = 0;
        EnumerationOptions walk = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        foreach (string file in Directory.EnumerateFiles(entry.Folder, "*", walk))
        {
            bytes += new FileInfo(file).Length;
            files.Add((file, Path.GetRelativePath(entry.Folder, file)));
            if (files.Count > MaxCopyFiles || bytes > MaxCopyBytes)
            {
                throw new SkillStoreException(TooLargeCode, $"The folder of '{name}' has more than {MaxCopyFiles} files or {MaxCopyBytes} bytes.");
            }
        }

        string staging = Path.Combine(UserDirectory, $".{name}.{Guid.NewGuid():N}.tmp");
        try
        {
            foreach ((string source, string relative) in files)
            {
                string to = Path.GetFullPath(Path.Combine(staging, relative));
                if (!to.StartsWith(staging + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                await using FileStream input = File.OpenRead(source);
                await using FileStream output = File.Create(to);
                await input.CopyToAsync(output, cancellationToken);
            }

            Directory.Move(staging, target);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }

        return Reloaded(name);
    }

    /// <summary>Forgets what was read: the next read loads both folders again.</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _stamp = null;
        }
    }

    // ------------------------------------------------------------------ internals

    private Dictionary<string, SkillDefinition> All()
    {
        Dictionary<string, SkillDefinition> all = new(StringComparer.Ordinal);
        foreach (DemoSkillEntry entry in Entries())
        {
            all[entry.Skill.Name] = entry.Skill;
        }

        lock (_gate)
        {
            foreach ((string name, SkillDefinition skill) in _registered)
            {
                all[name] = skill;
            }
        }

        return all;
    }

    private IReadOnlyList<DemoSkillEntry> Load()
    {
        Dictionary<string, DemoSkillEntry> entries = new(StringComparer.Ordinal);
        foreach (SkillDefinition skill in Read(ShippedDirectory))
        {
            entries[skill.Name] = new DemoSkillEntry(skill, DemoSkillOrigin.Builtin, FolderOf(skill), null);
        }

        foreach (SkillDefinition skill in Read(UserDirectory))
        {
            SkillDefinition? shipped = entries.TryGetValue(skill.Name, out DemoSkillEntry? before) && before.Origin == DemoSkillOrigin.Builtin ? before.Skill : null;
            entries[skill.Name] = new DemoSkillEntry(skill, DemoSkillOrigin.User, FolderOf(skill), shipped);
        }

        return [.. entries.Values.OrderBy(e => e.Skill.Name, StringComparer.Ordinal)];

        static string FolderOf(SkillDefinition skill) => Path.GetDirectoryName(skill.Source!)!;
    }

    private IEnumerable<SkillDefinition> Read(string directory) =>
        Directory.Exists(directory) ? new DirectorySkillSource(directory, null, _logger).LoadSkills() : [];

    /// <summary>The paths, sizes and times of every <c>SKILL.md</c> of both folders: what a reload depends on.</summary>
    private string Stamp()
    {
        StringBuilder sb = new();
        foreach (string directory in new[] { ShippedDirectory, UserDirectory })
        {
            sb.Append('|').Append(directory);
            if (!Directory.Exists(directory))
            {
                continue;
            }

            foreach (string folder in Directory.EnumerateDirectories(directory).Order(StringComparer.Ordinal))
            {
                FileInfo file = new(Path.Combine(folder, SkillFile));
                if (file.Exists)
                {
                    sb.Append(';').Append(file.FullName).Append(':').Append(file.Length).Append(':').Append(file.LastWriteTimeUtc.Ticks);
                }
            }
        }

        return sb.ToString();
    }

    private DemoSkillEntry UserEntry(string name)
    {
        DemoSkillEntry? entry = SlashInput.IsValidName(name) ? Find(name) : null;
        return entry switch
        {
            null => throw new SkillStoreException(NotFoundCode, $"There is no skill '{name}'."),
            { Origin: DemoSkillOrigin.Builtin } => throw new SkillStoreException(NotEditableCode, $"'{name}' is a shipped skill: duplicate it to edit it."),
            _ => entry,
        };
    }

    private static string ValidName(string? name)
    {
        string n = (name ?? string.Empty).Trim();
        return SlashInput.IsValidName(n)
            ? n
            : throw new SkillStoreException(InvalidCode,
                $"'{n}' is not a valid skill name: use lowercase letters, digits and single hyphens, at most {SlashInput.MaxNameLength} characters.");
    }

    /// <summary>The text after the framework's parser read it back with the name expected, and under the size limit.</summary>
    private static string Checked(string text, string name)
    {
        if (Encoding.UTF8.GetByteCount(text) > MaxSkillFileBytes)
        {
            throw new SkillStoreException(TooLargeCode, $"The SKILL.md would take more than {MaxSkillFileBytes} bytes.");
        }

        try
        {
            SkillDefinition parsed = SkillDefinition.Parse(text, null, SkillFile);
            return parsed.Name == name ? text : throw new SkillStoreException(InvalidCode, $"The name reads back as '{parsed.Name}', not '{name}'.");
        }
        catch (SkillFormatException e)
        {
            throw new SkillStoreException(InvalidCode, e.Message);
        }
    }

    /// <summary>The folder of a user skill, checked to be a direct child of the user folder.</summary>
    private string UserFolder(string name) => Inside(Path.Combine(UserDirectory, ValidName(name)));

    private string Inside(string path)
    {
        string full = Path.GetFullPath(path);
        string root = Path.TrimEndingDirectorySeparator(UserDirectory) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && !full[root.Length..].Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? full
            : throw new SkillStoreException(NotEditableCode, $"'{path}' is not a folder of the user skills.");
    }

    /// <summary>Written aside in the same folder and moved into place: a reader never sees half a file.</summary>
    private async Task WriteAtomicAsync(string folder, string text, CancellationToken cancellationToken)
    {
        string dir = Inside(folder);
        string path = Path.Combine(dir, SkillFile);
        string temp = Path.Combine(dir, $".{SkillFile}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(temp, text, new UTF8Encoding(false), cancellationToken);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }

        Invalidate();
    }

    private DemoSkillEntry Reloaded(string name)
    {
        Invalidate();
        return Find(name) ?? throw new SkillStoreException(InvalidCode, $"The skill '{name}' was written but cannot be read back.");
    }
}
