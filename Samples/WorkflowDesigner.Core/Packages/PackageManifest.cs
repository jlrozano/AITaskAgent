using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WorkflowDesigner.Core.Packages;

/// <summary>Constants of the package format (specification §4.1).</summary>
public static class PackageFormat
{
    /// <summary>Value of <c>manifest.format</c>.</summary>
    public const string Format = "workflow-designer/package";

    /// <summary>Highest <c>manifest.formatVersion</c> this build reads and the one it writes.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Written to <c>manifest.generator</c>.</summary>
    public const string Generator = "WorkflowDesigner 1.0";

    /// <summary><c>manifest.kind</c> of an execution package.</summary>
    public const string KindWorkflow = "workflow";

    /// <summary><c>manifest.kind</c> of a library configuration (P3).</summary>
    public const string KindConfig = "config";

    /// <summary><c>manifest.kind</c> of a library template (P3).</summary>
    public const string KindTemplate = "template";

    /// <summary>Entry names.</summary>
    public const string ManifestEntry = "manifest.json", WorkflowEntry = "workflow.yaml", LayoutEntry = "layout.json",
        ConfigEntry = "config.json", ReadmeEntry = "README.md", TemplateEntry = "template.yaml", SchemasFolder = "schemas", PromptsFolder = "prompts",
        CSharpFolder = "csharp", SharedCSharpEntry = "csharp/shared.cs", NugetLockEntry = "nuget.lock.json", ScriptsFolder = "scripts";

    private static readonly Regex IdRegex = new("^[0-9a-f]{32}$", RegexOptions.Compiled);

    /// <summary>A new package id (32 lower-case hex digits).</summary>
    public static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>True for a valid package id.</summary>
    public static bool IsValidId(string? id) => id != null && IdRegex.IsMatch(id);

    /// <summary>Serializer of manifests: indented, camelCase names, nulls omitted, accents as they are.</summary>
    internal static JsonSerializerOptions Json { get; } = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

/// <summary>The <c>csharp</c> field of the manifest: where the package's shared C# declarations are.</summary>
public sealed class ManifestCSharp
{
    /// <summary>The entry with the shared declarations (<see cref="PackageFormat.SharedCSharpEntry"/>).</summary>
    [JsonPropertyName("shared")]
    public string? Shared { get; set; }

    /// <summary>Unknown properties, preserved on save.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <summary>The <c>requires</c> field of the manifest (architecture §16.1): what the package needs besides its own files.</summary>
public sealed class ManifestRequires : IJsonOnDeserialized
{
    /// <summary>NuGet packages the package's C# unit uses; resolved into <c>nuget.lock.json</c>.</summary>
    [JsonPropertyName("nuget")]
    public List<AITaskAgent.NugetLoader.NugetRequirement>? Nuget { get; set; }

    /// <summary>
    /// Plugins the package's steps need, by id (architecture §25.9): derived from the workflow when the designer saves it; never carried
    /// inside the zip.
    /// </summary>
    [JsonPropertyName("plugins")]
    public List<WorkflowDesigner.Core.Plugins.PluginRequirement>? Plugins { get; set; }

    /// <summary>
    /// The former <c>requires.extensions</c> (<c>[{ name, min?, sha256? }]</c>), read only: each entry becomes a <see cref="Plugins"/> entry with
    /// the same id and minimum when the manifest is read (an entry <c>plugins</c> already has wins; the old <c>sha256</c> is dropped, it was the
    /// hash of another file). Never written.
    /// </summary>
    [JsonPropertyName("extensions")]
    public List<WorkflowDesigner.Core.Plugins.LegacyExtensionRequirement>? LegacyExtensions
    {
        get => null;
        set => _legacy = value;
    }

    private List<WorkflowDesigner.Core.Plugins.LegacyExtensionRequirement>? _legacy;

    /// <summary>Turns the legacy <c>extensions</c> read into <see cref="Plugins"/> entries (once, whatever order the two fields had).</summary>
    void IJsonOnDeserialized.OnDeserialized()
    {
        foreach (WorkflowDesigner.Core.Plugins.LegacyExtensionRequirement legacy in _legacy ?? [])
        {
            if (string.IsNullOrWhiteSpace(legacy.Name))
            {
                continue;
            }

            Plugins ??= [];
            if (!Plugins.Any(p => string.Equals(p.Id, legacy.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                Plugins.Add(new WorkflowDesigner.Core.Plugins.PluginRequirement(legacy.Name.Trim(), Min: legacy.Min));
            }
        }

        _legacy = null;
    }

    /// <summary>
    /// Host functions the package's <c>ScriptStep</c>s ask for (architecture §18.4), such as <c>file.readText</c>. A request, not a grant: the host
    /// decides what it grants and only to a trusted run.
    /// </summary>
    [JsonPropertyName("hostFunctions")]
    public List<string>? HostFunctions { get; set; }

    /// <summary>Unknown properties, preserved on save.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>True when nothing is declared (the manifest then omits <c>requires</c> altogether).</summary>
    [JsonIgnore]
    public bool IsEmpty => Nuget is not { Count: > 0 } && Plugins is not { Count: > 0 } && HostFunctions is not { Count: > 0 } && Extra is not { Count: > 0 };
}

/// <summary>One library of the package's <c>scripts</c> field: its name, entry and the hash of its text (informative; the entry is the authority).</summary>
public sealed class ManifestScript
{
    /// <summary>Library name, as a step lists it in <c>uses</c>.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>The entry (<c>scripts/&lt;name&gt;.js</c>).</summary>
    [JsonPropertyName("file")]
    public string File { get; set; } = string.Empty;

    /// <summary>SHA-256 (lower-case hex) of the entry's bytes.</summary>
    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;
}

/// <summary><c>manifest.json</c> of a package (specification §4.1).</summary>
public sealed class PackageManifest
{
    /// <summary><see cref="PackageFormat.Format"/>.</summary>
    [JsonPropertyName("format")]
    public string Format { get; set; } = PackageFormat.Format;

    /// <summary>Format version.</summary>
    [JsonPropertyName("formatVersion")]
    public int FormatVersion { get; set; } = PackageFormat.CurrentVersion;

    /// <summary><c>workflow</c>, <c>config</c> or <c>template</c>.</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = PackageFormat.KindWorkflow;

    /// <summary>Stable identity (32 hex digits): survives renames and moves.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>Visible name (the file name without <c>.zip</c> is the authority).</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Free text.</summary>
    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>When the package was created.</summary>
    [JsonPropertyName("createdAt")]
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When its content last changed.</summary>
    [JsonPropertyName("updatedAt")]
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>The program that wrote it.</summary>
    [JsonPropertyName("generator")]
    public string? Generator { get; set; } = PackageFormat.Generator;

    /// <summary>
    /// The package's C# unit (architecture §15): present exactly when the package has the <see cref="PackageFormat.SharedCSharpEntry"/> entry
    /// (<see cref="PackageArchive.Write"/> keeps both in step). Informative: the entry is the authority.
    /// </summary>
    [JsonPropertyName("csharp")]
    public ManifestCSharp? CSharp { get; set; }

    /// <summary>
    /// The package's JavaScript libraries (architecture §18.4): one item per <c>scripts/&lt;name&gt;.js</c> entry, written by
    /// <see cref="PackageArchive.Write"/> exactly when entries exist. Informative: the entries are the authority.
    /// </summary>
    [JsonPropertyName("scripts")]
    public List<ManifestScript>? Scripts { get; set; }

    /// <summary>What the package needs: NuGet packages (architecture §16.1), plugins (§25.9), host functions. Null when nothing.</summary>
    [JsonPropertyName("requires")]
    public ManifestRequires? Requires { get; set; }

    /// <summary>Templates inserted into the package (informative, P3); kept as is.</summary>
    [JsonPropertyName("templates")]
    public JsonArray? Templates { get; set; }

    /// <summary>Unknown properties, preserved on save.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    /// <summary>A manifest for a new package of <paramref name="kind"/>, stamped now (to the second).</summary>
    public static PackageManifest Create(string name, string kind = PackageFormat.KindWorkflow, string? description = null)
    {
        DateTimeOffset now = Now();
        return new PackageManifest { Kind = kind, Id = PackageFormat.NewId(), Name = name, Description = description, CreatedAt = now, UpdatedAt = now };
    }

    /// <summary>The current UTC time without fractions of a second (so manifests stay short and comparable).</summary>
    internal static DateTimeOffset Now() => DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    /// <summary>The manifest as the bytes written to the zip (UTF-8, no BOM).</summary>
    public byte[] ToBytes() => new System.Text.UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(this, PackageFormat.Json));

    /// <summary>Parses a manifest.</summary>
    /// <exception cref="JsonException">Not a JSON object of that shape.</exception>
    public static PackageManifest Parse(string json)
        => JsonSerializer.Deserialize<PackageManifest>(json, PackageFormat.Json) ?? throw new JsonException("The manifest is empty.");

    /// <summary>A copy.</summary>
    public PackageManifest Clone() => Parse(JsonSerializer.Serialize(this, PackageFormat.Json));
}
