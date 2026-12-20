using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesignerWeb.Tests;

/// <summary>
/// Packages over HTTP (specification §9.2, cases 3, 4, 6, 7, 8, 9 and 20 of §14): lifecycle, import of hostile zips,
/// conflict on save, read-only sessions, duplicate ids, recovery after a restart, the 410 of the old routes and the
/// migration of a flat workspace (the secrets and the library have their own classes).
/// </summary>
public sealed class PackageEndpointTests : IClassFixture<WebTestFactory>
{
    private readonly WebTestFactory _factory;
    private readonly HttpClient _client;

    public PackageEndpointTests(WebTestFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private string Workflows => Path.Combine(_factory.Workspace, "workflows");

    private string[] WorkflowFiles() => [.. Directory.EnumerateFileSystemEntries(Workflows).Order()];

    // ── Create, list, lifecycle ──────────────────────────────────────────────

    [Fact]
    public async Task Create_makes_the_zip_lists_it_and_refuses_a_second_one_with_the_same_name()
    {
        var response = await _client.PostJsonAsync("/api/packages", """{ "name": "fresh", "description": "a new one" }""");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var node = (await response.ReadJsonAsync())!;
        Assert.True(PackageFormat.IsValidId(node["id"]!.GetValue<string>()));
        Assert.Equal("fresh.zip", node["file"]!.GetValue<string>());
        Assert.Equal("a new one", node["description"]!.GetValue<string>());
        var contents = PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "fresh"));
        Assert.Equal(node["id"]!.GetValue<string>(), contents.Manifest.Id);
        Assert.Contains("steps: []", contents.TryGetText("workflow.yaml"));
        Assert.NotNull(contents.TryGetText("config.json"));
        Assert.Contains((await (await _client.GetAsync("/api/packages")).ReadJsonAsync())!.AsArray(), p => p!["name"]!.GetValue<string>() == "fresh");

        var again = await _client.PostJsonAsync("/api/packages", """{ "name": "fresh" }""");
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("name_conflict", (await again.ReadJsonAsync())!["code"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/packages", "{}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync("/api/packages", """{ "name": "a/b" }""")).StatusCode);
        var fromConfig = await _client.PostJsonAsync("/api/packages", """{ "name": "from-lib", "fromConfig": "default" }""");
        Assert.Equal(HttpStatusCode.Created, fromConfig.StatusCode);
        Assert.True(File.Exists(Pkg.ZipPath(_factory.Workspace, "from-lib")));
        var missing = await _client.PostJsonAsync("/api/packages", """{ "name": "from-nothing", "fromConfig": "ghost" }""");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("library_item_not_found", (await missing.ReadJsonAsync())!["code"]!.GetValue<string>());
        Assert.False(File.Exists(Pkg.ZipPath(_factory.Workspace, "from-nothing")));
    }

    [Fact]
    public async Task Open_edit_close_writes_each_edit_to_the_zip_by_itself_and_a_409_leaves_it_pending()
    {
        var id = await Pkg.CreateOpenAsync(_client, "lifecycle");
        var zip = Pkg.ZipPath(_factory.Workspace, "lifecycle");
        var before = PackageArchive.Read(zip);

        var open = (await (await _client.PostAsync($"/api/packages/{id}/open", null)).ReadJsonAsync())!;
        Assert.False(string.IsNullOrEmpty(open["editId"]!.GetValue<string>()));
        Assert.False(open["readOnly"]!.GetValue<bool>());
        Assert.False(open["dirty"]!.GetValue<bool>());
        Assert.True(open["trust"]!["trusted"]!.GetValue<bool>());
        Assert.False(open["trust"]!["required"]!.GetValue<bool>());

        // An edit is written to the zip by itself, and only its entry (and the manifest date) changes.
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutJsonAsync($"/api/packages/{id}/prompts/note", """{ "text": "hello" }""")).StatusCode);
        var after = PackageArchive.Read(zip);
        var changed = after.Entries.Keys.Where(k => !before.Entries.TryGetValue(k, out var old) || !old.SequenceEqual(after.Entries[k])).Order().ToArray();
        // manifest.updatedAt has a resolution of one second: it may or may not differ.
        Assert.Contains("prompts/note.md", changed);
        Assert.Empty(changed.Except(["manifest.json", "prompts/note.md"]));
        var detail = (await (await _client.GetAsync($"/api/packages/{id}")).ReadJsonAsync())!;
        Assert.True(detail["package"]!["open"]!.GetValue<bool>());
        Assert.False(detail["session"]!["dirty"]!.GetValue<bool>());

        // Nothing is pending: an explicit save has nothing to write.
        Assert.False((await (await _client.PostAsync($"/api/packages/{id}/save", null)).ReadJsonAsync())!["changed"]!.GetValue<bool>());

        // The zip changed from outside: the next edit reaches the working copy but not the zip (409), and stays pending.
        var outside = PackageArchive.Read(zip);
        outside.SetText("README.md", "edited elsewhere");
        PackageArchive.WriteFile(zip, outside);
        var conflicted = await _client.PutJsonAsync($"/api/packages/{id}/prompts/lost", """{ "text": "x" }""");
        Assert.Equal(HttpStatusCode.Conflict, conflicted.StatusCode);
        Assert.Equal("modified", (await conflicted.ReadJsonAsync())!["conflict"]!.GetValue<string>());
        Assert.True((await (await _client.GetAsync($"/api/packages/{id}")).ReadJsonAsync())!["session"]!["dirty"]!.GetValue<bool>());
        Assert.DoesNotContain("lost", PackageArchive.Read(zip).PromptNames);

        var refused = await _client.PostAsync($"/api/packages/{id}/close", null);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("has_changes", (await refused.ReadJsonAsync())!["code"]!.GetValue<string>());

        // Closing with discard drops the working copy: what could not be written to the zip is gone.
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PostJsonAsync($"/api/packages/{id}/close", """{ "discard": true }""")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/packages/{id}/prompts")).StatusCode);
        Assert.DoesNotContain("lost", PackageArchive.Read(zip).PromptNames);
        Assert.Null((await (await _client.GetAsync($"/api/packages/{id}")).ReadJsonAsync())!["session"]);

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/packages/{id}")).StatusCode);
        Assert.False(File.Exists(zip));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync($"/api/packages/{id}")).StatusCode);
    }

    [Fact]
    public async Task Rename_keeps_the_id_and_refuses_a_name_in_use()
    {
        var id = (await (await _client.PostJsonAsync("/api/packages", """{ "name": "before-rename" }""")).ReadJsonAsync())!["id"]!.GetValue<string>();
        await _client.PostJsonAsync("/api/packages", """{ "name": "taken-name" }""");

        var rename = await _client.PostJsonAsync($"/api/packages/{id}/rename", """{ "name": "after-rename" }""");

        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        var node = (await rename.ReadJsonAsync())!;
        Assert.Equal(id, node["id"]!.GetValue<string>());
        Assert.Equal("after-rename", node["name"]!.GetValue<string>());
        Assert.False(File.Exists(Pkg.ZipPath(_factory.Workspace, "before-rename")));
        Assert.Equal("after-rename", PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "after-rename")).Manifest.Name);

        var taken = await _client.PostJsonAsync($"/api/packages/{id}/rename", """{ "name": "taken-name" }""");
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Equal("name_conflict", (await taken.ReadJsonAsync())!["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostJsonAsync($"/api/packages/{id}/rename", "{}")).StatusCode);
    }

    [Fact]
    public async Task Save_as_creates_another_package_with_a_new_id_and_leaves_the_original()
    {
        var id = await Pkg.CreateOpenAsync(_client, "original");
        await _client.PutJsonAsync($"/api/packages/{id}/prompts/only-in-copy", """{ "text": "x" }""");
        var original = File.ReadAllBytes(Pkg.ZipPath(_factory.Workspace, "original"));

        var saveAs = await _client.PostJsonAsync($"/api/packages/{id}/save-as", """{ "name": "the-copy" }""");

        Assert.Equal(HttpStatusCode.Created, saveAs.StatusCode);
        var copy = (await saveAs.ReadJsonAsync())!;
        Assert.NotEqual(id, copy["id"]!.GetValue<string>());
        Assert.Equal("the-copy", copy["name"]!.GetValue<string>());
        Assert.Equal(original, File.ReadAllBytes(Pkg.ZipPath(_factory.Workspace, "original")));
        Assert.Contains("only-in-copy", PackageArchive.Read(Pkg.ZipPath(_factory.Workspace, "the-copy")).PromptNames);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostJsonAsync($"/api/packages/{copy["id"]!.GetValue<string>()}/save-as", """{ "name": "original" }""")).StatusCode);
    }

    // ── Case 6: the zip modified from outside ────────────────────────────────

    [Fact]
    public async Task Saving_after_the_zip_changed_outside_is_409_force_overwrites_and_save_as_gives_a_new_id()
    {
        var id = await Pkg.CreateOpenAsync(_client, "conflicted");
        var zip = Pkg.ZipPath(_factory.Workspace, "conflicted");
        var outside = PackageArchive.Read(zip);
        outside.SetText("README.md", "edited elsewhere");
        PackageArchive.WriteFile(zip, outside);
        // The edit reaches the working copy; the automatic write to the zip is refused with the same 409 as saving.
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PutJsonAsync($"/api/packages/{id}/prompts/mine", """{ "text": "my edit" }""")).StatusCode);

        var save = await _client.PostAsync($"/api/packages/{id}/save", null);

        Assert.Equal(HttpStatusCode.Conflict, save.StatusCode);
        var body = (await save.ReadJsonAsync())!;
        Assert.Equal("conflict", body["code"]!.GetValue<string>());
        Assert.Equal("modified", body["conflict"]!.GetValue<string>());
        Assert.NotNull(body["savedAt"]);
        Assert.DoesNotContain("mine", PackageArchive.Read(zip).PromptNames);

        var copy = await _client.PostJsonAsync($"/api/packages/{id}/save-as", """{ "name": "conflicted-mine" }""");
        Assert.Equal(HttpStatusCode.Created, copy.StatusCode);
        Assert.NotEqual(id, (await copy.ReadJsonAsync())!["id"]!.GetValue<string>());

        // After "save as" the session edits the copy: reopen the original and force over the outside change.
        var reopened = await Pkg.OpenAsync(_client, "conflicted");
        Assert.Equal(id, reopened);
        var outside2 = PackageArchive.Read(zip);
        outside2.SetText("README.md", "edited elsewhere again");
        PackageArchive.WriteFile(zip, outside2);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PutJsonAsync($"/api/packages/{id}/prompts/forced", """{ "text": "forced" }""")).StatusCode);
        var forced = await _client.PostJsonAsync($"/api/packages/{id}/save", """{ "force": true }""");
        Assert.Equal(HttpStatusCode.OK, forced.StatusCode);
        Assert.Contains("forced", PackageArchive.Read(zip).PromptNames);
    }

    // ── Case 8: duplicate ids ────────────────────────────────────────────────

    [Fact]
    public async Task Two_zips_with_the_same_id_are_listed_with_duplicate_id_and_a_new_id_resolves_it()
    {
        var id = Pkg.WriteZip(_factory.Workspace, "dup-a", Pkg.EmptyWorkflow);
        File.Copy(Pkg.ZipPath(_factory.Workspace, "dup-a"), Pkg.ZipPath(_factory.Workspace, "dup-b"));

        var list = (await (await _client.GetAsync("/api/packages")).ReadJsonAsync())!.AsArray()
            .Where(p => p!["name"]!.GetValue<string>() is "dup-a" or "dup-b").ToList();
        Assert.Equal(2, list.Count);
        Assert.All(list, p => Assert.Contains(p!["problems"]!.AsArray(), x => x!.GetValue<string>().Contains("duplicate-id")));

        var open = await _client.PostAsync($"/api/packages/{id}/open", null);
        Assert.Equal(HttpStatusCode.Conflict, open.StatusCode);
        var body = (await open.ReadJsonAsync())!;
        Assert.Equal("duplicate-id", body["code"]!.GetValue<string>());
        Assert.Equal(2, body["files"]!.AsArray().Count);

        var fixedUp = await _client.PostJsonAsync("/api/packages/new-id", """{ "name": "dup-b" }""");
        Assert.Equal(HttpStatusCode.OK, fixedUp.StatusCode);
        Assert.NotEqual(id, (await fixedUp.ReadJsonAsync())!["id"]!.GetValue<string>());
        var after = (await (await _client.GetAsync("/api/packages")).ReadJsonAsync())!.AsArray()
            .Where(p => p!["name"]!.GetValue<string>() is "dup-a" or "dup-b").ToList();
        Assert.All(after, p => Assert.Empty(p!["problems"]!.AsArray()));
        Assert.Equal(HttpStatusCode.OK, (await _client.PostAsync($"/api/packages/{id}/open", null)).StatusCode);
    }

    // ── Case 9: recovery after a restart ─────────────────────────────────────

    [Fact]
    public async Task A_working_copy_with_unsaved_changes_is_offered_after_a_restart_and_can_be_recovered()
    {
        var first = new WebTestFactory { KeepFiles = true };
        string id;
        try
        {
            var client = first.CreateClient();
            id = await Pkg.CreateOpenAsync(client, "recover-me");
            // Applying a library configuration is the one edit that is not written to the zip by itself: it stays unsaved.
            const string gamma = """{ "DefaultProfile": "default", "Providers": { "gamma": { "ServiceType": "openai", "BaseUrl": "http://localhost:1", "ApiKey": "${GAMMA_KEY}" } }, "Profiles": { "default": { "Provider": "gamma", "Model": "m" } } }""";
            var source = await Pkg.CreateOpenAsync(client, "recover-src");
            Http.AssertConfigSaved(await client.PutJsonAsync($"/api/packages/{source}/config", gamma));
            Assert.Equal(HttpStatusCode.Created, (await client.PostJsonAsync("/api/library/configs", new { name = "recover-lib", fromPackage = source, secrets = "keep" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostJsonAsync("/api/library/configs/recover-lib/apply", new { package = id })).StatusCode);
        }
        finally
        {
            first.Dispose(); // the "kill": the backend goes away with the package open and dirty
        }

        try
        {
            using var second = new WebTestFactory { Extra = { ["WorkflowDesigner:Workspace"] = first.Workspace } };
            var client = second.CreateClient();

            var ask = (await (await client.PostAsync($"/api/packages/{id}/open", null)).ReadJsonAsync())!;
            Assert.True(ask["recoverable"]?.GetValue<bool>() == true, "The open of the orphan working copy answered: " + ask.ToJsonString());
            Assert.Null(ask["editId"]);

            var recovered = (await (await client.PostJsonAsync($"/api/packages/{id}/open", """{ "recovery": "recover" }""")).ReadJsonAsync())!;
            Assert.True(recovered["recovered"]!.GetValue<bool>());
            Assert.True(recovered["dirty"]!.GetValue<bool>());
            Assert.Contains("gamma", (await (await client.GetAsync($"/api/packages/{id}/config")).ReadJsonAsync())!["Providers"]!.AsObject().Select(p => p.Key));
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostJsonAsync($"/api/packages/{id}/open", """{ "recovery": "maybe" }""")).StatusCode);
        }
        finally
        {
            // The second host may still hold a file (script worker, lock) for a moment after disposal: retry a few times,
            // and only the "file in use" kinds of failure are tolerated at the end (the folder lives under temp).
            for (var attempt = 1; Directory.Exists(first.BaseDirectory); attempt++)
            {
                try
                {
                    Directory.Delete(first.BaseDirectory, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt >= 10)
                    {
                        break;
                    }

                    await Task.Delay(100 * attempt);
                }
            }
        }
    }

    // ── Read-only sessions (RN-08) ───────────────────────────────────────────

    [Fact]
    public async Task A_package_held_by_another_process_opens_read_only_and_every_write_is_423()
    {
        var id = Pkg.WriteZip(_factory.Workspace, "held-elsewhere", Pkg.EmptyWorkflow);
        var me = Process.GetCurrentProcess();
        var lockFile = Path.Combine(Workflows, ".held-elsewhere.zip.lock");
        await File.WriteAllTextAsync(lockFile, JsonSerializer.Serialize(new
        {
            owner = $"{me.Id}:{me.StartTime.ToUniversalTime().Ticks}",
            host = Environment.MachineName,
            instance = "another-store"
        }));

        try
        {
            var open = (await (await _client.PostAsync($"/api/packages/{id}/open", null)).ReadJsonAsync())!;
            Assert.True(open["readOnly"]!.GetValue<bool>());
            Assert.Contains("pid", open["lockedBy"]!.GetValue<string>());
            Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/packages/{id}/workflow")).StatusCode);
            Assert.True((await (await _client.GetAsync("/api/packages")).ReadJsonAsync())!.AsArray()
                .Single(p => p!["id"]!.GetValue<string>() == id)!["readOnly"]!.GetValue<bool>());

            var put = await _client.PutJsonAsync($"/api/packages/{id}/prompts/p", """{ "text": "x" }""");
            Assert.Equal((HttpStatusCode)423, put.StatusCode);
            Assert.Equal("read_only", (await put.ReadJsonAsync())!["code"]!.GetValue<string>());
            Assert.Equal((HttpStatusCode)423, (await _client.PutJsonAsync($"/api/packages/{id}/workflow", """{ "document": { "name": "x", "steps": [] } }""")).StatusCode);
            Assert.Equal((HttpStatusCode)423, (await _client.PostJsonAsync($"/api/packages/{id}/rename", """{ "name": "nope" }""")).StatusCode);
            Assert.Equal((HttpStatusCode)423, (await _client.DeleteAsync($"/api/packages/{id}")).StatusCode);
        }
        finally
        {
            await _client.PostJsonAsync($"/api/packages/{id}/close", """{ "discard": true }""");
            File.Delete(lockFile);
        }
    }

    // ── Import (cases 3 and 4) ───────────────────────────────────────────────

    private static byte[] WithEntries(params (string Name, byte[] Data, Action<ZipArchiveEntry>? Configure)[] extra)
    {
        var bytes = PackageArchive.Write(Pkg.Contents("hostile", Pkg.EmptyWorkflow));
        using var stream = new MemoryStream();
        stream.Write(bytes);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        {
            foreach (var (name, data, configure) in extra)
            {
                var entry = zip.CreateEntry(name);
                configure?.Invoke(entry);
                using var entryStream = entry.Open();
                entryStream.Write(data);
            }
        }

        return stream.ToArray();
    }

    private static readonly byte[] Json = "{}"u8.ToArray();

    public static TheoryData<string> HostileEntries() =>
    [
        "../../evil",
        "../x",
        "/etc/x",
        "C:/x",
        "a\\b",
        "prompts/a.md:ads",
        "prompts/CON.md",
        "scripts/x.exe",
        "schemas/sub/a.json"
    ];

    [Theory]
    [MemberData(nameof(HostileEntries))]
    public async Task Importing_a_zip_with_a_hostile_entry_is_422_and_the_workspace_does_not_change(string entryName)
    {
        var before = WorkflowFiles();
        var zip = WithEntries((entryName, Json, null));

        var response = await _client.PostAsync("/api/packages/import?name=hostile", Pkg.ZipBody(zip));

        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        var body = (await response.ReadJsonAsync())!;
        Assert.False(string.IsNullOrEmpty(body["code"]!.GetValue<string>()));
        Assert.False(string.IsNullOrEmpty(body["error"]!.GetValue<string>()));
        Assert.Equal(before, WorkflowFiles());
    }

    [Fact]
    public async Task Importing_duplicates_by_case_symlinks_and_bombs_is_rejected_without_writing()
    {
        var before = WorkflowFiles();

        var duplicate = await _client.PostAsync("/api/packages/import?name=dup", Pkg.ZipBody(WithEntries(("schemas/A.json", Json, null), ("schemas/a.json", Json, null))));
        Assert.Equal((HttpStatusCode)422, duplicate.StatusCode);
        Assert.Equal("duplicate-entry", (await duplicate.ReadJsonAsync())!["code"]!.GetValue<string>());

        // A Unix symlink: the file type S_IFLNK in the high half of the external attributes.
        var link = WithEntries(("prompts/link.md", "target"u8.ToArray(), e => e.ExternalAttributes = unchecked((int)(0xA1FFu << 16))));
        var symlink = await _client.PostAsync("/api/packages/import?name=link", Pkg.ZipBody(link));
        Assert.Equal((HttpStatusCode)422, symlink.StatusCode);

        // 4 MiB of zeros inside a few KB: over the 100:1 ratio, under the entry size limit.
        var bomb = await _client.PostAsync("/api/packages/import?name=bomb", Pkg.ZipBody(WithEntries(("prompts/big.md", new byte[4 * 1024 * 1024], null))));
        Assert.Equal((HttpStatusCode)422, bomb.StatusCode);
        Assert.Equal("compression-ratio", (await bomb.ReadJsonAsync())!["code"]!.GetValue<string>());

        // 6 MiB of zeros: over the entry size limit, cut while decompressing.
        var huge = await _client.PostAsync("/api/packages/import?name=huge", Pkg.ZipBody(WithEntries(("prompts/huge.md", new byte[6 * 1024 * 1024], null))));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, huge.StatusCode);

        Assert.Equal(before, WorkflowFiles());
    }

    [Fact]
    public async Task Not_a_zip_or_not_a_package_is_422_and_other_content_types_or_empty_bodies_are_rejected()
    {
        var before = WorkflowFiles();

        var garbage = await _client.PostAsync("/api/packages/import?name=junk", Pkg.ZipBody("this is not a zip"u8.ToArray()));
        Assert.Equal((HttpStatusCode)422, garbage.StatusCode);
        Assert.Equal("not-a-zip", (await garbage.ReadJsonAsync())!["code"]!.GetValue<string>());

        var noManifest = new MemoryStream();
        using (var zip = new ZipArchive(noManifest, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("flow.yaml").Open());
            writer.Write("name: x\nsteps: []\n");
        }

        var missing = await _client.PostAsync("/api/packages/import?name=loose", Pkg.ZipBody(noManifest.ToArray()));
        Assert.Equal((HttpStatusCode)422, missing.StatusCode);
        Assert.Equal("missing-manifest", (await missing.ReadJsonAsync())!["code"]!.GetValue<string>());
        Assert.Contains("migrate", (await missing.ReadJsonAsync())!["error"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await _client.PostJsonAsync("/api/packages/import", """{ "zip": true }""")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsync("/api/packages/import", null)).StatusCode);
        Assert.Equal(before, WorkflowFiles());
    }

    [Fact]
    public async Task A_zip_over_20_MiB_is_413_before_it_is_read_and_so_are_too_many_entries()
    {
        var before = WorkflowFiles();

        var big = await _client.PostAsync("/api/packages/import?name=big", Pkg.ZipBody(new byte[21 * 1024 * 1024]));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
        Assert.Contains("20 MiB", (await big.ReadJsonAsync())!["error"]!.GetValue<string>());

        // Without a declared length (chunked) the limit applies while reading.
        var chunked = new StreamContent(new ZeroStream(21L * 1024 * 1024));
        chunked.Headers.ContentType = new("application/zip");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await _client.PostAsync("/api/packages/import?name=chunked", chunked)).StatusCode);

        var many = WithEntries([.. Enumerable.Range(0, 501).Select(i => ($"schemas/s{i:D3}.json", Json, (Action<ZipArchiveEntry>?)null))]);
        var tooMany = await _client.PostAsync("/api/packages/import?name=many", Pkg.ZipBody(many));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooMany.StatusCode);
        Assert.Equal("too-many-entries", (await tooMany.ReadJsonAsync())!["code"]!.GetValue<string>());

        Assert.Equal(before, WorkflowFiles());
    }

    [Fact]
    public async Task Exporting_and_importing_a_package_makes_a_copy_with_a_new_id()
    {
        var id = await Pkg.IdAsync(_client, "hello-script");
        var zip = await (await _client.GetAsync($"/api/packages/{id}/export")).Content.ReadAsByteArrayAsync();

        var named = await _client.PostAsync("/api/packages/import?name=hello-copy", Pkg.ZipBody(zip, "application/x-zip-compressed"));

        Assert.Equal(HttpStatusCode.Created, named.StatusCode);
        var copy = (await named.ReadJsonAsync())!;
        Assert.Equal("hello-copy", copy["name"]!.GetValue<string>());
        Assert.NotEqual(id, copy["id"]!.GetValue<string>());
        Assert.True(File.Exists(Pkg.ZipPath(_factory.Workspace, "hello-copy")));

        // The id was in use and the manifest name too: without ?name= the name conflicts.
        var clash = await _client.PostAsync("/api/packages/import", Pkg.ZipBody(zip));
        Assert.Equal(HttpStatusCode.Conflict, clash.StatusCode);

        // And the copy runs.
        var run = await Http.StartRunAsync(_client, Samples.HelloRunBody(copy["id"]!.GetValue<string>(), "saved"));
        Assert.Equal("completed", (await Http.WaitRunAsync(_client, run))["status"]!.GetValue<string>());
    }

    private sealed class ZeroStream(long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, length - _position);
            Array.Clear(buffer, offset, n);
            _position += n;
            return n;
        }
    }

    // ── Case 20: the old routes ──────────────────────────────────────────────

    public static TheoryData<string, string, string> OldRoutes() => new()
    {
        { "GET", "/api/workflows", "GET /api/packages" },
        { "GET", "/api/workflows/hello-script", "GET /api/packages/{id}/workflow" },
        { "PUT", "/api/workflows/hello-script", "PUT /api/packages/{id}/workflow" },
        { "DELETE", "/api/workflows/hello-script", "DELETE /api/packages/{id}" },
        { "POST", "/api/workflows/validate", "POST /api/packages/{id}/validate" },
        { "GET", "/api/environment", "GET /api/packages/{id}/config" },
        { "PUT", "/api/environment", "PUT /api/packages/{id}/config" },
        { "GET", "/api/schemas", "GET /api/packages/{id}/schemas" },
        { "GET", "/api/schemas/greeting", "GET /api/packages/{id}/schemas/{name}" },
        { "PUT", "/api/schemas/greeting", "PUT /api/packages/{id}/schemas/{name}" },
        { "DELETE", "/api/schemas/greeting", "DELETE /api/packages/{id}/schemas/{name}" },
        { "GET", "/api/prompts", "GET /api/packages/{id}/prompts" },
        { "GET", "/api/prompts/greeter", "GET /api/packages/{id}/prompts/{name}" },
        { "PUT", "/api/prompts/greeter", "PUT /api/packages/{id}/prompts/{name}" },
        { "DELETE", "/api/prompts/greeter", "DELETE /api/packages/{id}/prompts/{name}" },
        { "GET", "/api/tools", "GET /api/packages/{id}/tools" }
    };

    [Theory]
    [MemberData(nameof(OldRoutes))]
    public async Task The_routes_of_the_flat_workspace_answer_410_with_the_new_route(string method, string url, string replacement)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method is "PUT" or "POST")
        {
            request.Content = Http.JsonBody("{}");
        }

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
        var body = (await response.ReadJsonAsync())!;
        Assert.Equal("gone", body["code"]!.GetValue<string>());
        Assert.Equal(replacement, body["replacement"]!.GetValue<string>());
        Assert.Contains(replacement, body["error"]!.GetValue<string>());
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task The_stateless_yaml_routes_and_catalog_survive()
    {
        Assert.Equal(HttpStatusCode.OK, (await _client.PostJsonAsync("/api/workflows/to-yaml", """{ "document": { "name": "x", "steps": [] } }""")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.PostJsonAsync("/api/workflows/from-yaml", """{ "yaml": "name: x\nsteps: []\n" }""")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/catalog")).StatusCode);
    }

    // ── Migration of a flat workspace ────────────────────────────────────────

    [Fact]
    public async Task Migrate_reports_with_dry_run_converts_on_demand_and_is_idempotent()
    {
        using var factory = new WebTestFactory();
        var workspace = factory.Workspace;
        Directory.CreateDirectory(Path.Combine(workspace, "workflows"));
        File.WriteAllText(Path.Combine(workspace, "environment.json"), """{ "Providers": {}, "Profiles": {} }""");
        File.WriteAllText(Path.Combine(workspace, "workflows", "legacy.yaml"),
            "name: legacy\nsteps:\n  - id: s\n    type: ScriptStep\n    script: return 1;\n");
        var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/workspace/migrate", null)).StatusCode);

        foreach (var body in new[] { """{ "dryRun": true }""", "{}" })
        {
            var dry = (await (await client.PostJsonAsync("/api/workspace/migrate", body)).ReadJsonAsync())!;
            Assert.True(dry["needed"]!.GetValue<bool>());
            Assert.True(dry["dryRun"]!.GetValue<bool>());
            Assert.Equal("legacy", dry["packages"]![0]!["name"]!.GetValue<string>());
            Assert.True(File.Exists(Path.Combine(workspace, "workflows", "legacy.yaml")));
            Assert.False(File.Exists(Path.Combine(workspace, "workflows", "legacy.zip")));
        }

        var done = (await (await client.PostJsonAsync("/api/workspace/migrate", """{ "dryRun": false }""")).ReadJsonAsync())!;
        Assert.False(done["dryRun"]!.GetValue<bool>());
        Assert.Empty(done["errors"]!.AsArray());
        Assert.True(File.Exists(Path.Combine(workspace, "workflows", "legacy.zip")));
        Assert.False(File.Exists(Path.Combine(workspace, "workflows", "legacy.yaml")));
        Assert.True(File.Exists(Path.Combine(workspace, "library", "configs", "default.zip")));
        Assert.True(Directory.Exists(Path.Combine(workspace, "legacy")));

        var id = await Pkg.OpenAsync(client, "legacy");
        var run = await Http.StartRunAsync(client, $$"""{ "package": "{{id}}", "source": "saved", "input": {} }""");
        Assert.Equal("completed", (await Http.WaitRunAsync(client, run))["status"]!.GetValue<string>());

        var again = (await (await client.PostJsonAsync("/api/workspace/migrate", """{ "dryRun": false }""")).ReadJsonAsync())!;
        Assert.False(again["needed"]!.GetValue<bool>());
    }
}
