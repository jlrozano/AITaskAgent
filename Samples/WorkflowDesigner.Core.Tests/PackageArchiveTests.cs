using System.IO.Compression;
using System.Text;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesigner.Core.Tests;

/// <summary>Builds zips by hand, to test what the reader must refuse (the writer never produces them).</summary>
internal static class Zips
{
    public const string WorkflowYaml = "name: x\nsteps: []\n";

    public static byte[] Text(string text) => new UTF8Encoding(false).GetBytes(text);

    /// <summary>A valid workflow package's entries: manifest, workflow.yaml and config.json.</summary>
    public static List<(string Name, byte[] Content, int Attributes)> ValidEntries(PackageManifest? manifest = null)
        =>
        [
            ("manifest.json", (manifest ?? PackageManifest.Create("x")).ToBytes(), 0),
            ("workflow.yaml", Text(WorkflowYaml), 0),
            ("config.json", Text("{}"), 0)
        ];

    public static byte[] Build(IEnumerable<(string Name, byte[] Content, int Attributes)> entries)
    {
        using MemoryStream stream = new();
        using (ZipArchive zip = new(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, byte[] content, int attributes) in entries)
            {
                ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                entry.ExternalAttributes = attributes;
                using Stream target = entry.Open();
                target.Write(content, 0, content.Length);
            }
        }

        return stream.ToArray();
    }

    /// <summary>A valid package plus the given extra entries.</summary>
    public static byte[] ValidPlus(params (string Name, byte[] Content, int Attributes)[] extra)
        => Build([.. ValidEntries(), .. extra]);

    /// <summary>The entry names of a zip, in file order.</summary>
    public static List<string> Names(byte[] zip)
    {
        using ZipArchive archive = new(new MemoryStream(zip), ZipArchiveMode.Read);
        return [.. archive.Entries.Select(e => e.FullName)];
    }

    /// <summary>A package's contents as a valid workflow package with the given extras.</summary>
    public static PackageContents Contents(string name = "x")
    {
        PackageContents contents = new(PackageManifest.Create(name));
        contents.SetText("workflow.yaml", WorkflowYaml);
        contents.SetText("config.json", "{}");
        return contents;
    }
}

/// <summary>A stream that counts what is read from it, to prove a reader stops at the limit.</summary>
internal sealed class CountingStream(Stream inner) : Stream
{
    public long Total { get; private set; }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int read = inner.Read(buffer, offset, count);
        Total += read;
        return read;
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>The container: RN-01..07 of the specification (cases 1, 3, 4 and 5 at the archive level).</summary>
public sealed class PackageArchiveTests : IAsyncLifetime
{
    private readonly TestWorkspace _ws = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _ws.DisposeAsync();

    private static (string, byte[], int) Entry(string name, string text = "x", int attributes = 0) => (name, Zips.Text(text), attributes);

    // ── Format and determinism (RN-06) ───────────────────────────────────────

    [Fact]
    public void A_package_is_written_in_the_fixed_order_with_fixed_time_stamps_and_the_same_bytes_every_time()
    {
        PackageContents contents = Zips.Contents("flow");
        contents.SetText("README.md", "hello");
        contents.SetText("prompts/zeta.md", "z");
        contents.SetText("prompts/alpha.md", "a");
        contents.SetText("schemas/B.json", "{ }");
        contents.SetText("schemas/A.json", "{ }");
        contents.SetText("layout.json", "{ \"version\": 1 }");

        byte[] first = PackageArchive.Write(contents, _ws.Reader);
        byte[] second = PackageArchive.Write(contents, _ws.Reader);

        Assert.Equal(first, second);
        Assert.Equal(
            ["manifest.json", "workflow.yaml", "layout.json", "config.json", "schemas/A.json", "schemas/B.json", "prompts/alpha.md", "prompts/zeta.md", "README.md"],
            Zips.Names(first));
        using ZipArchive archive = new(new MemoryStream(first), ZipArchiveMode.Read);
        Assert.All(archive.Entries, e => Assert.Equal(new DateTime(1980, 1, 1, 0, 0, 0), e.LastWriteTime.DateTime));

        PackageContents back = PackageArchive.Read(first, _ws.Reader);
        Assert.True(contents.SameAs(back));
        Assert.Equal("a", back.TryGetText("prompts/alpha.md"));
        Assert.Equal(["A", "B"], back.SchemaNames);
        Assert.Equal(["alpha", "zeta"], back.PromptNames);
    }

    [Fact]
    public void Every_central_directory_record_says_unix_so_the_bytes_do_not_depend_on_the_operating_system()
    {
        byte[] zip = PackageArchive.Write(Zips.Contents("flow"), _ws.Reader);

        int eocd = zip.AsSpan().LastIndexOf(new byte[] { 0x50, 0x4B, 0x05, 0x06 });
        int count = BitConverter.ToUInt16(zip, eocd + 10);
        int position = (int)BitConverter.ToUInt32(zip, eocd + 16);
        for (int i = 0; i < count; i++)
        {
            Assert.Equal(0x02014B50u, BitConverter.ToUInt32(zip, position));
            Assert.Equal(3, zip[position + 5]);
            Assert.Equal(0x81A4u, BitConverter.ToUInt32(zip, position + 38) >> 16);
            position += 46 + BitConverter.ToUInt16(zip, position + 28) + BitConverter.ToUInt16(zip, position + 30) + BitConverter.ToUInt16(zip, position + 32);
        }

        Assert.Equal(3, count);
    }

    [Fact]
    public void The_manifest_keeps_unknown_properties_and_the_templates_list()
    {
        PackageManifest manifest = PackageManifest.Create("flow", description: "Ñandú");
        manifest.Templates = [new System.Text.Json.Nodes.JsonObject { ["template"] = "T", ["stepIds"] = new System.Text.Json.Nodes.JsonArray("a") }];
        byte[] bytes = Zips.Build(Zips.ValidEntries(manifest).Select(e => e.Name == "manifest.json"
            ? (e.Name, Zips.Text(Encoding.UTF8.GetString(e.Content).TrimEnd('}', '\n', ' ') + ",\n  \"future\": { \"a\": 1 }\n}"), 0)
            : e));

        PackageContents contents = PackageArchive.Read(bytes, _ws.Reader);
        PackageManifest again = PackageManifest.Parse(Encoding.UTF8.GetString(contents.Manifest.ToBytes()));

        Assert.Equal("Ñandú", again.Description);
        Assert.Equal("T", again.Templates![0]!["template"]!.GetValue<string>());
        Assert.True(again.Extra!.ContainsKey("future"));
    }

    // ── What is refused (RN-01..03, case 3) ──────────────────────────────────

    public static TheoryData<string, string> HostileEntries => new()
    {
        { "../../evil", "entry-name" },
        { "schemas/../../evil.json", "entry-name" },
        { "C:/x", "entry-name" },
        { "/etc/x", "entry-name" },
        { "a\\b", "entry-name" },
        { "prompts\\a.md", "entry-name" },
        { "prompts/a.md:ads", "entry-name" },
        { "prompts/CON.md", "entry-name" },
        { "schemas/NUL.json", "entry-name" },
        { "schemas/sub/a.json", "entry-name" },
        { "prompts/.md", "entry-name" },
        { "scripts/x.exe", "entry-not-allowed" },
        { "README.txt", "entry-not-allowed" },
        { "template.yaml", "entry-not-allowed" },
        { "schemas/a.JSON", "entry-not-allowed" }
    };

    [Theory]
    [MemberData(nameof(HostileEntries))]
    public void An_entry_outside_the_whitelist_or_with_a_dangerous_name_rejects_the_whole_zip_naming_it(string name, string code)
    {
        byte[] zip = Zips.ValidPlus(Entry(name));

        InvalidPackageException ex = Assert.Throws<InvalidPackageException>(() => PackageArchive.Read(zip, _ws.Reader));

        Assert.Equal(code, ex.Code);
        Assert.Contains(name.Length <= 120 ? name : name[..120], ex.Entry);
    }

    [Fact]
    public void A_symbolic_link_is_refused()
    {
        byte[] zip = Zips.ValidPlus(Entry("schemas/link.json", "/etc/passwd", unchecked((int)0xA1FF0000)));

        Assert.Equal("symlink", Assert.Throws<InvalidPackageException>(() => PackageArchive.Read(zip, _ws.Reader)).Code);
    }

    [Fact]
    public void Two_entries_that_differ_only_in_case_are_refused()
    {
        byte[] zip = Zips.ValidPlus(Entry("schemas/A.json", "{ }"), Entry("schemas/a.json", "{ }"));

        InvalidPackageException ex = Assert.Throws<InvalidPackageException>(() => PackageArchive.Read(zip, _ws.Reader));

        Assert.Equal("duplicate-entry", ex.Code);
    }

    [Fact]
    public void Extraction_never_writes_outside_the_destination()
    {
        PackageContents contents = Zips.Contents();
        contents.Set("../escaped.txt", [1]);
        string folder = Path.Combine(_ws.Root, "extract");

        Assert.Throws<InvalidPackageException>(() => PackageArchive.ExtractTo(contents, folder));

        Assert.False(File.Exists(Path.Combine(_ws.Root, "escaped.txt")));
    }

    // ── Limits (RN-04, case 4) ───────────────────────────────────────────────

    [Fact]
    public void A_zip_over_the_size_limit_is_refused_without_reading_all_of_it()
    {
        using CountingStream stream = new(new MemoryStream(new byte[25 * 1024 * 1024]));

        PackageTooLargeException ex = Assert.Throws<PackageTooLargeException>(() => PackageArchive.Read(stream, _ws.Reader));

        Assert.Equal("zip-size", ex.Code);
        Assert.True(stream.Total < 21L * 1024 * 1024, $"read {stream.Total} bytes");
    }

    [Fact]
    public void More_than_500_entries_are_refused()
    {
        byte[] zip = Zips.ValidPlus([.. Enumerable.Range(0, 501).Select(i => Entry($"prompts/p{i}.md", "x"))]);

        Assert.Equal("too-many-entries", Assert.Throws<PackageTooLargeException>(() => PackageArchive.Read(zip, _ws.Reader)).Code);
    }

    [Fact]
    public void An_entry_over_5_MiB_once_decompressed_is_cut_when_it_passes_the_limit()
    {
        string huge = new('a', 6 * 1024 * 1024);
        byte[] zip = Zips.ValidPlus(Entry("prompts/huge.md", huge));
        Assert.True(zip.Length < 100_000, "the zip is a bomb: tiny compressed");

        PackageTooLargeException ex = Assert.Throws<PackageTooLargeException>(() => PackageArchive.Read(zip, _ws.Reader));

        Assert.Equal("entry-size", ex.Code);
    }

    [Fact]
    public void The_total_decompressed_size_counts_the_bytes_really_read()
    {
        PackageLimits small = new() { MaxTotalBytes = 1000, MaxEntryBytes = 600, RatioFromBytes = long.MaxValue };
        byte[] zip = Zips.ValidPlus(Entry("prompts/a.md", new string('a', 500)), Entry("prompts/b.md", new string('b', 500)));

        PackageTooLargeException ex = Assert.Throws<PackageTooLargeException>(() => PackageArchive.Read(zip, _ws.Reader, small));

        Assert.Equal("total-size", ex.Code);
    }

    [Fact]
    public void An_entry_that_compresses_more_than_100_to_1_is_refused()
    {
        byte[] zip = Zips.ValidPlus(Entry("prompts/blank.md", new string(' ', 300 * 1024)));

        Assert.Equal("compression-ratio", Assert.Throws<InvalidPackageException>(() => PackageArchive.Read(zip, _ws.Reader)).Code);
    }

    // ── Manifest and required entries (RN-05) ────────────────────────────────

    [Fact]
    public void A_zip_without_manifest_that_holds_a_yaml_suggests_the_migration()
    {
        byte[] zip = Zips.Build([("flow.yaml", Zips.Text(Zips.WorkflowYaml), 0)]);

        InvalidPackageException ex = Assert.Throws<InvalidPackageException>(() => PackageArchive.Read(zip, _ws.Reader));

        Assert.Equal("missing-manifest", ex.Code);
        Assert.Contains("migrate", ex.Message);
    }

    [Fact]
    public void A_manifest_from_a_newer_version_is_refused_with_its_own_message()
    {
        PackageManifest manifest = PackageManifest.Create("x");
        manifest.FormatVersion = 2;

        InvalidPackageException ex = Assert.Throws<InvalidPackageException>(() => PackageArchive.Read(Build(manifest), _ws.Reader));

        Assert.Equal("newer-version", ex.Code);
        Assert.Contains("newer", ex.Message);
    }

    private static byte[] Build(PackageManifest manifest) => Zips.Build(Zips.ValidEntries(manifest));

    [Theory]
    [InlineData("format", "other/thing")]
    [InlineData("id", "not-a-valid-id")]
    [InlineData("id", "ABCDEF0123456789ABCDEF0123456789")]
    [InlineData("kind", "mystery")]
    public void A_manifest_with_a_wrong_format_id_or_kind_is_refused(string property, string value)
    {
        PackageManifest manifest = PackageManifest.Create("x");
        switch (property)
        {
            case "format": manifest.Format = value; break;
            case "id": manifest.Id = value; break;
            default: manifest.Kind = value; break;
        }

        Assert.Equal("invalid-manifest", Assert.Throws<InvalidPackageException>(() => PackageArchive.Read(Build(manifest), _ws.Reader)).Code);
    }

    [Fact]
    public void The_workflow_and_the_config_are_required_and_must_be_readable()
    {
        byte[] noConfig = Zips.Build(Zips.ValidEntries().Where(e => e.Name != "config.json"));
        byte[] noWorkflow = Zips.Build(Zips.ValidEntries().Where(e => e.Name != "workflow.yaml"));
        byte[] badConfig = Zips.Build(Zips.ValidEntries().Select(e => e.Name == "config.json" ? (e.Name, Zips.Text("[1]"), 0) : e));
        byte[] brokenConfig = Zips.Build(Zips.ValidEntries().Select(e => e.Name == "config.json" ? (e.Name, Zips.Text("{ not json"), 0) : e));
        byte[] badYaml = Zips.Build(Zips.ValidEntries().Select(e => e.Name == "workflow.yaml" ? (e.Name, Zips.Text("name: x\nsteps:\n  - just text\n"), 0) : e));
        byte[] badSchema = Zips.ValidPlus(Entry("schemas/S.json", "[1]"));

        Assert.Equal("missing-entry", Assert.Throws<InvalidPackageException>(() => PackageArchive.Read(noConfig, _ws.Reader)).Code);
        Assert.Equal("missing-entry", Assert.Throws<InvalidPackageException>(() => PackageArchive.Read(noWorkflow, _ws.Reader)).Code);
        Assert.Equal("invalid-config", Assert.Throws<InvalidPackageException>(() => PackageArchive.Read(badConfig, _ws.Reader)).Code);
        Assert.Equal("invalid-config", Assert.Throws<InvalidPackageException>(() => PackageArchive.Read(brokenConfig, _ws.Reader)).Code);
        Assert.Equal("invalid-workflow", Assert.Throws<InvalidPackageException>(() => PackageArchive.Read(badYaml, _ws.Reader)).Code);
        Assert.Equal("invalid-entry", Assert.Throws<InvalidPackageException>(() => PackageArchive.Read(badSchema, _ws.Reader)).Code);
        // Without a reader the YAML is not parsed (the archive alone does not know the steps).
        _ = PackageArchive.Read(badYaml);
    }

    [Fact]
    public void Something_that_is_not_a_zip_is_refused()
    {
        Assert.Equal("not-a-zip", Assert.Throws<InvalidPackageException>(() => PackageArchive.Read(Zips.Text("this is not a zip"), _ws.Reader)).Code);
    }

    // ── Atomic write (RN-07, case 5) ─────────────────────────────────────────

    [Fact]
    public void A_failure_after_the_temporary_file_is_written_leaves_the_old_zip_readable_and_no_temporary_behind()
    {
        string path = Path.Combine(_ws.Root, "atomic.zip");
        PackageContents v1 = Zips.Contents("atomic");
        v1.SetText("prompts/p.md", "version 1");
        PackageArchive.WriteFile(path, v1, _ws.Reader);
        byte[] before = File.ReadAllBytes(path);

        PackageContents v2 = PackageArchive.Read(path, _ws.Reader);
        v2.SetText("prompts/p.md", "version 2");
        Assert.Throws<IOException>(() => PackageArchive.WriteFile(path, v2, _ws.Reader, afterValidated: _ => throw new IOException("killed")));

        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal("version 1", PackageArchive.Read(path, _ws.Reader).TryGetText("prompts/p.md"));
        Assert.Empty(Directory.GetFiles(_ws.Root, ".atomic.zip.*.tmp"));
    }

    [Fact]
    public async Task A_zip_held_open_for_a_moment_by_another_reader_is_still_replaced()
    {
        // An antivirus or the indexer opens a zip just written without FILE_SHARE_DELETE; on Windows File.Replace then fails
        // at once with "Access to the path is denied.". The write retries for a short while instead.
        string path = Path.Combine(_ws.Root, "scanned.zip");
        PackageContents v1 = Zips.Contents("scanned");
        v1.SetText("prompts/p.md", "version 1");
        PackageArchive.WriteFile(path, v1, _ws.Reader);
        PackageContents v2 = PackageArchive.Read(path, _ws.Reader);
        v2.SetText("prompts/p.md", "version 2");

        // The reader lets go on this same thread and the write has its own: on a runner with few cores, waiting for a thread
        // of the pool to run either of them can take longer than the whole retry budget.
        Task write;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            write = Task.Factory.StartNew(() => PackageArchive.WriteFile(path, v2, _ws.Reader),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Thread.Sleep(300);
        }

        await write;
        Assert.Equal("version 2", PackageArchive.Read(path, _ws.Reader).TryGetText("prompts/p.md"));
        Assert.Empty(Directory.GetFiles(_ws.Root, ".scanned.zip.*.tmp"));
    }

    [Fact]
    public void A_zip_held_open_longer_than_the_retry_budget_fails_and_stays_as_it_was()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // Elsewhere a rename over an open file succeeds, so there is nothing to give up on.
        }

        string path = Path.Combine(_ws.Root, "locked.zip");
        PackageContents v1 = Zips.Contents("locked");
        v1.SetText("prompts/p.md", "version 1");
        PackageArchive.WriteFile(path, v1, _ws.Reader);
        byte[] before = File.ReadAllBytes(path);
        PackageContents v2 = PackageArchive.Read(path, _ws.Reader);
        v2.SetText("prompts/p.md", "version 2");

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Exception error = Assert.ThrowsAny<Exception>(() => PackageArchive.WriteFile(path, v2, _ws.Reader));
            Assert.True(error is UnauthorizedAccessException or IOException, error.GetType().Name);
        }

        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(_ws.Root, ".locked.zip.*.tmp"));
    }

    [Fact]
    public void Contents_that_would_not_read_back_are_never_written()
    {
        string path = Path.Combine(_ws.Root, "never.zip");
        PackageContents bad = Zips.Contents("never");
        bad.SetText("workflow.yaml", "name: x\nsteps:\n  - just text\n");

        Assert.Throws<InvalidPackageException>(() => PackageArchive.WriteFile(path, bad, _ws.Reader));

        Assert.False(File.Exists(path));
        Assert.Empty(Directory.GetFiles(_ws.Root, ".never.zip.*.tmp"));
    }

    [Fact]
    public void A_folder_round_trips_to_the_same_zip()
    {
        PackageContents contents = Zips.Contents("folder");
        contents.SetText("prompts/p.md", "Hello {{input.name}}");
        contents.SetText("schemas/S.json", "{ \"type\": \"object\" }");
        string folder = Path.Combine(_ws.Root, "unpacked");
        PackageArchive.ExtractTo(contents, folder);
        File.WriteAllText(Path.Combine(folder, "stray.tmp"), "ignored");
        File.WriteAllText(Path.Combine(folder, "prompts", "bad name.md"), "ignored");

        PackageContents packed = PackageArchive.FromDirectory(folder);

        Assert.Equal(PackageArchive.Write(contents, _ws.Reader), PackageArchive.Write(packed, _ws.Reader));
    }
}
