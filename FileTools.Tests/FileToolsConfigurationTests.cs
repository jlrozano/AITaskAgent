namespace AITaskAgent.FileTools.Tests;

/// <summary>
/// FileToolsConfiguration is the single source of truth every tool checks before touching disk
/// (see BaseFileTool.ValidatePath). It exposes no reset method, so each test restores the
/// RootDirectory/AllowedDirectories it captured on construction - xunit builds a fresh instance
/// of this class per test, which doubles as setup/teardown here.
/// </summary>
[Collection(FileToolsConfigurationCollection.Name)]
public class FileToolsConfigurationTests : IDisposable
{
    private readonly string _originalRoot = FileToolsConfiguration.RootDirectory;

    public void Dispose()
    {
        FileToolsConfiguration.RootDirectory = _originalRoot;
        FileToolsConfiguration.ClearAdditionalAllowedDirectories();
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fta-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void RootDirectory_is_always_in_AllowedDirectories()
    {
        var root = NewTempDir();
        FileToolsConfiguration.RootDirectory = root;

        Assert.Contains(Path.GetFullPath(root), FileToolsConfiguration.AllowedDirectories);
    }

    [Fact]
    public void IsAllowed_accepts_a_path_inside_the_root()
    {
        var root = NewTempDir();
        FileToolsConfiguration.RootDirectory = root;

        var inside = Path.Combine(root, "subdir", "file.txt");

        Assert.True(FileToolsConfiguration.IsAllowed(inside));
    }

    [Fact]
    public void IsAllowed_rejects_a_sibling_of_the_root_whatever_the_current_directory()
    {
        // Regression (Linux/macOS; reproduced in a Linux container): the resolver trimmed the
        // root "/" to an empty string, so the first segment was probed relative to the current
        // directory and, with nothing of that name there, the walk stopped at the bare segment.
        // Root and target then both resolved to "tmp", and every path sharing the root's first
        // segment passed the check. On Windows the test guards the same contract.
        var baseDir = NewTempDir();
        var root = Directory.CreateDirectory(Path.Combine(baseDir, "workspace")).FullName;
        var emptyCwd = Directory.CreateDirectory(Path.Combine(baseDir, "cwd")).FullName;
        var secret = Path.Combine(baseDir, "appsettings.json");
        File.WriteAllText(secret, "{}");

        var originalCwd = Directory.GetCurrentDirectory();
        try
        {
            Directory.SetCurrentDirectory(emptyCwd);
            FileToolsConfiguration.RootDirectory = root;

            Assert.False(FileToolsConfiguration.IsAllowed(secret));
            Assert.False(FileToolsConfiguration.IsAllowed(Path.Combine(root, "..", "appsettings.json")));
            Assert.True(FileToolsConfiguration.IsAllowed(Path.Combine(root, "inside.txt")));
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            try { Directory.Delete(baseDir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void IsAllowed_rejects_a_sibling_of_a_root_that_does_not_exist_yet()
    {
        // Regression: the walk stopped at the first missing segment and dropped every segment after
        // it, so a root under a folder not created yet ("missing/workspace") resolved to that
        // folder ("missing") and anything else a tool would create there was "inside" the sandbox.
        var baseDir = NewTempDir();
        var root = Path.Combine(baseDir, "missing", "workspace");
        var outside = Path.Combine(baseDir, "missing", "other.txt");

        try
        {
            FileToolsConfiguration.RootDirectory = root;

            Assert.False(FileToolsConfiguration.IsAllowed(outside));
            Assert.True(FileToolsConfiguration.IsAllowed(Path.Combine(root, "new.txt")));
        }
        finally
        {
            try { Directory.Delete(baseDir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void IsAllowed_compares_case_as_the_platform_filesystem_does()
    {
        // On Linux "Workspace" and "workspace" are two different directories: a case-insensitive
        // comparison would let a tool into the second when only the first is allowed.
        var baseDir = NewTempDir();
        var root = Directory.CreateDirectory(Path.Combine(baseDir, "workspace")).FullName;
        var other = Path.Combine(baseDir, "WORKSPACE", "file.txt");

        try
        {
            FileToolsConfiguration.RootDirectory = root;

            Assert.Equal(!OperatingSystem.IsLinux(), FileToolsConfiguration.IsAllowed(other));
        }
        finally
        {
            try { Directory.Delete(baseDir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void IsAllowed_rejects_a_sibling_directory_whose_name_prefixes_the_root()
    {
        // "root2" starting with "root" must not satisfy a check against "root": the separator
        // padding in IsWithin is exactly what prevents that string-prefix false positive.
        var root = NewTempDir();
        FileToolsConfiguration.RootDirectory = root;

        var sibling = root + "2" + Path.DirectorySeparatorChar + "file.txt";

        Assert.False(FileToolsConfiguration.IsAllowed(sibling));
    }

    [Fact]
    public void IsAllowed_rejects_a_directory_never_added()
    {
        FileToolsConfiguration.RootDirectory = NewTempDir();
        var untouched = NewTempDir();

        Assert.False(FileToolsConfiguration.IsAllowed(Path.Combine(untouched, "secret.txt")));
    }

    [Fact]
    public void AddAllowedDirectory_grants_access_without_changing_the_root()
    {
        var root = NewTempDir();
        var extra = NewTempDir();
        FileToolsConfiguration.RootDirectory = root;

        var added = FileToolsConfiguration.AddAllowedDirectory(extra);

        Assert.True(added);
        Assert.True(FileToolsConfiguration.IsAllowed(Path.Combine(extra, "file.txt")));
        Assert.Equal(Path.GetFullPath(root), Path.GetFullPath(FileToolsConfiguration.RootDirectory));
    }

    [Fact]
    public void AddAllowedDirectory_reports_a_duplicate_instead_of_adding_it_twice()
    {
        var extra = NewTempDir();
        FileToolsConfiguration.RootDirectory = NewTempDir();

        Assert.True(FileToolsConfiguration.AddAllowedDirectory(extra));
        Assert.False(FileToolsConfiguration.AddAllowedDirectory(extra));
        Assert.Single(FileToolsConfiguration.AllowedDirectories, d =>
            string.Equals(d, Path.GetFullPath(extra), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SetRootDirectory_keeps_the_previous_root_reachable()
    {
        var firstRoot = NewTempDir();
        var secondRoot = NewTempDir();
        FileToolsConfiguration.RootDirectory = firstRoot;

        var kept = FileToolsConfiguration.SetRootDirectory(secondRoot);

        Assert.Equal(Path.GetFullPath(firstRoot), kept);
        Assert.True(FileToolsConfiguration.IsAllowed(Path.Combine(firstRoot, "old.txt")));
        Assert.True(FileToolsConfiguration.IsAllowed(Path.Combine(secondRoot, "new.txt")));
        Assert.Equal(Path.GetFullPath(secondRoot), Path.GetFullPath(FileToolsConfiguration.RootDirectory));
    }

    [Fact]
    public void SetRootDirectory_does_not_duplicate_a_root_that_was_already_added_manually()
    {
        var firstRoot = NewTempDir();
        var secondRoot = NewTempDir();
        FileToolsConfiguration.RootDirectory = firstRoot;
        FileToolsConfiguration.AddAllowedDirectory(secondRoot);

        FileToolsConfiguration.SetRootDirectory(secondRoot);

        Assert.Single(FileToolsConfiguration.AllowedDirectories, d =>
            string.Equals(d, Path.GetFullPath(secondRoot), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ClearAdditionalAllowedDirectories_leaves_only_the_root()
    {
        var root = NewTempDir();
        FileToolsConfiguration.RootDirectory = root;
        FileToolsConfiguration.AddAllowedDirectory(NewTempDir());
        FileToolsConfiguration.AddAllowedDirectory(NewTempDir());

        FileToolsConfiguration.ClearAdditionalAllowedDirectories();

        Assert.Equal([Path.GetFullPath(root)], FileToolsConfiguration.AllowedDirectories);
    }
}
