using NJsonSchema;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using WorkflowDesigner.Core.Documents;

namespace WorkflowDesigner.Core.Workspace;

/// <summary>A name that cannot be a workspace file (architecture §2: <c>[A-Za-z0-9._-]+</c>, no <c>..</c>).</summary>
public sealed class InvalidWorkspaceNameException(string name, string reason)
    : ArgumentException($"'{name}' is not a valid name: {reason}. Names use letters, digits, '.', '_' and '-'.")
{
    /// <summary>The rejected name.</summary>
    public string Name { get; } = name;
}

/// <summary>
/// The folder of one package being edited or run (specification §4.3, §9.1): <c>workflow.yaml</c>, <c>layout.json</c>,
/// <c>config.json</c>, <c>schemas/&lt;name&gt;.json</c> and <c>prompts/&lt;name&gt;.md</c>, with the structure of an
/// extracted zip. It is the view the editor, the validator and the engine share: a working copy
/// (<see cref="Packages.PackageSession"/>) or the folder a run was extracted to.
/// </summary>
/// <remarks>
/// Names come from the browser and end up in paths, so every name is checked (<see cref="ValidateName"/>) and the
/// resulting path must stay inside its folder. Writes are atomic (temporary file in the same folder, then a move).
/// Prompts are <c>.md</c> files because that is what <c>FileTemplateProvider</c> loads. Missing items throw
/// <see cref="FileNotFoundException"/>. A read-only store (the package is locked by another process) refuses writes
/// with <see cref="Packages.PackageReadOnlyException"/>.
/// </remarks>
public sealed partial class WorkspaceStore
{
    /// <summary>Extension of schema files.</summary>
    public const string SchemaExtension = ".json";

    /// <summary>Extension of prompt files.</summary>
    public const string PromptExtension = ".md";

    private const int MaxNameLength = 100;

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CLOCK$", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>Opens the package folder at <paramref name="root"/>, creating it with its <c>schemas</c> and <c>prompts</c> subfolders.</summary>
    /// <param name="root">The package folder.</param>
    /// <param name="readOnly">Writes fail with <see cref="Packages.PackageReadOnlyException"/>.</param>
    /// <param name="createFolders">False for a folder that is not the designer's own (a user's source folder): nothing is created in it, and a
    /// missing <c>schemas</c> or <c>prompts</c> reads as empty (a write still creates it).</param>
    public WorkspaceStore(string root, bool readOnly = false, bool createFolders = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);

        Root = Path.GetFullPath(root);
        WorkflowPath = Path.Combine(Root, Packages.PackageFormat.WorkflowEntry);
        LayoutPath = Path.Combine(Root, Packages.PackageFormat.LayoutEntry);
        ConfigPath = Path.Combine(Root, Packages.PackageFormat.ConfigEntry);
        SchemasDirectory = Path.Combine(Root, Packages.PackageFormat.SchemasFolder);
        PromptsDirectory = Path.Combine(Root, Packages.PackageFormat.PromptsFolder);
        SharedCSharpPath = Path.Combine(Root, Packages.PackageFormat.CSharpFolder, "shared.cs");
        NugetLockPath = Path.Combine(Root, Packages.PackageFormat.NugetLockEntry);
        ReadOnly = readOnly;

        if (createFolders)
        {
            Directory.CreateDirectory(SchemasDirectory);
            Directory.CreateDirectory(PromptsDirectory);
        }
    }

    /// <summary>Absolute path of the folder.</summary>
    public string Root { get; }

    /// <summary>Path of <c>workflow.yaml</c>.</summary>
    public string WorkflowPath { get; }

    /// <summary>Path of <c>layout.json</c>.</summary>
    public string LayoutPath { get; }

    /// <summary>Path of <c>config.json</c>.</summary>
    public string ConfigPath { get; }

    /// <summary>Folder of the JSON Schemas (loaded into the engine's <c>SchemaRegistry</c>).</summary>
    public string SchemasDirectory { get; }

    /// <summary>Folder of the prompt templates (the engine's <c>FileTemplateProvider</c>).</summary>
    public string PromptsDirectory { get; }

    /// <summary>Path of <c>csharp/shared.cs</c>, the shared declarations of the package's C# unit (may not exist).</summary>
    public string SharedCSharpPath { get; }

    /// <summary>Path of <c>nuget.lock.json</c> (may not exist).</summary>
    public string NugetLockPath { get; }

    /// <summary>True when writes are refused (the package is open read-only, RN-08).</summary>
    public bool ReadOnly { get; internal set; }

    internal void EnsureWritable()
    {
        if (ReadOnly)
        {
            throw new Packages.PackageReadOnlyException("The package is open read-only: another process holds it.");
        }
    }

    // ── Names ────────────────────────────────────────────────────────────────

    /// <summary>True when <paramref name="name"/> is a valid workspace name.</summary>
    public static bool IsValidName(string? name) => NameProblem(name) == null;

    /// <summary>Checks a workflow, schema or prompt name.</summary>
    /// <exception cref="InvalidWorkspaceNameException">The name is empty, too long, uses other characters, contains
    /// <c>..</c>, ends with a dot or is a reserved Windows device name.</exception>
    public static void ValidateName(string? name)
    {
        if (NameProblem(name) is { } reason)
        {
            throw new InvalidWorkspaceNameException(name ?? string.Empty, reason);
        }
    }

    private static string? NameProblem(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "it is empty";
        }

        if (name.Length > MaxNameLength)
        {
            return $"it is longer than {MaxNameLength} characters";
        }

        if (!NameRegex().IsMatch(name))
        {
            return "it contains characters other than letters, digits, '.', '_' and '-'";
        }

        if (name.Contains("..", StringComparison.Ordinal) || name == ".")
        {
            return "it contains '..'";
        }

        if (name.EndsWith('.'))
        {
            return "it ends with a dot";
        }

        string device = name.Split('.')[0];
        return ReservedDeviceNames.Contains(device) ? "it is a reserved device name on Windows" : null;
    }

    /// <summary>Path of <paramref name="name"/> + <paramref name="extension"/> in <paramref name="folder"/>, checked to stay inside it.</summary>
    internal static string ResolvePath(string folder, string name, string extension)
    {
        ValidateName(name);

        string baseFolder = Path.GetFullPath(folder);
        string path = Path.GetFullPath(Path.Combine(baseFolder, name + extension));
        string prefix = baseFolder.EndsWith(Path.DirectorySeparatorChar) ? baseFolder : baseFolder + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || Path.GetDirectoryName(path) != baseFolder.TrimEnd(Path.DirectorySeparatorChar))
        {
            throw new InvalidWorkspaceNameException(name, "it resolves outside its folder");
        }

        return path;
    }

    // ── Workflow ─────────────────────────────────────────────────────────────

    /// <summary>True when the folder has a <c>workflow.yaml</c>.</summary>
    public bool WorkflowExists() => File.Exists(WorkflowPath);

    /// <summary>The YAML of the workflow.</summary>
    /// <exception cref="FileNotFoundException">No workflow.yaml.</exception>
    public string ReadWorkflow() => ReadText(WorkflowPath, "Workflow", "workflow.yaml");

    /// <summary>The layout, or null when there is none or it is not valid JSON (layout is cosmetic).</summary>
    public WorkflowLayout? ReadLayout()
    {
        if (!File.Exists(LayoutPath))
        {
            return null;
        }

        try
        {
            return WorkflowJson.Deserialize<WorkflowLayout>(File.ReadAllText(LayoutPath, Encoding.UTF8));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes the workflow's YAML and, when given, its layout (each atomically).</summary>
    public void SaveWorkflow(string yaml, WorkflowLayout? layout = null)
    {
        ArgumentNullException.ThrowIfNull(yaml);
        EnsureWritable();

        WriteAtomic(WorkflowPath, yaml);
        if (layout != null)
        {
            WriteAtomic(LayoutPath, WorkflowJson.Serialize(layout, indented: true));
        }
    }

    // ── Schemas ──────────────────────────────────────────────────────────────

    /// <summary>Schema names (file names without <c>.json</c>), sorted.</summary>
    public IReadOnlyList<string> ListSchemas() => ListNames(SchemasDirectory, SchemaExtension);

    /// <summary>The JSON of a schema.</summary>
    /// <exception cref="FileNotFoundException">No such schema.</exception>
    public string ReadSchema(string name) => ReadText(ResolvePath(SchemasDirectory, name, SchemaExtension), "Schema", name);

    /// <summary>Writes a schema after checking it is a JSON object that NJsonSchema accepts.</summary>
    /// <exception cref="ArgumentException">Not valid JSON, not an object, or not a JSON Schema.</exception>
    public async Task SaveSchemaAsync(string name, string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        EnsureWritable();
        string path = ResolvePath(SchemasDirectory, name, SchemaExtension);

        try
        {
            if (JsonNode.Parse(json) is not JsonObject)
            {
                throw new ArgumentException($"Schema '{name}' must be a JSON object.", nameof(json));
            }

            await JsonSchema.FromJsonAsync(json);
        }
        catch (Exception ex) when (ex is not ArgumentException)
        {
            throw new ArgumentException($"Schema '{name}' is not a valid JSON Schema: {ex.Message}", nameof(json), ex);
        }

        WriteAtomic(path, json);
    }

    /// <summary>Deletes a schema; false when it did not exist.</summary>
    public bool DeleteSchema(string name)
    {
        EnsureWritable();
        return Delete(ResolvePath(SchemasDirectory, name, SchemaExtension));
    }

    // ── Prompts ──────────────────────────────────────────────────────────────

    /// <summary>Prompt names (file names without <c>.md</c>), sorted.</summary>
    public IReadOnlyList<string> ListPrompts() => ListNames(PromptsDirectory, PromptExtension);

    /// <summary>The text of a prompt.</summary>
    /// <exception cref="FileNotFoundException">No such prompt.</exception>
    public string ReadPrompt(string name) => ReadText(ResolvePath(PromptsDirectory, name, PromptExtension), "Prompt", name);

    /// <summary>Writes a prompt.</summary>
    public void SavePrompt(string name, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        EnsureWritable();
        WriteAtomic(ResolvePath(PromptsDirectory, name, PromptExtension), text);
    }

    /// <summary>Deletes a prompt; false when it did not exist.</summary>
    public bool DeletePrompt(string name)
    {
        EnsureWritable();
        return Delete(ResolvePath(PromptsDirectory, name, PromptExtension));
    }

    // ── C# unit ──────────────────────────────────────────────────────────────

    /// <summary>Folder of the package's JavaScript libraries (<c>scripts/&lt;name&gt;.js</c>, architecture §18.4).</summary>
    public string ScriptsDirectory => Path.Combine(Root, Packages.PackageFormat.ScriptsFolder);

    /// <summary>Names of the JavaScript libraries of the package, sorted.</summary>
    public IReadOnlyList<string> ListScripts()
        => Directory.Exists(ScriptsDirectory)
            ? [.. Directory.EnumerateFiles(ScriptsDirectory, "*.js")
                .Select(f => Path.GetFileNameWithoutExtension(f))
                .Where(IsValidName)
                .Order(StringComparer.Ordinal)]
            : [];

    /// <summary>The text of a library; null when it does not exist.</summary>
    public string? ReadScript(string name)
        => IsValidName(name) && File.Exists(Path.Combine(ScriptsDirectory, name + ".js"))
            ? File.ReadAllText(Path.Combine(ScriptsDirectory, name + ".js"), Encoding.UTF8)
            : null;

    /// <summary>Writes a library.</summary>
    /// <exception cref="ArgumentException">The name is not a valid name.</exception>
    public void SaveScript(string name, string text)
    {
        if (!IsValidName(name))
        {
            throw new ArgumentException($"'{name}' is not a valid library name.", nameof(name));
        }

        EnsureWritable();
        Directory.CreateDirectory(ScriptsDirectory);
        WriteAtomic(Path.Combine(ScriptsDirectory, name + ".js"), text);
    }

    /// <summary>Deletes a library (and the folder when empty); false when it did not exist.</summary>
    public bool DeleteScript(string name)
    {
        if (!IsValidName(name) || !Directory.Exists(ScriptsDirectory))
        {
            return false;
        }

        EnsureWritable();
        bool existed = Delete(Path.Combine(ScriptsDirectory, name + ".js"));
        if (Directory.Exists(ScriptsDirectory) && !Directory.EnumerateFileSystemEntries(ScriptsDirectory).Any())
        {
            Directory.Delete(ScriptsDirectory);
        }

        return existed;
    }

    /// <summary>The text of <c>csharp/shared.cs</c>; null when the package has none.</summary>
    public string? ReadSharedCSharp() => File.Exists(SharedCSharpPath) ? File.ReadAllText(SharedCSharpPath, Encoding.UTF8) : null;

    /// <summary>Writes <c>csharp/shared.cs</c>.</summary>
    public void SaveSharedCSharp(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        EnsureWritable();
        WriteAtomic(SharedCSharpPath, text);
    }

    /// <summary>Deletes <c>csharp/shared.cs</c> (and its folder when empty); false when it did not exist.</summary>
    public bool DeleteSharedCSharp()
    {
        EnsureWritable();
        bool existed = Delete(SharedCSharpPath);
        string folder = Path.GetDirectoryName(SharedCSharpPath)!;
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
        }

        return existed;
    }

    // NuGet lock

    /// <summary>The text of <c>nuget.lock.json</c>; null when the package has none.</summary>
    public string? ReadNugetLock() => File.Exists(NugetLockPath) ? File.ReadAllText(NugetLockPath, Encoding.UTF8) : null;

    /// <summary>Writes <c>nuget.lock.json</c>.</summary>
    public void SaveNugetLock(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        EnsureWritable();
        WriteAtomic(NugetLockPath, new UTF8Encoding(false).GetString(bytes));
    }

    /// <summary>Deletes <c>nuget.lock.json</c>; false when it did not exist.</summary>
    public bool DeleteNugetLock()
    {
        EnsureWritable();
        return Delete(NugetLockPath);
    }

    // ── Files ────────────────────────────────────────────────────────────────

    /// <summary>Writes <paramref name="content"/> (UTF-8, no BOM) to a temporary file next to <paramref name="path"/> and moves it over.</summary>
    internal static void WriteAtomic(string path, string content)
    {
        string folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        string temp = Path.Combine(folder, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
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

    private static string ReadText(string path, string kind, string name)
        => File.Exists(path)
            ? File.ReadAllText(path, Encoding.UTF8)
            : throw new FileNotFoundException($"{kind} '{name}' does not exist.", path);

    private static bool Delete(string path)
    {
        bool existed = File.Exists(path);
        File.Delete(path);
        return existed;
    }

    /// <summary>Valid names of the files with <paramref name="extension"/> in <paramref name="folder"/>.</summary>
    private static IReadOnlyList<string> ListNames(string folder, string extension)
    {
        if (!Directory.Exists(folder))
        {
            return [];
        }

        return [.. Directory.EnumerateFiles(folder, "*" + extension)
            .Select(Path.GetFileName)
            .Where(f => f!.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            .Select(f => f![..^extension.Length])
            .Where(IsValidName)
            .Order(StringComparer.OrdinalIgnoreCase)];
    }

    [GeneratedRegex("^[A-Za-z0-9._-]+$")]
    private static partial Regex NameRegex();
}

/// <summary>
/// Canvas state of a workflow (<c>layout.json</c> of the package): the layout <see cref="Direction"/>, the collapsed containers,
/// the viewport, and in <see cref="Positions"/> the boxes the user placed by hand (the rest are laid out automatically). The web
/// client clears <see cref="Positions"/> when the direction changes or the user asks it to rearrange.
/// </summary>
public sealed class WorkflowLayout
{
    /// <summary>Format version (1).</summary>
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    /// <summary>Position of each step by id.</summary>
    [JsonPropertyName("positions")]
    public Dictionary<string, LayoutPoint> Positions { get; set; } = [];

    /// <summary>Canvas viewport; null until the user has panned or zoomed, so the canvas fits the view.</summary>
    [JsonPropertyName("viewport")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LayoutViewport? Viewport { get; set; }

    /// <summary>Ids of collapsed container steps.</summary>
    [JsonPropertyName("collapsed")]
    public List<string> Collapsed { get; set; } = [];

    /// <summary>Direction of the automatic layout: <c>TB</c> (top to bottom) or <c>LR</c> (left to right); null means <c>TB</c>.</summary>
    [JsonPropertyName("direction")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Direction { get; set; }
}

/// <summary>A canvas position.</summary>
public sealed record LayoutPoint([property: JsonPropertyName("x")] double X, [property: JsonPropertyName("y")] double Y);

/// <summary>Canvas pan and zoom.</summary>
public sealed record LayoutViewport(
    [property: JsonPropertyName("x")] double X = 0,
    [property: JsonPropertyName("y")] double Y = 0,
    [property: JsonPropertyName("zoom")] double Zoom = 1);
