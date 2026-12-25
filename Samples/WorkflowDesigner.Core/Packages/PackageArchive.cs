using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Packages;

/// <summary>Limits of RN-04 (the defaults are the specification's).</summary>
public sealed record PackageLimits
{
    /// <summary>Largest zip accepted (20 MiB).</summary>
    public long MaxZipBytes { get; init; } = 20L * 1024 * 1024;

    /// <summary>Largest total of the decompressed entries (50 MiB).</summary>
    public long MaxTotalBytes { get; init; } = 50L * 1024 * 1024;

    /// <summary>Most entries (500).</summary>
    public int MaxEntries { get; init; } = 500;

    /// <summary>Largest decompressed entry (5 MiB).</summary>
    public long MaxEntryBytes { get; init; } = 5L * 1024 * 1024;

    /// <summary>Largest compression ratio of an entry (100:1)...</summary>
    public int MaxRatio { get; init; } = 100;

    /// <summary>...checked only from this many decompressed bytes (a tiny file cannot hurt, and repeated text compresses far past 100:1).</summary>
    public long RatioFromBytes { get; init; } = 64L * 1024;

    /// <summary>The specification's limits.</summary>
    public static PackageLimits Default { get; } = new();
}

/// <summary>
/// The entries of a package in memory: the manifest and every other file by entry name (<c>workflow.yaml</c>,
/// <c>schemas/Person.json</c>...). What <see cref="PackageArchive"/> reads from and writes to a zip, and what a working
/// copy folder is turned into to be saved.
/// </summary>
public sealed class PackageContents
{
    private readonly Dictionary<string, byte[]> _entries = new(StringComparer.Ordinal);

    /// <summary>A package with this manifest and no other entry yet.</summary>
    public PackageContents(PackageManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        Manifest = manifest;
        _entries[PackageFormat.ManifestEntry] = manifest.ToBytes();
    }

    /// <summary>The parsed manifest (kept in step with the <c>manifest.json</c> entry).</summary>
    public PackageManifest Manifest { get; private set; }

    /// <summary>Entry name → bytes, <c>manifest.json</c> included.</summary>
    public IReadOnlyDictionary<string, byte[]> Entries => _entries;

    /// <summary>Replaces the manifest.</summary>
    public void SetManifest(PackageManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        Manifest = manifest;
        _entries[PackageFormat.ManifestEntry] = manifest.ToBytes();
    }

    /// <summary>Adds or replaces an entry (<c>manifest.json</c> goes through <see cref="SetManifest"/>).</summary>
    public void Set(string name, byte[] bytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(bytes);
        if (name == PackageFormat.ManifestEntry)
        {
            // The bytes are kept as given, so a read followed by a write does not reformat the manifest.
            Manifest = PackageManifest.Parse(DecodeText(bytes));
        }

        _entries[name] = bytes;
    }

    /// <summary>Adds or replaces a text entry (UTF-8, no BOM).</summary>
    public void SetText(string name, string text) => Set(name, new UTF8Encoding(false).GetBytes(text));

    /// <summary>Removes an entry; false when there was none.</summary>
    public bool Remove(string name) => name != PackageFormat.ManifestEntry && _entries.Remove(name);

    /// <summary>True when the entry exists.</summary>
    public bool Has(string name) => _entries.ContainsKey(name);

    /// <summary>The bytes of an entry, or null.</summary>
    public byte[]? TryGet(string name) => _entries.GetValueOrDefault(name);

    /// <summary>The text of an entry (a UTF-8 BOM is dropped), or null.</summary>
    public string? TryGetText(string name)
        => _entries.TryGetValue(name, out byte[]? bytes) ? DecodeText(bytes) : null;

    /// <summary>Names (without folder or extension) of the <c>schemas/*.json</c> entries, sorted.</summary>
    public IReadOnlyList<string> SchemaNames => Names(PackageFormat.SchemasFolder, ".json");

    /// <summary>Names of the <c>prompts/*.md</c> entries, sorted.</summary>
    public IReadOnlyList<string> PromptNames => Names(PackageFormat.PromptsFolder, ".md");

    private List<string> Names(string folder, string extension)
        => [.. _entries.Keys
            .Where(k => k.StartsWith(folder + "/", StringComparison.Ordinal) && k.EndsWith(extension, StringComparison.Ordinal))
            .Select(k => k[(folder.Length + 1)..^extension.Length])
            .Order(StringComparer.Ordinal)];

    /// <summary>
    /// SHA-256 of every entry, to tell whether two contents are the same; the manifest is compared without
    /// <c>updatedAt</c> (it changes when something else does).
    /// </summary>
    public Dictionary<string, string> Fingerprint()
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        foreach ((string name, byte[] bytes) in _entries)
        {
            byte[] source = bytes;
            if (name == PackageFormat.ManifestEntry)
            {
                JsonObject manifest = (JsonObject)JsonNode.Parse(bytes)!;
                manifest.Remove("updatedAt");
                source = Encoding.UTF8.GetBytes(manifest.ToJsonString());
            }

            result[name] = Convert.ToHexString(SHA256.HashData(source));
        }

        return result;
    }

    /// <summary>True when both have the same entries with the same bytes (the manifest ignoring <c>updatedAt</c>).</summary>
    public bool SameAs(PackageContents other)
    {
        Dictionary<string, string> mine = Fingerprint();
        Dictionary<string, string> theirs = other.Fingerprint();
        return mine.Count == theirs.Count && mine.All(kv => theirs.TryGetValue(kv.Key, out string? h) && h == kv.Value);
    }

    internal static string DecodeText(byte[] bytes)
        => Encoding.UTF8.GetString(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? bytes[3..] : bytes);
}

/// <summary>
/// Reader and writer of package zips (specification §4.2, RN-01..07). Reading never trusts the zip: entry names are
/// checked against a whitelist and for traversal before anything is read, limits count the bytes really decompressed,
/// and nothing touches the disk (the result is in memory; <see cref="ExtractTo"/> writes it out checking every path).
/// Writing is deterministic: the same contents give the same bytes.
/// </summary>
public static class PackageArchive
{
    private static readonly DateTimeOffset FixedTime = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Unix mode 0100644 in the high half of the external attributes: the same bytes whoever wrote the zip.</summary>
    private const int FileAttributes = 0x81A4 << 16;

    // ── Reading ──────────────────────────────────────────────────────────────

    /// <summary>Reads and validates a zip file.</summary>
    /// <param name="path">The zip.</param>
    /// <param name="reader">When given, <c>workflow.yaml</c> must be readable by it (RN-05).</param>
    /// <param name="limits">RN-04 limits; the specification's by default.</param>
    /// <exception cref="InvalidPackageException">The zip breaks RN-01, RN-02, RN-03 or RN-05.</exception>
    /// <exception cref="PackageTooLargeException">The zip breaks RN-04.</exception>
    public static PackageContents Read(string path, YamlReader? reader = null, PackageLimits? limits = null)
    {
        limits ??= PackageLimits.Default;
        long length = new FileInfo(path).Length;
        if (length > limits.MaxZipBytes)
        {
            throw TooLarge("zip-size", $"The zip is {length} bytes; the limit is {limits.MaxZipBytes}.");
        }

        return Read(File.ReadAllBytes(path), reader, limits);
    }

    /// <summary>Reads and validates a zip from a stream, stopping as soon as it is over the size limit.</summary>
    public static PackageContents Read(Stream zip, YamlReader? reader = null, PackageLimits? limits = null)
    {
        limits ??= PackageLimits.Default;
        using MemoryStream copy = new();
        byte[] buffer = new byte[81920];
        int read;
        while ((read = zip.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (copy.Length + read > limits.MaxZipBytes)
            {
                throw TooLarge("zip-size", $"The zip is over {limits.MaxZipBytes} bytes.");
            }

            copy.Write(buffer, 0, read);
        }

        return Read(copy.ToArray(), reader, limits);
    }

    /// <summary>Reads and validates the bytes of a zip.</summary>
    public static PackageContents Read(byte[] zip, YamlReader? reader = null, PackageLimits? limits = null)
    {
        limits ??= PackageLimits.Default;
        if (zip.Length > limits.MaxZipBytes)
        {
            throw TooLarge("zip-size", $"The zip is {zip.Length} bytes; the limit is {limits.MaxZipBytes}.");
        }

        try
        {
            using MemoryStream stream = new(zip, writable: false);
            using ZipArchive archive = new(stream, ZipArchiveMode.Read, leaveOpen: false);
            return ReadArchive(archive, reader, limits);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidPackageException("not-a-zip", "The file is not a valid zip: " + ex.Message);
        }
        catch (NotSupportedException ex)
        {
            throw new InvalidPackageException("not-a-zip", "The zip uses a feature that is not supported (encrypted entries?): " + ex.Message);
        }
    }

    private static PackageContents ReadArchive(ZipArchive archive, YamlReader? reader, PackageLimits limits)
    {
        IReadOnlyList<ZipArchiveEntry> entries = archive.Entries;
        if (entries.Count > limits.MaxEntries)
        {
            throw TooLarge("too-many-entries", $"The zip has {entries.Count} entries; the limit is {limits.MaxEntries}.");
        }

        // 1. Names and attributes, before any byte is decompressed (RN-01..03).
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        List<ZipArchiveEntry> files = [];
        foreach (ZipArchiveEntry entry in entries)
        {
            string name = entry.FullName;
            if (name.EndsWith('/') && entry.Length == 0 && name is "schemas/" or "prompts/")
            {
                continue; // The empty folder entries some tools add.
            }

            if (EntryNameProblem(name) is { } problem)
            {
                throw new InvalidPackageException("entry-name", $"Entry '{Shown(name)}' is rejected: {problem}.", Shown(name));
            }

            if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
            {
                throw new InvalidPackageException("symlink", $"Entry '{name}' is a symbolic link.", name);
            }

            if (!seen.Add(name))
            {
                throw new InvalidPackageException("duplicate-entry", $"Entry '{name}' appears twice (names are compared ignoring case).", name);
            }

            if (entry.Length > limits.MaxEntryBytes)
            {
                throw TooLarge("entry-size", $"Entry '{name}' declares {entry.Length} bytes; the limit is {limits.MaxEntryBytes}.", name);
            }

            files.Add(entry);
        }

        // 2. The manifest decides which entries are allowed.
        ZipArchiveEntry? manifestEntry = files.FirstOrDefault(e => e.FullName == PackageFormat.ManifestEntry);
        if (manifestEntry == null)
        {
            string hint = files.Any(e => e.FullName.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
                ? " It looks like a loose workflow: convert the workspace with 'migrate' (or run the YAML with 'run <workflow.yaml> --config <config.json>')."
                : string.Empty;
            throw new InvalidPackageException("missing-manifest", "The zip has no manifest.json." + hint, PackageFormat.ManifestEntry);
        }

        long total = 0;
        byte[] manifestBytes = ReadEntry(manifestEntry, limits, ref total);
        PackageManifest manifest = ParseManifest(manifestBytes);
        PackageContents contents = new(manifest);
        contents.Set(PackageFormat.ManifestEntry, manifestBytes);

        foreach (ZipArchiveEntry entry in files)
        {
            if (Classify(entry.FullName, manifest.Kind) == null)
            {
                throw new InvalidPackageException("entry-not-allowed", $"Entry '{entry.FullName}' is not allowed in a package of kind '{manifest.Kind}'.", entry.FullName);
            }
        }

        // 3. Content, counting the bytes really decompressed (RN-04).
        foreach (ZipArchiveEntry entry in files.Where(e => e != manifestEntry))
        {
            byte[] bytes = ReadEntry(entry, limits, ref total);
            if (bytes.Length >= limits.RatioFromBytes && entry.CompressedLength > 0 && bytes.Length / entry.CompressedLength > limits.MaxRatio)
            {
                throw new InvalidPackageException("compression-ratio",
                    $"Entry '{entry.FullName}' compresses more than {limits.MaxRatio}:1, which looks like a zip bomb.", entry.FullName);
            }

            contents.Set(entry.FullName, bytes);
        }

        ValidateContents(contents, reader);
        return contents;
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry, PackageLimits limits, ref long total)
    {
        try
        {
            using Stream stream = entry.Open();
            using MemoryStream copy = new();
            byte[] buffer = new byte[81920];
            long count = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                count += read;
                if (count > limits.MaxEntryBytes)
                {
                    throw TooLarge("entry-size", $"Entry '{entry.FullName}' is over {limits.MaxEntryBytes} bytes once decompressed.", entry.FullName);
                }

                if (total + count > limits.MaxTotalBytes)
                {
                    throw TooLarge("total-size", $"The zip is over {limits.MaxTotalBytes} bytes once decompressed.", entry.FullName);
                }

                copy.Write(buffer, 0, read);
            }

            total += count;
            return copy.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            throw new InvalidPackageException("encrypted-entry", $"Entry '{entry.FullName}' cannot be read (corrupt, encrypted or unsupported compression).", entry.FullName);
        }
    }

    private static PackageManifest ParseManifest(byte[] bytes)
    {
        PackageManifest manifest;
        try
        {
            manifest = PackageManifest.Parse(PackageContents.DecodeText(bytes));
        }
        catch (JsonException ex)
        {
            throw new InvalidPackageException("invalid-manifest", $"manifest.json is not valid (line {(ex.LineNumber ?? 0) + 1}).", PackageFormat.ManifestEntry);
        }

        if (manifest.Format != PackageFormat.Format)
        {
            throw new InvalidPackageException("invalid-manifest", $"manifest.json: format must be '{PackageFormat.Format}'.", PackageFormat.ManifestEntry);
        }

        if (manifest.FormatVersion > PackageFormat.CurrentVersion)
        {
            throw new InvalidPackageException("newer-version",
                $"The package is from a newer version of the designer (formatVersion {manifest.FormatVersion}; this one reads up to {PackageFormat.CurrentVersion}).", PackageFormat.ManifestEntry);
        }

        if (manifest.FormatVersion < 1 || manifest.Kind is not (PackageFormat.KindWorkflow or PackageFormat.KindConfig or PackageFormat.KindTemplate))
        {
            throw new InvalidPackageException("invalid-manifest", "manifest.json: unknown formatVersion or kind.", PackageFormat.ManifestEntry);
        }

        if (!PackageFormat.IsValidId(manifest.Id))
        {
            throw new InvalidPackageException("invalid-manifest", "manifest.json: id must be 32 lower-case hexadecimal digits.", PackageFormat.ManifestEntry);
        }

        return manifest;
    }

    /// <summary>RN-05 and the format of the files of a package: required entries, readable workflow, config and schemas.</summary>
    private static void ValidateContents(PackageContents contents, YamlReader? reader)
    {
        string kind = contents.Manifest.Kind;
        foreach (string required in kind switch
        {
            PackageFormat.KindWorkflow => new[] { PackageFormat.WorkflowEntry, PackageFormat.ConfigEntry },
            PackageFormat.KindConfig => [PackageFormat.ConfigEntry],
            _ => [PackageFormat.TemplateEntry]
        })
        {
            if (!contents.Has(required))
            {
                throw new InvalidPackageException("missing-entry", $"The package has no {required}.", required);
            }
        }

        if (contents.TryGetText(PackageFormat.ConfigEntry) is { } config)
        {
            try
            {
                if (JsonNode.Parse(config) is not JsonObject)
                {
                    throw new InvalidPackageException("invalid-config", "config.json must contain a JSON object.", PackageFormat.ConfigEntry);
                }
            }
            catch (JsonException ex)
            {
                throw new InvalidPackageException("invalid-config", $"config.json is not valid JSON (line {(ex.LineNumber ?? 0) + 1}).", PackageFormat.ConfigEntry);
            }
        }

        if (reader != null && contents.TryGetText(PackageFormat.WorkflowEntry) is { } yaml)
        {
            try
            {
                reader.Read(yaml);
            }
            catch (WorkflowYamlException ex)
            {
                WorkflowError first = ex.Errors[0];
                string where = first.Line is { } line ? $" (line {line})" : string.Empty;
                throw new InvalidPackageException("invalid-workflow", $"workflow.yaml cannot be read{where}: {first.Message}", PackageFormat.WorkflowEntry);
            }
        }

        if (contents.TryGetText(PackageFormat.NugetLockEntry) is { } nugetLock)
        {
            try
            {
                AITaskAgent.NugetLoader.NugetLock.Parse(nugetLock);
            }
            catch (JsonException)
            {
                throw new InvalidPackageException("invalid-entry", $"{PackageFormat.NugetLockEntry} is not a valid NuGet lock file.", PackageFormat.NugetLockEntry);
            }
        }

        foreach (string schema in contents.SchemaNames)
        {
            string entry = $"{PackageFormat.SchemasFolder}/{schema}.json";
            try
            {
                if (JsonNode.Parse(contents.TryGetText(entry)!) is not JsonObject)
                {
                    throw new InvalidPackageException("invalid-entry", $"{entry} must contain a JSON object.", entry);
                }
            }
            catch (JsonException)
            {
                throw new InvalidPackageException("invalid-entry", $"{entry} is not valid JSON.", entry);
            }
        }
    }

    // ── Names ────────────────────────────────────────────────────────────────

    private static string Shown(string name) => name.Length <= 120 ? name : name[..120] + "…";

    /// <summary>Why an entry name can never be extracted safely, or null (RN-02): empty, absolute, <c>\</c>, <c>:</c>, <c>..</c>.</summary>
    private static string? EntryNameProblem(string name)
    {
        if (name.Length == 0)
        {
            return "empty name";
        }

        if (name.Contains('\\'))
        {
            return "it contains '\\'";
        }

        if (name.Contains(':'))
        {
            return "it contains ':' (a drive or an alternate data stream)";
        }

        if (name.Contains('\0'))
        {
            return "it contains a null character";
        }

        if (name.StartsWith('/'))
        {
            return "it is an absolute path";
        }

        foreach (string segment in name.TrimEnd('/').Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                return "it has an empty, '.' or '..' path segment";
            }
        }

        return null;
    }

    /// <summary>
    /// The rank (write order) of an entry allowed in a package of <paramref name="kind"/>, or null when it is not allowed.
    /// A schema or prompt name must also be a valid workspace name (RN-01).
    /// </summary>
    private static int? Classify(string entry, string kind)
    {
        bool workflow = kind == PackageFormat.KindWorkflow;
        bool config = kind == PackageFormat.KindConfig;
        bool template = kind == PackageFormat.KindTemplate;
        switch (entry)
        {
            case PackageFormat.ManifestEntry:
                return 0;
            case PackageFormat.WorkflowEntry when workflow:
            case PackageFormat.TemplateEntry when template:
                return 1;
            case PackageFormat.LayoutEntry when workflow || template:
                return 2;
            case PackageFormat.ConfigEntry when workflow || config:
                return 3;
            case PackageFormat.ReadmeEntry when workflow || template:
                return 6;
            case PackageFormat.SharedCSharpEntry when workflow:
                return 7;
            case PackageFormat.NugetLockEntry when workflow:
                return 8;
        }

        if (workflow || template)
        {
            if (entry.StartsWith("schemas/", StringComparison.Ordinal) && entry.EndsWith(".json", StringComparison.Ordinal))
            {
                return NameRank(entry, "schemas/".Length, ".json".Length, 4);
            }

            if (entry.StartsWith("prompts/", StringComparison.Ordinal) && entry.EndsWith(".md", StringComparison.Ordinal))
            {
                return NameRank(entry, "prompts/".Length, ".md".Length, 5);
            }
        }

        if (workflow && entry.StartsWith("scripts/", StringComparison.Ordinal) && entry.EndsWith(".js", StringComparison.Ordinal))
        {
            return NameRank(entry, "scripts/".Length, ".js".Length, 9);
        }

        return null;
    }

    private static int NameRank(string entry, int prefix, int suffix, int rank)
    {
        string name = entry[prefix..^suffix];
        if (WorkspaceStore.IsValidName(name))
        {
            return rank;
        }

        throw new InvalidPackageException("entry-name", $"Entry '{Shown(entry)}' has a name that is not valid for a schema or a prompt.", Shown(entry));
    }

    // ── Writing ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Checks that <paramref name="contents"/> would be accepted by <see cref="Read(byte[], YamlReader?, PackageLimits?)"/>:
    /// names and kind (RN-01), limits (RN-04), required entries and readable files (RN-05).
    /// </summary>
    public static void Validate(PackageContents contents, YamlReader? reader = null, PackageLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(contents);
        limits ??= PackageLimits.Default;
        if (contents.Entries.Count > limits.MaxEntries)
        {
            throw TooLarge("too-many-entries", $"The package has {contents.Entries.Count} entries; the limit is {limits.MaxEntries}.");
        }

        long total = 0;
        foreach ((string name, byte[] bytes) in contents.Entries)
        {
            if (EntryNameProblem(name) is { } problem)
            {
                throw new InvalidPackageException("entry-name", $"Entry '{Shown(name)}' is rejected: {problem}.", Shown(name));
            }

            if (Classify(name, contents.Manifest.Kind) == null)
            {
                throw new InvalidPackageException("entry-not-allowed", $"Entry '{name}' is not allowed in a package of kind '{contents.Manifest.Kind}'.", name);
            }

            if (bytes.Length > limits.MaxEntryBytes)
            {
                throw TooLarge("entry-size", $"Entry '{name}' is {bytes.Length} bytes; the limit is {limits.MaxEntryBytes}.", name);
            }

            total += bytes.Length;
        }

        if (total > limits.MaxTotalBytes)
        {
            throw TooLarge("total-size", $"The package is {total} bytes; the limit is {limits.MaxTotalBytes}.");
        }

        if (!PackageFormat.IsValidId(contents.Manifest.Id))
        {
            throw new InvalidPackageException("invalid-manifest", "manifest.json: id must be 32 lower-case hexadecimal digits.", PackageFormat.ManifestEntry);
        }

        ValidateContents(contents, reader);
    }

    /// <summary>
    /// The zip of <paramref name="contents"/>, deterministic (RN-06): entries in the order manifest, workflow (or
    /// template), layout, config, schemas, prompts, README (each group sorted by name), fixed 1980-01-01 time stamps,
    /// optimal Deflate, content bytes as given.
    /// </summary>
    /// <exception cref="InvalidPackageException">The contents would not be a valid package.</exception>
    public static byte[] Write(PackageContents contents, YamlReader? reader = null, PackageLimits? limits = null)
    {
        SyncCSharpField(contents);
        SyncScriptsField(contents);
        Validate(contents, reader, limits);
        string kind = contents.Manifest.Kind;
        using MemoryStream stream = new();
        using (ZipArchive zip = new(stream, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
        {
            foreach ((string name, byte[] bytes) in contents.Entries
                .OrderBy(e => Classify(e.Key, kind)!.Value)
                .ThenBy(e => e.Key, StringComparer.Ordinal))
            {
                ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                entry.LastWriteTime = FixedTime;
                entry.ExternalAttributes = FileAttributes;
                using Stream target = entry.Open();
                target.Write(bytes, 0, bytes.Length);
            }
        }

        return UnixPlatform(stream.ToArray());
    }

    /// <summary>
    /// Keeps the manifest's <c>csharp</c> field in step with the <c>csharp/shared.cs</c> entry (set when the entry exists, removed when it
    /// does not). A package without C# is not touched, so its bytes do not change.
    /// </summary>
    private static void SyncCSharpField(PackageContents contents)
    {
        bool has = contents.Has(PackageFormat.SharedCSharpEntry);
        PackageManifest manifest = contents.Manifest;
        if (has && manifest.CSharp?.Shared != PackageFormat.SharedCSharpEntry)
        {
            PackageManifest updated = manifest.Clone();
            updated.CSharp = new ManifestCSharp { Shared = PackageFormat.SharedCSharpEntry };
            contents.SetManifest(updated);
        }
        else if (!has && manifest.CSharp != null)
        {
            PackageManifest updated = manifest.Clone();
            updated.CSharp = null;
            contents.SetManifest(updated);
        }
    }

    /// <summary>
    /// Keeps the manifest's <c>scripts</c> field in step with the <c>scripts/*.js</c> entries (architecture §18.4). A package without libraries is
    /// not touched, so its bytes do not change.
    /// </summary>
    private static void SyncScriptsField(PackageContents contents)
    {
        List<ManifestScript> wanted = [.. contents.Entries
            .Where(e => e.Key.StartsWith(PackageFormat.ScriptsFolder + "/", StringComparison.Ordinal) && e.Key.EndsWith(".js", StringComparison.Ordinal))
            .OrderBy(e => e.Key, StringComparer.Ordinal)
            .Select(e => new ManifestScript
            {
                Name = e.Key[(PackageFormat.ScriptsFolder.Length + 1)..^3],
                File = e.Key,
                Sha256 = Sha256Of(e.Value)
            })];
        PackageManifest manifest = contents.Manifest;
        string current = System.Text.Json.JsonSerializer.Serialize(manifest.Scripts ?? [], PackageFormat.Json);
        if (current == System.Text.Json.JsonSerializer.Serialize(wanted, PackageFormat.Json))
        {
            return;
        }

        PackageManifest updated = manifest.Clone();
        updated.Scripts = wanted.Count == 0 ? null : wanted;
        contents.SetManifest(updated);
    }

    /// <summary>
    /// Sets the «version made by» host of every central directory record to 3 (Unix): <c>ZipArchive</c> writes the host it
    /// runs on (0 on Windows, 3 elsewhere), which would make the same package a different file on each system. The external
    /// attributes already say «regular file 0644», which is what that host means.
    /// </summary>
    private static byte[] UnixPlatform(byte[] zip)
    {
        int eocd = -1;
        for (int i = zip.Length - 22; i >= 0; i--)
        {
            if (zip[i] == 0x50 && zip[i + 1] == 0x4B && zip[i + 2] == 0x05 && zip[i + 3] == 0x06)
            {
                eocd = i;
                break;
            }
        }

        if (eocd < 0)
        {
            return zip;
        }

        int count = BitConverter.ToUInt16(zip, eocd + 10);
        int position = (int)BitConverter.ToUInt32(zip, eocd + 16);
        for (int i = 0; i < count && position + 46 <= zip.Length; i++)
        {
            if (BitConverter.ToUInt32(zip, position) != 0x02014B50)
            {
                break;
            }

            zip[position + 5] = 3;
            position += 46 + BitConverter.ToUInt16(zip, position + 28) + BitConverter.ToUInt16(zip, position + 30) + BitConverter.ToUInt16(zip, position + 32);
        }

        return zip;
    }

    /// <summary>
    /// Writes <paramref name="contents"/> to <paramref name="path"/> atomically (RN-07): to a temporary file next to it,
    /// read back and validated, then moved over the old file (<c>File.Replace</c>). A failure leaves the old file untouched.
    /// </summary>
    /// <param name="path">The zip to write or replace.</param>
    /// <param name="contents">What to write.</param>
    /// <param name="reader">When given, the workflow must be readable by it (RN-05).</param>
    /// <param name="limits">RN-04 limits.</param>
    /// <param name="afterValidated">Called with the temporary file's path once it has been read back and before it replaces
    /// the old one (tests use it to simulate a crash).</param>
    public static void WriteFile(string path, PackageContents contents, YamlReader? reader = null, PackageLimits? limits = null, Action<string>? afterValidated = null)
    {
        byte[] bytes = Write(contents, reader, limits);
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(folder);
        string temp = Path.Combine(folder, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temp, bytes);
            _ = Read(temp, reader, limits);
            afterValidated?.Invoke(temp);
            if (File.Exists(path))
            {
                ReplaceWithRetry(temp, path);
            }
            else
            {
                File.Move(temp, path);
            }
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    /// <summary>How long <see cref="WriteFile"/> keeps retrying the replace while another process holds the old zip open.</summary>
    internal static readonly TimeSpan ReplaceRetryBudget = TimeSpan.FromSeconds(2);

    /// <summary>
    /// <c>File.Replace</c> with a short bounded retry: on Windows it fails at once ("Access to the path is denied.", or a
    /// sharing violation) while another process has the target open without <c>FILE_SHARE_DELETE</c>, which an antivirus or
    /// the indexer scanning a zip that was just written does for a moment. After <see cref="ReplaceRetryBudget"/> the last
    /// error is thrown and the old file is still untouched.
    /// </summary>
    private static void ReplaceWithRetry(string temp, string path)
    {
        long deadline = Environment.TickCount64 + (long)ReplaceRetryBudget.TotalMilliseconds;
        while (true)
        {
            try
            {
                File.Replace(temp, path, destinationBackupFileName: null);
                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(50);
            }
        }
    }

    // ── Folders ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Writes every entry under <paramref name="directory"/>, resolving each path and refusing any that would leave it
    /// (RN-02; <c>ZipFile.ExtractToDirectory</c> is never used).
    /// </summary>
    public static void ExtractTo(PackageContents contents, string directory)
    {
        ArgumentNullException.ThrowIfNull(contents);
        string root = Path.GetFullPath(directory);
        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);
        foreach ((string name, byte[] bytes) in contents.Entries)
        {
            if (EntryNameProblem(name) is { } problem)
            {
                throw new InvalidPackageException("entry-name", $"Entry '{Shown(name)}' is rejected: {problem}.", Shown(name));
            }

            string target = Path.GetFullPath(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidPackageException("entry-name", $"Entry '{Shown(name)}' resolves outside the destination.", Shown(name));
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, bytes);
        }
    }

    /// <summary>
    /// The contents of a folder with the structure of §4.1 (a working copy, or what <c>package unpack</c> wrote): only
    /// the entries a package allows are taken, anything else (temporary files, stray folders) is ignored.
    /// </summary>
    /// <exception cref="InvalidPackageException">The folder has no <c>manifest.json</c>.</exception>
    public static PackageContents FromDirectory(string directory)
    {
        string root = Path.GetFullPath(directory);
        string manifestPath = Path.Combine(root, PackageFormat.ManifestEntry);
        if (!File.Exists(manifestPath))
        {
            throw new InvalidPackageException("missing-manifest", $"The folder has no {PackageFormat.ManifestEntry}.", PackageFormat.ManifestEntry);
        }

        byte[] manifestBytes = File.ReadAllBytes(manifestPath);
        PackageContents contents = new(ParseManifest(manifestBytes));
        contents.Set(PackageFormat.ManifestEntry, manifestBytes);
        string kind = contents.Manifest.Kind;

        foreach (string name in new[]
        {
            PackageFormat.WorkflowEntry, PackageFormat.TemplateEntry, PackageFormat.LayoutEntry, PackageFormat.ConfigEntry, PackageFormat.ReadmeEntry
        })
        {
            string path = Path.Combine(root, name);
            if (Classify(name, kind) != null && File.Exists(path))
            {
                contents.Set(name, File.ReadAllBytes(path));
            }
        }

        if (kind is PackageFormat.KindWorkflow or PackageFormat.KindTemplate)
        {
            AddFolder(contents, root, PackageFormat.SchemasFolder, ".json");
            AddFolder(contents, root, PackageFormat.PromptsFolder, ".md");
        }

        if (kind == PackageFormat.KindWorkflow)
        {
            AddFolder(contents, root, PackageFormat.ScriptsFolder, ".js");
        }

        string nugetLockPath = Path.Combine(root, PackageFormat.NugetLockEntry);
        if (Classify(PackageFormat.NugetLockEntry, kind) != null && File.Exists(nugetLockPath))
        {
            contents.Set(PackageFormat.NugetLockEntry, File.ReadAllBytes(nugetLockPath));
        }

        string shared = Path.Combine(root, PackageFormat.SharedCSharpEntry.Replace('/', Path.DirectorySeparatorChar));
        if (Classify(PackageFormat.SharedCSharpEntry, kind) != null && File.Exists(shared))
        {
            contents.Set(PackageFormat.SharedCSharpEntry, File.ReadAllBytes(shared));
        }

        return contents;
    }

    private static void AddFolder(PackageContents contents, string root, string folder, string extension)
    {
        string path = Path.Combine(root, folder);
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (string file in Directory.EnumerateFiles(path, "*" + extension).Order(StringComparer.Ordinal))
        {
            string fileName = Path.GetFileName(file);
            if (fileName.EndsWith(extension, StringComparison.Ordinal) && WorkspaceStore.IsValidName(fileName[..^extension.Length]))
            {
                contents.Set($"{folder}/{fileName}", File.ReadAllBytes(file));
            }
        }
    }

    /// <summary>Lower-case hexadecimal SHA-256 of a file (how the index and the edit sessions recognise a zip).</summary>
    public static string Sha256Of(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>Lower-case hexadecimal SHA-256 of bytes.</summary>
    public static string Sha256Of(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static PackageTooLargeException TooLarge(string code, string message, string? entry = null) => new(code, message, entry);
}
