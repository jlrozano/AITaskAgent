using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Plugins;
using WorkflowDesigner.Core.Nuget;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;
using WorkflowDesignerWeb.Api;

namespace WorkflowDesignerWeb.Hosting;

/// <summary>An MCP server of a package, as the user has to see it before trusting it (no headers, no environment values).</summary>
public sealed record TrustedMcpServer(
    string Name, string? TransportType, string? Command, IReadOnlyList<string> Arguments, string? WorkingDirectory, string? Url);

/// <summary>
/// What a package lets a run touch (specification §8): <see cref="Required"/> is false when it starts no MCP server,
/// opens no folder beyond the default and runs no external command, so there is nothing to confirm. <see cref="Hash"/> is
/// what <c>POST /packages/{id}/trust</c> stores; a run is allowed when <see cref="Trusted"/>.
/// </summary>
/// <remarks>
/// <see cref="Exec"/> lists every <c>ExecStep</c> of the effective workflow (nested ones and those inserted from templates
/// included): executable (a literal), each argument with <c>dynamic</c> true when it carries a template, working directory
/// (<c>workingDirectoryDynamic</c>), the NAMES of the environment variables it sets and <c>inheritsAllEnvironment</c>. Never
/// the values of the environment, nor <c>stdin</c>. Absent from the JSON when the workflow has none. Unlike the rest, it
/// comes from the workflow, not from <c>config.json</c>, and a package needs trust to <b>run</b> it, not to validate it.
/// <see cref="Nuget"/> lists the NuGet packages the package's C# unit would load (architecture §16.4): the ones of its lock with their SHA-512 hashes
/// (the declared ranges when there is no lock yet); the trust hash covers them, and restoring needs trust. Absent when the package declares none.
/// <see cref="CSharp"/> is the C# the package carries (architecture §15.5): the code of each <c>CSharpStep</c> and the shared file
/// <c>csharp/shared.cs</c>, each with its line count and SHA-256; it runs in the process of the host with its permissions, so the
/// package needs trust to <b>run</b> it (compiling for validation executes nothing). Absent when there is none.
/// </remarks>
public sealed record TrustDto(
    bool Trusted,
    bool Required,
    string Hash,
    IReadOnlyList<TrustedMcpServer> Mcp,
    string? FileToolsRoot,
    IReadOnlyList<string> FileToolsDirectories,
    IReadOnlyList<ExecCommand>? Exec = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("csharp")] PackageCSharp? CSharp = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("nuget")] IReadOnlyList<NugetTrustItem>? Nuget = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("plugins")] IReadOnlyList<PluginTrustItem>? Plugins = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("scripts")] PackageScriptInfo? Scripts = null);

/// <summary>
/// Trust in a package's executable configuration (specification §8). A package arrives untrusted (import, or a
/// <c>config.json</c> edited outside the designer) when its <c>Mcp</c> servers or <c>FileTools</c> folders have changed
/// since the hash stored in <c>&lt;data&gt;/packages/&lt;id&gt;/trust.json</c>, when its workflow runs different
/// external commands (<c>ExecStep</c>) and when its C# code (<c>CSharpStep</c>s, <c>csharp/shared.cs</c>) is not the one confirmed. Edits made through the designer's own <c>PUT /packages/{id}/config</c> and
/// <c>PUT /packages/{id}/workflow</c> keep a trusted package trusted. Secrets (headers, environment values, stdin) are
/// not part of the hash.
/// </summary>
public sealed class PackageTrust(PackageStore packages, YamlReader reader, StepCatalog catalog, WorkflowDesigner.Core.WorkflowDesignerOptions options)
{
    private const string FileName = "trust.json";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>The trust of the open package (its working configuration and workflow).</summary>
    public TrustDto Describe(PackageSession session) => Describe(session, document: null);

    /// <summary>
    /// The trust of the open package with <paramref name="document"/> as its workflow (the unsaved one a run or a confirmation
    /// carries); the working copy's when null.
    /// </summary>
    public TrustDto Describe(PackageSession session, WorkflowDocument? document)
        => Describe(
            session.PackageId, SafeRead(session.Config), document ?? SafeReadWorkflow(SafeReadWorkflowText(session)), SafeReadShared(session),
            PackageNuget.TrustItems(PackageNuget.RequirementsOf(session.Manifest), SafeReadLock(session)),
            PackageScripts.Describe(options, session));

    /// <summary>The trust of the package as saved in its zip.</summary>
    public TrustDto DescribeSaved(string packageId) => DescribeSaved(packageId, document: null);

    /// <summary>The trust of the saved zip with <paramref name="document"/> as its workflow (the zip's own when null).</summary>
    public TrustDto DescribeSaved(string packageId, WorkflowDocument? document)
    {
        var contents = packages.ReadSaved(packageId);
        JsonObject? config = null;
        try
        {
            config = contents.TryGetText(PackageFormat.ConfigEntry) is { } text ? JsonNode.Parse(text) as JsonObject : null;
        }
        catch (JsonException)
        {
            // An unreadable configuration starts nothing.
        }

        return Describe(
            packageId, config, document ?? SafeReadWorkflow(contents.TryGetText(PackageFormat.WorkflowEntry)), contents.TryGetText(PackageFormat.SharedCSharpEntry),
            PackageNuget.TrustItems(PackageNuget.RequirementsOf(contents.Manifest), contents.TryGetText(PackageFormat.NugetLockEntry)),
            PackageScripts.Describe(
                options,
                contents.Entries
                    .Where(e => e.Key.StartsWith(PackageFormat.ScriptsFolder + "/", StringComparison.Ordinal) && e.Key.EndsWith(".js", StringComparison.Ordinal))
                    .Select(e => KeyValuePair.Create(e.Key[(PackageFormat.ScriptsFolder.Length + 1)..^3], Encoding.UTF8.GetString(e.Value))),
                PackageScripts.Requested(contents.Manifest)));
    }

    /// <summary>Describes the open package when there is a session, else the saved zip.</summary>
    public TrustDto Describe(string packageId) => Describe(packageId, document: null);

    /// <summary>Same, with <paramref name="document"/> as the workflow when given (what <c>POST /packages/{id}/trust</c> confirms).</summary>
    public TrustDto Describe(string packageId, WorkflowDocument? document) =>
        packages.GetOpen(packageId) is { } session ? Describe(session, document) : DescribeSaved(packageId, document);

    /// <summary>
    /// The trust a run of <paramref name="source"/> needs: the working copy or the saved zip, with <paramref name="document"/>
    /// instead of its workflow when the run carries one (the editor runs what is on screen, saved or not: the commands that
    /// would run are the ones to confirm).
    /// </summary>
    public TrustDto ForRun(string packageId, PackageSource source, WorkflowDocument? document = null) =>
        source == PackageSource.Working ? Describe(packages.RequireOpen(packageId), document) : DescribeSaved(packageId, document);

    /// <summary>Throws the 403 <c>untrusted_package</c> (with what to confirm) when the package is not trusted.</summary>
    public void Require(TrustDto trust)
    {
        if (trust.Trusted)
        {
            return;
        }

        throw new ApiException(new ApiError("This package starts MCP servers, opens folders or runs external commands you have not confirmed: review them and trust the package first.")
        {
            Status = StatusCodes.Status403Forbidden,
            Code = "untrusted_package",
            Extra = new() { ["trust"] = trust }
        });
    }

    /// <summary>Stores <paramref name="hash"/> as trusted for the package.</summary>
    public void Record(string packageId, string hash)
    {
        var directory = packages.DataDirectoryOf(packageId);
        Directory.CreateDirectory(directory);
        var body = JsonSerializer.Serialize(new Stored { ConfigHash = hash, TrustedAt = DateTimeOffset.UtcNow }, Json);
        var target = Path.Combine(directory, FileName);
        var temporary = $"{target}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temporary, body, new UTF8Encoding(false));
        File.Move(temporary, target, overwrite: true);
    }

    private TrustDto Describe(
        string packageId, JsonObject? config, WorkflowDocument? document, string? shared, IReadOnlyList<NugetTrustItem> nuget, PackageScriptInfo scripts)
    {
        var mcp = new List<TrustedMcpServer>();
        foreach (var server in (Get(config, "Mcp") as JsonArray ?? []).OfType<JsonObject>())
        {
            mcp.Add(new TrustedMcpServer(
                Text(server, "Name") ?? string.Empty,
                Text(server, "TransportType"),
                Text(server, "Command"),
                [.. (Get(server, "Arguments") as JsonArray ?? []).Select(a => a is JsonValue v && v.TryGetValue(out string? s) ? s : null).OfType<string>()],
                Text(server, "WorkingDirectory"),
                Text(server, "Url")));
        }

        var fileTools = Get(config, "FileTools") as JsonObject;
        var enabled = fileTools == null || Get(fileTools, "Enabled") is not JsonValue flag || !flag.TryGetValue(out bool on) || on;
        var root = enabled ? Text(fileTools, "RootDirectory") : null;
        var directories = enabled
            ? [.. (Get(fileTools, "AdditionalAllowedDirectories") as JsonArray ?? [])
                .Select(d => d is JsonValue v && v.TryGetValue(out string? s) ? s : null).OfType<string>().Where(s => s.Length > 0)]
            : new List<string>();

        var exec = ExecCommands.Find(document, catalog);
        var csharp = CSharpCode.Find(document, catalog, shared);
        // Steps of a plugin run its code in the host's process: using one needs the package to be trusted (architecture §25.9).
        var pluginUses = PluginUse.Find(document, catalog);
        var plugins = pluginUses.Select(PluginTrustItem.From).ToList();
        // JavaScript libraries are sandboxed (no trust to run them); what needs trust is a package that ASKS the host for functions (architecture §18.4).
        var asksHost = scripts.HostFunctions.Count > 0;
        var required = mcp.Count > 0 || directories.Count > 0 || !string.IsNullOrEmpty(root) || exec.Count > 0 || !csharp.IsEmpty || nuget.Count > 0 || plugins.Count > 0 || asksHost;

        // The hash of a package without commands is the one it always had (hashes already stored stay valid). With commands it also
        // covers each one's executable, argument texts, working directory, environment NAMES and inheritance, in a stable order
        // (moving a step does not change what runs); never environment values or stdin.
        // C# adds, in a stable order, each step id with the hash of its code and the hash of the shared file (the hash stands for the code).
        var canonical = (exec.Count, csharp.IsEmpty) switch
        {
            (0, true) => JsonSerializer.Serialize(new { mcp, root, directories }),
            (_, true) => JsonSerializer.Serialize(new { mcp, root, directories, exec = CanonicalExec(exec) }),
            (0, false) => JsonSerializer.Serialize(new { mcp, root, directories, csharp = csharp.Canonical() }),
            _ => JsonSerializer.Serialize(new { mcp, root, directories, exec = CanonicalExec(exec), csharp = csharp.Canonical() })
        };
        // NuGet packages (architecture §16.4) add their ids, exact versions and content hashes in stable order; none, and the hash is the one it always was.
        if (nuget.Count > 0)
        {
            canonical += "|nuget:" + JsonSerializer.Serialize(nuget.Select(n => new { n.Id, n.Version, n.Hash }).OrderBy(n => n.Id, StringComparer.OrdinalIgnoreCase));
        }

        // Plugins (architecture §25.9) add their ids, origins, hashes and the hash of their configuration section in stable order: replacing a
        // plugin or editing its section asks again; none, and the hash is the one it always was.
        canonical += PluginRequirements.TrustFragment(pluginUses, config);

        // A package that asks for host functions adds its libraries (with hashes) and the request: editing a library or asking for more asks again.
        if (asksHost)
        {
            canonical += "|js:" + JsonSerializer.Serialize(scripts.Canonical());
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        var trusted = !required || string.Equals(ReadStored(packageId)?.ConfigHash, hash, StringComparison.Ordinal);
        return new TrustDto(trusted, required, hash, mcp, root, directories, exec.Count == 0 ? null : exec, csharp.IsEmpty ? null : csharp, nuget.Count == 0 ? null : nuget, plugins.Count == 0 ? null : plugins, scripts.IsEmpty ? null : scripts);
    }

    private static IEnumerable<string> CanonicalExec(IReadOnlyList<ExecCommand> commands) =>
        commands
            .Select(c => JsonSerializer.Serialize(new
            {
                c.Executable,
                Args = c.Args.Select(a => a.Text),
                c.WorkingDirectory,
                Env = c.EnvNames,
                All = c.InheritsAllEnvironment
            }))
            .Order(StringComparer.Ordinal);

    private static string? SafeReadLock(PackageSession session)
    {
        try
        {
            return session.Workspace.ReadNugetLock();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? SafeReadShared(PackageSession session)
    {
        try
        {
            return session.Workspace.ReadSharedCSharp();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? SafeReadWorkflowText(PackageSession session)
    {
        try
        {
            return session.Workspace.ReadWorkflow();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>The workflow of a package as a document; null when it is missing or does not read (it could not run either).</summary>
    private WorkflowDocument? SafeReadWorkflow(string? yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
        {
            return null;
        }

        try
        {
            return reader.Read(yaml).Document;
        }
        catch (WorkflowYamlException)
        {
            return null;
        }
    }

    private Stored? ReadStored(string packageId)
    {
        try
        {
            var path = Path.Combine(packages.DataDirectoryOf(packageId), FileName);
            return File.Exists(path) ? JsonSerializer.Deserialize<Stored>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static JsonObject? SafeRead(ConfigStore config)
    {
        try
        {
            return config.Read();
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException)
        {
            return null;
        }
    }

    // Configuration keys ignore case in the Core.
    private static JsonNode? Get(JsonObject? obj, string key)
        => obj?.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value;

    private static string? Text(JsonObject? obj, string key)
        => Get(obj, key) is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    private sealed class Stored
    {
        public string? ConfigHash { get; init; }

        public DateTimeOffset TrustedAt { get; init; }
    }
}
