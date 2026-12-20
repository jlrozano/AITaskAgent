using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Library;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Tests;

/// <summary>P3a: the library of configurations (specification §6.2, RF-10..14): save from a package, apply (replace or merge), create a package from one, edit, import, export, rename, delete.</summary>
public sealed class LibraryConfigTests
{
    private const string Secret = "sk-test-0123456789-SECRET";
    private const string HeaderSecret = "Bearer HEADER-SECRET-987";
    private const string Password = "correct horse battery staple";

    private static JsonObject Environment(string apiKey, string model = "fake-model") => new()
    {
        ["DefaultProfile"] = "default",
        ["Providers"] = new JsonObject
        {
            ["Fake"] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://localhost:1", ["ApiKey"] = apiKey },
            ["Env"] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://localhost:2", ["ApiKey"] = "${SOME_VARIABLE}" }
        },
        ["Profiles"] = new JsonObject { ["default"] = new JsonObject { ["Provider"] = "Fake", ["Model"] = model } },
        ["Storage"] = new JsonObject { ["Context"] = new JsonObject { ["Type"] = "memory" } },
        ["Mcp"] = new JsonArray(new JsonObject
        {
            ["Name"] = "docs", ["TransportType"] = "StreamableHttp", ["Url"] = "http://localhost:9/mcp",
            ["Headers"] = new JsonObject { ["Authorization"] = HeaderSecret }
        })
    };

    private static JsonObject Plain(string provider, string baseUrl, string role, string model) => new()
    {
        ["DefaultProfile"] = role,
        ["Providers"] = new JsonObject { [provider] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = baseUrl, ["ApiKey"] = "${FAKE_KEY}" } },
        ["Profiles"] = new JsonObject { [role] = new JsonObject { ["Provider"] = provider, ["Model"] = model } }
    };

    private static JsonObject Raw(PackageSession session) => (JsonObject)JsonNode.Parse(File.ReadAllText(session.Workspace.ConfigPath))!;

    private static string KeyOf(JsonObject config, string provider) => config["Providers"]![provider]!["ApiKey"]!.GetValue<string>();

    private static string LibraryFile(TestWorkspace ws, string kind, string name) => Path.Combine(ws.Root, "library", kind, name + ".zip");

    private static async Task<TestWorkspace> WithTeamConfigAsync()
    {
        TestWorkspace ws = new(keys: TestKeys.NewUnlocked(Password));
        ws.Environment.Save(Environment(Secret));
        ws.Library.SaveConfigFromPackage("team", ws.Main, SecretsExportMode.Keep, description: "Shared team configuration");
        await Task.CompletedTask;
        return ws;
    }

    // ── RF-10: save from a package ───────────────────────────────────────────

    [Fact]
    public async Task A_package_configuration_is_saved_to_the_library_with_or_without_its_keys()
    {
        await using TestWorkspace ws = new(keys: TestKeys.NewUnlocked(Password));
        ws.Environment.Save(Environment(Secret));

        LibraryItemSummary kept = ws.Library.SaveConfigFromPackage("team", ws.Main, SecretsExportMode.Keep, description: "Shared team configuration");

        Assert.Equal("config", kept.Kind);
        Assert.Equal("team.zip", kept.File);
        Assert.True(kept.HasSecrets);
        Assert.Equal("Shared team configuration", kept.Description);
        Assert.True(File.Exists(LibraryFile(ws, "configs", "team")));
        PackageContents zip = PackageArchive.Read(LibraryFile(ws, "configs", "team"), ws.Reader);
        Assert.Equal(PackageFormat.KindConfig, zip.Manifest.Kind);
        Assert.Equal(["config.json", "manifest.json"], zip.Entries.Keys.Order(StringComparer.Ordinal));
        JsonObject saved = (JsonObject)JsonNode.Parse(zip.TryGetText(PackageFormat.ConfigEntry)!)!;
        Assert.StartsWith(ApiKeySecrets.PrefixV2, KeyOf(saved, "Fake"));
        Assert.NotNull(ConfigSecrets.GetVerifier(saved));
        Assert.DoesNotContain(Secret, zip.TryGetText(PackageFormat.ConfigEntry)!);

        LibraryItemSummary stripped = ws.Library.SaveConfigFromPackage("bare", ws.Main, SecretsExportMode.Strip);
        Assert.False(stripped.HasSecrets);
        string bare = PackageArchive.Read(LibraryFile(ws, "configs", "bare"), ws.Reader).TryGetText(PackageFormat.ConfigEntry)!;
        Assert.DoesNotContain("enc:", bare);
        Assert.DoesNotContain("Secrets", bare);
        Assert.Contains("${WD_FAKE_APIKEY}", bare);
        Assert.Contains("${WD_DOCS_AUTHORIZATION}", bare);
        Assert.Contains("${SOME_VARIABLE}", bare);

        Assert.Equal(["bare", "team"], ws.Library.List(LibraryKind.Config).Select(i => i.Name));
        Assert.Empty(ws.Library.List(LibraryKind.Template));
    }

    [Fact]
    public async Task Saving_over_an_existing_name_needs_overwrite_and_keeps_the_id()
    {
        await using TestWorkspace ws = await WithTeamConfigAsync();
        string id = ws.Library.Get(LibraryKind.Config, "team").Id!;

        Assert.Throws<LibraryNameConflictException>(() => ws.Library.SaveConfigFromPackage("team", ws.Main, SecretsExportMode.Keep));
        Assert.Throws<InvalidWorkspaceNameException>(() => ws.Library.SaveConfigFromPackage("../evil", ws.Main, SecretsExportMode.Keep));

        ws.Library.SaveConfigFromPackage("team", ws.Main, SecretsExportMode.Strip, overwrite: true);
        Assert.Equal(id, ws.Library.Get(LibraryKind.Config, "team").Id);
        Assert.False(ws.Library.Get(LibraryKind.Config, "team").HasSecrets);
    }

    [Fact]
    public async Task Saving_a_configuration_with_v1_keys_while_unlocked_stores_them_as_v2()
    {
        await using TestWorkspace ws = new(keys: TestKeys.NewUnlocked(Password));
        File.WriteAllText(ws.Store.ConfigPath, Environment(ApiKeySecrets.Encrypt(ws.Protector, Secret)).ToJsonString());

        ws.Library.SaveConfigFromPackage("migrated", ws.Main, SecretsExportMode.Keep);

        JsonObject saved = (JsonObject)JsonNode.Parse(PackageArchive.Read(LibraryFile(ws, "configs", "migrated"), ws.Reader).TryGetText(PackageFormat.ConfigEntry)!)!;
        Assert.StartsWith(ApiKeySecrets.PrefixV2, KeyOf(saved, "Fake"));
        // The package's own file was not touched by saving to the library.
        Assert.StartsWith(ApiKeySecrets.Prefix, KeyOf(Raw(ws.Main), "Fake"));
        Assert.DoesNotContain(ApiKeySecrets.PrefixV2, KeyOf(Raw(ws.Main), "Fake"));
    }

    // ── RF-11, RF-12: apply ──────────────────────────────────────────────────

    [Fact]
    public async Task Replace_makes_the_package_configuration_the_librarys_and_leaves_it_unsaved()
    {
        await using TestWorkspace ws = await WithTeamConfigAsync();
        PackageSession other = ws.NewPackage("other");
        other.Config.Save(Plain("Old", "http://old", "writer", "m1"));
        ws.Packages.Save(other);
        Assert.False(ws.Packages.HasChanges(other));

        ConfigApplyResult result = ws.Library.ApplyConfig("team", other, ApplyMode.Replace);

        Assert.Equal("replace", result.Mode);
        Assert.Empty(result.Conflicts);
        Assert.Empty(result.Reenter);
        JsonObject applied = Raw(other);
        Assert.Equal(["Env", "Fake"], applied["Providers"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Null(applied["Providers"]!["Old"]);
        Assert.Equal(KeyOf(Raw(ws.Main), "Fake"), KeyOf(applied, "Fake"));
        Assert.True(ws.Packages.HasChanges(other));

        // Saving keeps the keys readable with the same password (same salt as the library's, now the package's own).
        ws.Packages.Save(other);
        Assert.Equal(Secret, other.Config.ReadForEngine()!["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal(HeaderSecret, other.Config.ReadForEngine()!["Mcp"]![0]!["Headers"]!["Authorization"]!.GetValue<string>());
    }

    [Fact]
    public async Task Merge_adds_what_is_missing_keeps_the_packages_own_and_lists_the_conflicts()
    {
        await using TestWorkspace ws = await WithTeamConfigAsync();
        PackageSession other = ws.NewPackage("other");
        JsonObject own = Plain("Fake", "http://own", "default", "m-own");
        own["Providers"]!["Own"] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://own2", ["ApiKey"] = "${OWN_KEY}" };
        other.Config.Save(own);

        ConfigApplyResult result = ws.Library.ApplyConfig("team", other, ApplyMode.Merge);

        Assert.Equal("merge", result.Mode);
        Assert.Equal([("profile", "default"), ("provider", "Fake")], result.Conflicts.Select(c => (c.Kind, c.Name)).OrderBy(c => c.Kind, StringComparer.Ordinal));
        JsonObject merged = Raw(other);
        Assert.Equal("http://own", merged["Providers"]!["Fake"]!["BaseUrl"]!.GetValue<string>());
        Assert.Equal("${FAKE_KEY}", KeyOf(merged, "Fake"));
        Assert.Equal("m-own", merged["Profiles"]!["default"]!["Model"]!.GetValue<string>());
        Assert.Equal("${SOME_VARIABLE}", KeyOf(merged, "Env"));
        Assert.Equal("${OWN_KEY}", KeyOf(merged, "Own"));
        Assert.Equal("docs", merged["Mcp"]![0]!["Name"]!.GetValue<string>());
        Assert.Equal("memory", merged["Storage"]!["Context"]!["Type"]!.GetValue<string>());
        Assert.Equal("default", merged["DefaultProfile"]!.GetValue<string>());

        // Merging again adds nothing new: what is there now is the same as the library's, or the package's own.
        ConfigApplyResult again = ws.Library.ApplyConfig("team", other, ApplyMode.Merge);
        Assert.Equal(2, again.Conflicts.Count);
        Assert.Single(Raw(other)["Mcp"]!.AsArray());
    }

    [Fact]
    public async Task Merge_copies_storage_and_default_role_only_when_the_package_has_none()
    {
        await using TestWorkspace ws = await WithTeamConfigAsync();
        JsonObject withStorage = Plain("Own", "http://own", "writer", "m1");
        withStorage["Storage"] = new JsonObject { ["Context"] = new JsonObject { ["Type"] = "file", ["Directory"] = "contexts" } };
        PackageSession keeps = ws.NewPackage("keeps");
        keeps.Config.Save(withStorage);
        ws.Library.ApplyConfig("team", keeps, ApplyMode.Merge);
        JsonObject merged = Raw(keeps);
        Assert.Equal("file", merged["Storage"]!["Context"]!["Type"]!.GetValue<string>());
        Assert.Equal("writer", merged["DefaultProfile"]!.GetValue<string>());

        // An empty package (no roles) takes the library's default role.
        PackageSession empty = ws.NewPackage("empty");
        ws.Library.ApplyConfig("team", empty, ApplyMode.Merge);
        Assert.Equal("default", Raw(empty)["DefaultProfile"]!.GetValue<string>());
        Assert.NotNull(Raw(empty)["Profiles"]!["default"]);
    }

    [Fact]
    public async Task Keys_that_do_not_decrypt_are_copied_and_listed_to_enter_again_and_v2_values_are_resalted_on_save()
    {
        await using TestWorkspace ws = new(keys: TestKeys.NewUnlocked(Password));
        JsonObject source = Environment(Secret);
        source["Providers"]!["Old"] = new JsonObject
        {
            ["ServiceType"] = "scripted", ["BaseUrl"] = "http://old", ["ApiKey"] = ApiKeySecrets.Encrypt(TestProtectors.OtherUser, "other-users-key")
        };
        // Written by hand: the editor would refuse a v1 value it cannot decrypt.
        ws.Environment.Save(Environment(Secret));
        JsonObject raw = Raw(ws.Main);
        raw["Providers"]!["Old"] = source["Providers"]!["Old"]!.DeepClone();
        File.WriteAllText(ws.Store.ConfigPath, raw.ToJsonString());
        ws.Library.SaveConfigFromPackage("mixed", ws.Main, SecretsExportMode.Keep);

        // Another package with its own salt and the same password.
        PackageSession other = ws.NewPackage("other");
        other.Config.Save(Plain("Own", "http://own", "writer", "m1"));
        other.Config.Save(new JsonObject
        {
            ["DefaultProfile"] = "writer",
            ["Providers"] = new JsonObject { ["Own"] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://own", ["ApiKey"] = "own-secret-key" } },
            ["Profiles"] = new JsonObject { ["writer"] = new JsonObject { ["Provider"] = "Own", ["Model"] = "m1" } }
        });
        byte[] ownSalt = SaltOf(ConfigSecrets.GetVerifier(Raw(other))!);

        ConfigApplyResult result = ws.Library.ApplyConfig("mixed", other, ApplyMode.Merge);

        Assert.Equal(["Proveedor 'Old'"], result.Reenter);
        JsonObject merged = Raw(other);
        Assert.Equal(KeyOf(source, "Old"), KeyOf(merged, "Old"));
        byte[] copiedSalt = SaltOf(KeyOf(merged, "Fake"));
        Assert.NotEqual(ownSalt, copiedSalt);

        ws.Packages.Save(other);

        JsonObject saved = Raw(other);
        Assert.Equal(ownSalt, SaltOf(KeyOf(saved, "Fake")));
        Assert.Equal(KeyOf(source, "Old"), KeyOf(saved, "Old"));
        saved["Providers"]!.AsObject().Remove("Old");
        File.WriteAllText(other.Workspace.ConfigPath, saved.ToJsonString());
        Assert.Equal(Secret, other.Config.ReadForEngine()!["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal("own-secret-key", other.Config.ReadForEngine(includeMcpSecrets: false)!["Providers"]!["Own"]!["ApiKey"]!.GetValue<string>());
    }

    private static byte[] SaltOf(string v2)
    {
        Assert.True(ApiKeySecrets.TryParseV2(v2, out byte[] salt, out _, out _));
        return salt;
    }

    [Fact]
    public async Task Applying_while_locked_warns_that_the_encrypted_keys_could_not_be_checked()
    {
        await using TestWorkspace ws = await WithTeamConfigAsync();
        PackageSession other = ws.NewPackage("other");
        ws.Keys.Lock();

        ConfigApplyResult result = ws.Library.ApplyConfig("team", other, ApplyMode.Replace);

        Assert.Empty(result.Reenter);
        Assert.Contains(result.Warnings, w => w.Contains("no se han podido comprobar"));

        // With another password the v2 values are listed to enter again.
        ws.Keys.Unlock("another password");
        ConfigApplyResult wrong = ws.Library.ApplyConfig("team", other, ApplyMode.Replace);
        Assert.Contains("Proveedor 'Fake'", wrong.Reenter);
        Assert.Contains(wrong.Reenter, r => r.StartsWith("Servidor MCP 'docs'", StringComparison.Ordinal));
        Assert.DoesNotContain(Secret, string.Join(" ", wrong.Reenter.Concat(wrong.Warnings)));
    }

    [Fact]
    public async Task Apply_to_a_read_only_package_or_a_missing_item_fails_cleanly()
    {
        await using TestWorkspace ws = await WithTeamConfigAsync();
        Assert.Throws<LibraryItemNotFoundException>(() => ws.Library.ApplyConfig("nope", ws.Main, ApplyMode.Replace));

        using PackageStore second = ws.NewStore();
        PackageSession readOnly = second.Open(ws.Id).Session!;
        Assert.True(readOnly.ReadOnly);
        Assert.Throws<PackageReadOnlyException>(() => ws.Library.ApplyConfig("team", readOnly, ApplyMode.Replace));
    }

    // ── RF-13: a package from a configuration ────────────────────────────────

    [Fact]
    public async Task A_package_created_from_a_configuration_has_a_copy_of_it_and_opens_with_the_same_password()
    {
        await using TestWorkspace ws = await WithTeamConfigAsync();

        PackageSummary created = ws.Library.CreatePackage("from-team", "team", "Made from the team configuration");

        Assert.Equal("from-team", created.Name);
        Assert.True(created.HasSecrets);
        PackageSession session = ws.Packages.Open(created.Id!).Session!;
        JsonObject copied = Raw(session);
        JsonObject library = (JsonObject)JsonNode.Parse(PackageArchive.Read(LibraryFile(ws, "configs", "team"), ws.Reader).TryGetText(PackageFormat.ConfigEntry)!)!;
        Assert.Equal(KeyOf(library, "Fake"), KeyOf(copied, "Fake"));
        Assert.Equal(ConfigSecrets.GetVerifier(library), ConfigSecrets.GetVerifier(copied));
        Assert.Equal(Secret, session.Config.ReadForEngine()!["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
        Assert.NotEqual(created.Id, ws.Id);
        Assert.Contains("steps: []", session.Workspace.ReadWorkflow());
        Assert.Throws<LibraryItemNotFoundException>(() => ws.Library.CreatePackage("another", "missing"));
        Assert.Throws<PackageNameConflictException>(() => ws.Library.CreatePackage("from-team", "team"));
    }

    // ── RF-14: edit, import, export, rename, delete ──────────────────────────

    [Fact]
    public async Task A_library_configuration_is_edited_with_the_same_masked_rules_as_a_package_configuration()
    {
        await using TestWorkspace ws = await WithTeamConfigAsync();
        string before = KeyOf((JsonObject)JsonNode.Parse(PackageArchive.Read(LibraryFile(ws, "configs", "team"), ws.Reader).TryGetText(PackageFormat.ConfigEntry)!)!, "Fake");

        JsonObject read = ws.Library.ReadConfig("team");
        Assert.Equal(ConfigStore.Mask, KeyOf(read, "Fake"));
        Assert.Equal(ConfigStore.Mask, read["Mcp"]![0]!["Headers"]!["Authorization"]!.GetValue<string>());
        Assert.DoesNotContain(Secret, read.ToJsonString());

        read["Profiles"]!["default"]!["Model"] = "edited-model";
        read["Providers"]!["Env"]!["ApiKey"] = "a-new-literal";
        ConfigSaveResult saved = ws.Library.SaveConfig("team", read);

        Assert.Empty(saved.Warnings);
        JsonObject stored = (JsonObject)JsonNode.Parse(PackageArchive.Read(LibraryFile(ws, "configs", "team"), ws.Reader).TryGetText(PackageFormat.ConfigEntry)!)!;
        Assert.Equal(before, KeyOf(stored, "Fake"));
        Assert.Equal("edited-model", stored["Profiles"]!["default"]!["Model"]!.GetValue<string>());
        Assert.StartsWith(ApiKeySecrets.PrefixV2, KeyOf(stored, "Env"));
        Assert.DoesNotContain("a-new-literal", File.ReadAllText(LibraryFile(ws, "configs", "team")));

        // An invalid edit writes nothing.
        JsonObject broken = ws.Library.ReadConfig("team");
        broken["Profiles"]!["default"]!["Provider"] = "Nowhere";
        Assert.Throws<EnvironmentValidationException>(() => ws.Library.SaveConfig("team", broken));
        Assert.Throws<LibraryItemNotFoundException>(() => ws.Library.ReadConfig("nope"));
    }

    [Fact]
    public async Task Import_export_rename_and_delete_work_by_copy_and_do_not_touch_packages()
    {
        await using TestWorkspace ws = await WithTeamConfigAsync();
        PackageSession other = ws.NewPackage("other");
        ws.Library.ApplyConfig("team", other, ApplyMode.Replace);
        ws.Packages.Save(other);
        string appliedBefore = File.ReadAllText(other.Workspace.ConfigPath);

        // Export, then import into another workspace.
        ExportedPackage export = ws.Library.Export(LibraryKind.Config, "team");
        Assert.Equal("team.zip", export.FileName);
        await using (TestWorkspace elsewhere = new())
        {
            LibraryItemSummary imported = elsewhere.Library.Import(LibraryKind.Config, new MemoryStream(export.Content));
            Assert.Equal("team", imported.Name);
            Assert.Equal(ws.Library.Get(LibraryKind.Config, "team").Id, imported.Id);
            Assert.Throws<LibraryNameConflictException>(() => elsewhere.Library.Import(LibraryKind.Config, new MemoryStream(export.Content)));
            LibraryItemSummary again = elsewhere.Library.Import(LibraryKind.Config, new MemoryStream(export.Content), "team-copy");
            Assert.NotEqual(imported.Id, again.Id);
            Assert.Equal(["team", "team-copy"], elsewhere.Library.List(LibraryKind.Config).Select(i => i.Name).Order(StringComparer.Ordinal));
        }

        // A workflow package is not a configuration, and nothing is written.
        byte[] workflowZip = ws.Packages.Export(ws.Id).Content;
        InvalidPackageException wrong = Assert.Throws<InvalidPackageException>(() => ws.Library.Import(LibraryKind.Config, new MemoryStream(workflowZip), "bad"));
        Assert.Equal("wrong-kind", wrong.Code);
        Assert.False(File.Exists(LibraryFile(ws, "configs", "bad")));
        Assert.Throws<InvalidPackageException>(() => ws.Library.Import(LibraryKind.Config, new MemoryStream([1, 2, 3]), "garbage"));
        Assert.False(File.Exists(LibraryFile(ws, "configs", "garbage")));
        Assert.Throws<InvalidPackageException>(() => ws.Library.Import(LibraryKind.Template, new MemoryStream(export.Content), "as-template"));

        // Rename: file and manifest; same id.
        string id = ws.Library.Get(LibraryKind.Config, "team").Id!;
        LibraryItemSummary renamed = ws.Library.Rename(LibraryKind.Config, "team", "crew");
        Assert.Equal("crew", renamed.Name);
        Assert.Equal(id, renamed.Id);
        Assert.Equal("crew", PackageArchive.Read(LibraryFile(ws, "configs", "crew"), ws.Reader).Manifest.Name);
        Assert.False(File.Exists(LibraryFile(ws, "configs", "team")));
        Assert.Throws<LibraryItemNotFoundException>(() => ws.Library.Rename(LibraryKind.Config, "team", "x"));
        ws.Library.SaveConfigFromPackage("taken", ws.Main, SecretsExportMode.Strip);
        Assert.Throws<LibraryNameConflictException>(() => ws.Library.Rename(LibraryKind.Config, "crew", "taken"));

        // Delete: no package is affected.
        Assert.True(ws.Library.Delete(LibraryKind.Config, "crew"));
        Assert.False(ws.Library.Delete(LibraryKind.Config, "crew"));
        Assert.Equal(appliedBefore, File.ReadAllText(other.Workspace.ConfigPath));
        Assert.Equal(Secret, other.Config.ReadForEngine()!["Providers"]!["Fake"]!["ApiKey"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_zip_that_is_not_a_valid_item_is_listed_with_a_problem()
    {
        await using TestWorkspace ws = await WithTeamConfigAsync();
        File.WriteAllBytes(LibraryFile(ws, "configs", "garbage"), [1, 2, 3, 4]);
        File.Copy(LibraryFile(ws, "configs", "team"), LibraryFile(ws, "templates", "not-a-template"));

        IReadOnlyList<LibraryItemSummary> configs = ws.Library.List(LibraryKind.Config);
        LibraryItemSummary garbage = Assert.Single(configs, c => c.Name == "garbage");
        Assert.Null(garbage.Id);
        Assert.StartsWith("invalid:", Assert.Single(garbage.Problems));
        Assert.Empty(Assert.Single(configs, c => c.Name == "team").Problems);
        Assert.Contains("kind 'config'", Assert.Single(ws.Library.List(LibraryKind.Template).Single().Problems));
    }

    [Fact]
    public async Task The_library_verifiers_count_for_the_unlock_check()
    {
        await using TestWorkspace ws = await WithTeamConfigAsync();
        Assert.Single(ws.Library.KnownVerifiers());
        Assert.True(ws.Library.HasEncryptedSecrets());

        // No package has a verifier (the package of the test only has a library copy), the library's counts.
        ws.Keys.Lock();
        Assert.False(ws.Secrets.Status().FirstTime);
        Assert.Throws<WrongMasterKeyException>(() => ws.Secrets.Unlock("wrong"));
        ws.Secrets.Unlock(Password);
        Assert.True(ws.Keys.IsUnlocked);
    }
}
