using Microsoft.Extensions.DependencyInjection;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// Workspace resolution, user settings, path validation and the replaceable <see cref="WorkspaceHost"/> (architecture §13.5).
/// Everything lives in a temporary folder: the real <c>%LOCALAPPDATA%</c> and <c>%USERPROFILE%</c> are never read or written.
/// </summary>
public sealed class WorkspaceLocationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfd-core-tests", Guid.NewGuid().ToString("N"));

    public WorkspaceLocationTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Under the temp directory.
        }
    }

    private string Folder(string name, bool create = true)
    {
        var path = Path.Combine(_root, name);
        if (create)
        {
            Directory.CreateDirectory(path);
        }

        return path;
    }

    // ── Default locations ────────────────────────────────────────────────────

    [Fact]
    public void The_default_locations_are_outside_any_repository_folder()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(Path.Combine(profile, "WorkflowDesigner", "workspaces", "default"), WorkspaceLocations.DefaultWorkspace());
        Assert.EndsWith(Path.Combine("WorkflowDesigner", "settings.json"), UserSettingsStore.DefaultPath());
    }

    // ── Resolution order ─────────────────────────────────────────────────────

    [Fact]
    public void Explicit_beats_last_and_last_beats_default()
    {
        var explicitPath = Folder("explicit", create: false);
        var last = Folder("last");
        var fallback = Folder("fallback", create: false);
        var settings = new UserSettings { LastWorkspace = last };

        Assert.Equal(new WorkspaceResolution(explicitPath, WorkspaceSource.Explicit), WorkspaceLocations.Resolve(explicitPath, settings, fallback));
        Assert.Equal(new WorkspaceResolution(last, WorkspaceSource.LastOpened), WorkspaceLocations.Resolve(null, settings, fallback));
        Assert.Equal(new WorkspaceResolution(last, WorkspaceSource.LastOpened), WorkspaceLocations.Resolve("  ", settings, fallback));
        Assert.Equal(new WorkspaceResolution(fallback, WorkspaceSource.Default), WorkspaceLocations.Resolve(null, new UserSettings(), fallback));
    }

    [Fact]
    public void A_last_workspace_that_no_longer_exists_falls_back_to_the_default()
    {
        var gone = Folder("gone", create: false);
        var fallback = Folder("fallback", create: false);

        var resolution = WorkspaceLocations.Resolve(null, new UserSettings { LastWorkspace = gone }, fallback);

        Assert.Equal(new WorkspaceResolution(fallback, WorkspaceSource.Default), resolution);
    }

    // ── User settings ────────────────────────────────────────────────────────

    [Fact]
    public void Settings_remember_the_last_workspace_and_keep_ten_recent_ones_without_duplicates()
    {
        var store = new UserSettingsStore(Path.Combine(_root, "user", "settings.json"));
        Assert.Null(store.Load().LastWorkspace);
        Assert.Empty(store.Load().Recent);

        var all = Enumerable.Range(1, 12).Select(i => Folder($"ws{i}")).ToList();
        foreach (var path in all)
        {
            Assert.True(store.RecordOpened(path));
        }

        Assert.True(store.RecordOpened(all[5] + Path.DirectorySeparatorChar));

        var settings = new UserSettingsStore(store.Path).Load();
        Assert.Equal(all[5], settings.LastWorkspace);
        Assert.Equal(UserSettingsStore.MaxRecent, settings.Recent.Count);
        Assert.Equal(all[5], settings.Recent[0]);
        Assert.Equal(all[11], settings.Recent[1]);
        Assert.Equal(settings.Recent.Count, settings.Recent.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.DoesNotContain(all[0], settings.Recent);
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(store.Path)!, "*.tmp"));
    }

    [Fact]
    public void A_corrupt_settings_file_reads_as_empty_and_is_replaced_on_the_next_write()
    {
        var file = Path.Combine(_root, "settings.json");
        File.WriteAllText(file, "{ not json");
        var store = new UserSettingsStore(file);

        Assert.Null(store.Load().LastWorkspace);
        Assert.True(store.RecordOpened(Folder("ok")));
        Assert.Equal(Folder("ok"), store.Load().LastWorkspace);
    }

    [Fact]
    public void Relative_paths_in_the_settings_file_are_ignored()
    {
        var file = Path.Combine(_root, "settings.json");
        File.WriteAllText(file, """{ "lastWorkspace": "relative/dir", "recent": ["relative/dir", ""] }""");

        var settings = new UserSettingsStore(file).Load();

        Assert.Null(settings.LastWorkspace);
        Assert.Empty(settings.Recent);
    }

    // ── Validation ───────────────────────────────────────────────────────────

    [Fact]
    public void Opening_needs_an_existing_workspace_and_creating_needs_a_new_or_empty_folder()
    {
        var current = Folder("current");
        var workspace = Folder("other");
        Directory.CreateDirectory(Path.Combine(workspace, "workflows"));
        var plain = Folder("plain");
        var empty = Folder("empty");
        var full = Folder("full");
        File.WriteAllText(Path.Combine(full, "x.txt"), "x");

        Assert.Equal(workspace, WorkspaceLocations.ValidateOpen(workspace + Path.DirectorySeparatorChar, current, create: false));
        Assert.Equal("not_a_workspace", Code(plain, current, create: false));
        Assert.Equal("not_a_workspace", Code(empty, current, create: false));
        Assert.Equal("invalid_path", Code(Folder("missing", create: false), current, create: false));
        Assert.Equal(empty, WorkspaceLocations.ValidateOpen(empty, current, create: true));
        var fresh = Folder("fresh", create: false);
        Assert.Equal(fresh, WorkspaceLocations.ValidateOpen(fresh, current, create: true));
        Assert.False(Directory.Exists(fresh));
        Assert.Equal("not_empty", Code(full, current, create: true));
        Assert.Equal("invalid_path", Code(Path.Combine(_root, "nope", "child"), current, create: true));
    }

    [Fact]
    public void Paths_must_be_absolute_and_not_a_root_a_file_or_a_system_folder()
    {
        var current = Folder("current");
        var file = Path.Combine(_root, "file.txt");
        File.WriteAllText(file, "x");

        Assert.Equal("invalid_path", Code(null, current, create: false));
        Assert.Equal("invalid_path", Code("", current, create: false));
        Assert.Equal("invalid_path", Code("relative", current, create: false));
        Assert.Equal("invalid_path", Code(Path.GetPathRoot(_root), current, create: false));
        Assert.Equal("invalid_path", Code(file, current, create: false));
        Assert.Equal("invalid_path", Code(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), current, create: false));
        Assert.Equal("invalid_path", Code("bad\0path", current, create: false));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("invalid_path", Code(@"\\?\C:\temp", current, create: false));
            Assert.Equal("invalid_path", Code(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32"), current, create: false));
        }
    }

    [Fact]
    public void A_workspace_cannot_sit_inside_or_around_the_open_one_but_the_same_one_is_fine()
    {
        var current = Folder("current");
        Directory.CreateDirectory(Path.Combine(current, "workflows"));

        Assert.Equal("nested_workspace", Code(Path.Combine(current, "sub"), current, create: true));
        Assert.Equal("nested_workspace", Code(Path.Combine(current, "data"), current, create: false));
        Assert.Equal("nested_workspace", Code(_root, current, create: false));
        Assert.Equal(current, WorkspaceLocations.ValidateOpen(current, current, create: false));
        // A folder with the same prefix is not inside it.
        var sibling = Folder("current-2");
        Directory.CreateDirectory(Path.Combine(sibling, "library"));
        Assert.Equal(sibling, WorkspaceLocations.ValidateOpen(sibling, current, create: false));
    }

    private static string Code(string? path, string? current, bool create)
    {
        var ex = Assert.Throws<WorkspaceOpenException>(() => WorkspaceLocations.ValidateOpen(path, current, create));
        return ex.Code;
    }

    // ── Git detection ────────────────────────────────────────────────────────

    [Fact]
    public void A_git_folder_or_file_above_the_workspace_is_found()
    {
        var repository = Folder("repo");
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        var inside = Folder(Path.Combine("repo", "a", "b"));
        var worktree = Folder("worktree");
        File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: elsewhere");
        var plain = Folder("plain");

        Assert.Equal(repository, WorkspaceLocations.FindGitRepository(inside));
        Assert.Equal(repository, WorkspaceLocations.FindGitRepository(repository));
        Assert.Equal(worktree, WorkspaceLocations.FindGitRepository(Folder(Path.Combine("worktree", "ws"))));
        // The temporary folder of the tests lives outside any repository.
        Assert.Null(WorkspaceLocations.FindGitRepository(plain));
    }

    // ── The replaceable host ─────────────────────────────────────────────────

    [Fact]
    public async Task The_host_swaps_the_workspace_services_and_keeps_the_unlocked_password()
    {
        var keys = new MasterKeyProvider();
        var options = new WorkflowDesignerOptions { Workspace = Folder("first"), RequireMasterKeyForNewSecrets = true, MaxRetainedRuns = 7 };
        await using var host = new WorkspaceHost(options, SecretProtectors.ForCurrentUser(), keys);
        Assert.False(host.IsOpen);

        await host.OpenAsync(Folder("first"));
        var firstStore = host.Get<PackageStore>();
        var firstRuns = host.Get<RunManager>();
        keys.Unlock("a master password");

        await host.OpenAsync(Folder("second"), dataDirectory: Folder("second-data"));

        var secondStore = host.Get<PackageStore>();
        Assert.NotSame(firstStore, secondStore);
        Assert.NotSame(firstRuns, host.Get<RunManager>());
        Assert.Equal(Folder("second"), secondStore.WorkspaceDirectory);
        Assert.Equal(Folder("second-data"), secondStore.DataDirectory);
        Assert.Equal(Folder("second"), host.Workspace);
        Assert.Equal(7, host.Options.MaxRetainedRuns);
        Assert.Same(keys, host.Keys);
        Assert.True(host.Get<MasterKeyProvider>().IsUnlocked);
        Assert.Same(host.Options, host.Get<WorkflowDesignerOptions>());
        Assert.False(host.Get<RunManager>().HasActiveRuns());
    }

    [Fact]
    public async Task The_host_carries_over_the_changes_made_to_the_options_in_use_and_the_data_folder_defaults_to_the_new_workspace()
    {
        var engineConfigured = 0;
        await using var host = new WorkspaceHost(
            new WorkflowDesignerOptions { Workspace = Folder("first"), DataDirectory = Folder("first-data") },
            SecretProtectors.ForCurrentUser(), new MasterKeyProvider());
        await host.OpenAsync(Folder("first"), Folder("first-data"));
        host.Options.ConfigureEngineServices = _ => engineConfigured++;

        await host.OpenAsync(Folder("second"));

        Assert.NotNull(host.Options.ConfigureEngineServices);
        Assert.Equal(Path.Combine(Folder("second"), "data"), host.Options.ResolveDataDirectory());
    }

    [Fact]
    public async Task A_failed_open_leaves_the_current_workspace_in_place()
    {
        await using var host = new WorkspaceHost(new WorkflowDesignerOptions(), SecretProtectors.ForCurrentUser(), new MasterKeyProvider());
        await host.OpenAsync(Folder("first"));
        var store = host.Get<PackageStore>();
        var file = Path.Combine(_root, "a-file");
        File.WriteAllText(file, "x");

        await Assert.ThrowsAnyAsync<Exception>(() => host.OpenAsync(Path.Combine(file, "inside")));

        Assert.Same(store, host.Get<PackageStore>());
        Assert.Equal(Folder("first"), host.Workspace);
    }

    [Fact]
    public async Task Disposing_the_previous_container_releases_the_locks_of_its_open_packages()
    {
        var first = Folder("first");
        await using var host = new WorkspaceHost(new WorkflowDesignerOptions { Workspace = first }, SecretProtectors.ForCurrentUser(), new MasterKeyProvider());
        await host.OpenAsync(first);
        var store = host.Get<PackageStore>();
        var created = store.Create("held");
        Assert.False(store.Open(created.Id!).Session!.ReadOnly);

        await host.OpenAsync(Folder("second"));

        // A fresh store over the first workspace gets the lock: the old one let it go.
        await using var again = new WorkspaceHost(new WorkflowDesignerOptions(), SecretProtectors.ForCurrentUser(), new MasterKeyProvider());
        await again.OpenAsync(first);
        var reopened = again.Get<PackageStore>().Open(created.Id!, RecoveryChoice.Discard);
        Assert.False(reopened.Session!.ReadOnly);
    }
}
