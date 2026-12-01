namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>
/// <c>WritableDirs</c>: Claude Code writes text files with its own <c>Write</c> and <c>Edit</c> only inside the folders named, through one <c>Edit(//path/**)</c>
/// rule per folder, <c>--restricted</c> and <c>dontAsk</c> (see docs/claude-code/ESCRITURA.md). The real behaviour is in <see cref="LiveWriteTests"/>.
/// </summary>
public sealed class WritableDirsTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    private string MakeDir(string name)
    {
        var dir = Path.Combine(_h.Dir, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private ClaudeCodeCommand BuildCommand(object extra)
    {
        var request = _h.Request("x", extra);
        var settings = ClaudeCodeSettings.From(request);
        return ClaudeCodeCommand.Build(settings, ClaudeCodePrompt.Build(request, settings), null, _h.HostEnvironment);
    }

    private static string ExpectedRule(string dir)
    {
        var forward = Path.GetFullPath(dir).Replace('\\', '/').TrimEnd('/');
        return forward.Length > 1 && forward[1] == ':' ? $"Edit(//{char.ToLowerInvariant(forward[0])}{forward[2..]}/**)" : $"Edit(/{forward}/**)";
    }

    [Fact]
    public void Without_writable_dirs_nothing_changes_and_the_writing_tools_stay_denied()
    {
        using var command = BuildCommand(new { });

        var args = command.Arguments;
        Assert.Contains("--restricted", args);
        Assert.Equal("Read,Grep,Glob", Harness.After(args, "--tools"));
        Assert.Equal("Read,Grep,Glob", Harness.After(args, "--allowedTools"));
        Assert.Contains("Write", Harness.After(args, "--disallowedTools")!.Split(','));
        Assert.Contains("Edit", Harness.After(args, "--disallowedTools")!.Split(','));
    }

    [Fact]
    public void A_writable_folder_becomes_one_narrow_Edit_rule_an_add_dir_and_restricted_isolation()
    {
        var dir = MakeDir("out");
        using var command = BuildCommand(new { WritableDirs = new[] { dir } });

        var args = command.Arguments;
        Assert.Contains("--restricted", args);
        Assert.DoesNotContain("--safe-mode", args);
        Assert.Equal("dontAsk", Harness.After(args, "--permission-mode"));
        var tools = Harness.After(args, "--tools")!.Split(',');
        Assert.Equal(new[] { "Read", "Grep", "Glob", "Write", "Edit" }, tools);

        var allowed = Harness.After(args, "--allowedTools")!.Split(',');
        Assert.Contains(ExpectedRule(dir), allowed);
        // Neither writing tool is allowed whole: the folder rule is the only permission they get.
        Assert.DoesNotContain("Write", allowed);
        Assert.DoesNotContain("Edit", allowed);
        Assert.DoesNotContain(allowed, rule => rule.StartsWith("Write(", StringComparison.Ordinal));

        var denied = Harness.After(args, "--disallowedTools")!.Split(',');
        Assert.DoesNotContain("Write", denied);
        Assert.DoesNotContain("Edit", denied);
        Assert.Contains("NotebookEdit", denied);
        Assert.Contains("WebFetch", denied);

        Assert.Equal(new[] { Path.GetFullPath(dir).Replace('\\', '/') }, Harness.AfterAll(args, "--add-dir"));
    }

    [Fact]
    public void A_path_with_dots_and_backslashes_is_resolved_before_it_goes_into_the_rule()
    {
        var dir = MakeDir("out");
        MakeDir("other");
        var messy = dir + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + "out";
        using var command = BuildCommand(new { WritableDirs = new[] { messy } });

        var allowed = Harness.After(command.Arguments, "--allowedTools")!.Split(',');
        Assert.Contains(ExpectedRule(dir), allowed);
        Assert.DoesNotContain(allowed, rule => rule.Contains(".."));
    }

    [Fact]
    public void A_folder_that_is_a_link_is_replaced_by_its_target()
    {
        var target = MakeDir("real");
        var link = Path.Combine(_h.Dir, "link");
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return; // creating a symbolic link needs a privilege this account does not have
        }

        using var command = BuildCommand(new { WritableDirs = new[] { link } });

        Assert.Contains(ExpectedRule(target), Harness.After(command.Arguments, "--allowedTools")!.Split(','));
    }

    [Fact]
    public void A_writing_rule_with_a_path_in_AllowedTools_is_a_configuration_error_with_writable_dirs()
    {
        var dir = MakeDir("out");

        var ex = Assert.Throws<ArgumentException>(() => ClaudeCodeSettings.From(_h.Request("x", new { WritableDirs = new[] { dir }, AllowedTools = new[] { "Edit(//x/never/**)" }, AddDirs = new[] { _h.Dir } })));

        Assert.Contains("Edit(//x/never/**)", ex.Message);
        Assert.Contains("only in WritableDirs", ex.Message);
    }

    [Fact]
    public void Without_writable_dirs_a_writing_rule_in_AllowedTools_is_not_touched()
    {
        using var command = BuildCommand(new { AllowedTools = new[] { "Edit(//x/never/**)" } });

        Assert.Contains("Edit(//x/never/**)", Harness.After(command.Arguments, "--allowedTools")!.Split(','));
    }

    [Fact]
    public void An_add_dir_that_holds_a_writable_folder_is_valid_and_the_attachments_folder_is_added()
    {
        var dir = MakeDir("out");
        using var command = BuildCommand(new { WritableDirs = new[] { dir }, AddDirs = new[] { _h.Dir } });

        Assert.Equal(2, Harness.AfterAll(command.Arguments, "--add-dir").Count);
    }

    [Fact]
    public void A_writable_folder_that_holds_or_equals_an_add_dir_is_a_configuration_error()
    {
        var parent = MakeDir("parent");
        var child = Path.Combine(parent, "ro");
        Directory.CreateDirectory(child);

        foreach (var add in new[] { child, parent })
        {
            var ex = Assert.Throws<ArgumentException>(() => ClaudeCodeSettings.From(_h.Request("x", new { WritableDirs = new[] { parent }, AddDirs = new[] { add } })));
            Assert.Contains("contains or equals", ex.Message);
            Assert.Contains("AddDirs", ex.Message);
        }
    }

    [Fact]
    public void A_writable_folder_that_holds_the_working_directory_or_the_default_one_is_a_configuration_error()
    {
        var parent = MakeDir("parent");
        var work = Path.Combine(parent, "work");
        Directory.CreateDirectory(work);

        var ex = Assert.Throws<ArgumentException>(() => ClaudeCodeSettings.From(_h.Request("x", new { WritableDirs = new[] { parent }, WorkingDirectory = work })));
        Assert.Contains("WorkingDirectory", ex.Message);

        // The default working directory and the attachments folder live under the temp folder of the provider (Dir/tmp in these tests).
        var ex2 = Assert.Throws<ArgumentException>(() => ClaudeCodeSettings.From(_h.Request("x", new { WritableDirs = new[] { _h.Dir } })));
        Assert.Contains("contains or equals", ex2.Message);
    }

    [Fact]
    public void A_sibling_with_the_same_prefix_is_not_taken_for_a_contained_folder()
    {
        var a = MakeDir("a");
        var ab = MakeDir("ab");

        using var command = BuildCommand(new { WritableDirs = new[] { a }, AddDirs = new[] { ab } });

        Assert.Contains(ExpectedRule(a), Harness.After(command.Arguments, "--allowedTools")!.Split(','));
    }

    [Theory]
    [InlineData("relative/out", "not an absolute")]
    [InlineData("missing", "not an existing directory")]
    public void An_invalid_folder_is_a_configuration_error(string kind, string message)
    {
        var path = kind == "missing" ? Path.Combine(_h.Dir, "nope") : kind;

        var ex = Assert.Throws<ArgumentException>(() => ClaudeCodeSettings.From(_h.Request("x", new { WritableDirs = new[] { path } })));

        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public void A_drive_root_and_a_folder_with_rule_characters_are_refused()
    {
        var root = Path.GetPathRoot(_h.Dir)!;
        Assert.Contains("too broad", Assert.Throws<ArgumentException>(() => ClaudeCodeSettings.From(_h.Request("x", new { WritableDirs = new[] { root } }))).Message);

        foreach (var name in new[] { "con espacio", "a,b", "(x)", "a*b" })
        {
            string dir;
            try
            {
                dir = MakeDir(name);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
            {
                continue; // the file system does not allow the name (the asterisk on Windows)
            }

            var ex2 = Assert.Throws<ArgumentException>(() => ClaudeCodeSettings.From(_h.Request("x", new { WritableDirs = new[] { dir } })));
            Assert.Contains("break the permission rule", ex2.Message);
        }
    }

    [Theory]
    [InlineData("Write")]
    [InlineData("Edit")]
    public void A_writing_tool_named_by_hand_in_DisallowedTools_is_a_configuration_error_not_a_silent_override(string tool)
    {
        var dir = MakeDir("out");

        var ex = Assert.Throws<ArgumentException>(() => ClaudeCodeSettings.From(_h.Request("x", new { WritableDirs = new[] { dir }, DisallowedTools = tool + ",Bash" })));

        Assert.Contains("denies it", ex.Message);
        Assert.Contains(tool, ex.Message);
    }

    [Fact]
    public void A_denial_rule_with_a_path_in_DisallowedTools_is_kept_and_wins_over_the_folder_rule()
    {
        var dir = MakeDir("out");
        var deny = ExpectedRule(Path.Combine(dir, "locked"));
        using var command = BuildCommand(new { WritableDirs = new[] { dir }, DisallowedTools = new[] { "Bash", "NotebookEdit", deny } });

        var denied = Harness.After(command.Arguments, "--disallowedTools")!.Split(',');
        Assert.Contains(deny, denied);
        Assert.Contains(ExpectedRule(dir), Harness.After(command.Arguments, "--allowedTools")!.Split(','));
    }

    [Theory]
    [InlineData("Edit")]
    [InlineData("Write")]
    [InlineData("Write(*)")]
    [InlineData("Edit( ** )")]
    [InlineData("NotebookEdit")]
    [InlineData("MultiEdit(//c/**)")]
    public void A_writing_tool_allowed_through_AllowedTools_is_a_configuration_error(string rule)
    {
        var dir = MakeDir("out");

        var ex = Assert.Throws<ArgumentException>(() => ClaudeCodeSettings.From(_h.Request("x", new { WritableDirs = new[] { dir }, AllowedTools = new[] { rule } })));

        Assert.Contains("file-writing rule", ex.Message);
    }

    [Theory]
    [InlineData("Isolation", "Safe")]
    [InlineData("Isolation", "None")]
    [InlineData("PermissionMode", "acceptEdits")]
    public void Isolation_and_permission_mode_that_would_open_more_than_the_folders_are_refused(string option, string value)
    {
        var dir = MakeDir("out");
        var extra = new Dictionary<string, object> { ["WritableDirs"] = new[] { dir }, [option] = value };

        var ex = Assert.Throws<ArgumentException>(() => ClaudeCodeSettings.From(_h.Request("x", extra)));

        Assert.Contains("WritableDirs needs", ex.Message);
    }

    [Fact]
    public void An_explicit_Restricted_isolation_is_accepted()
    {
        var dir = MakeDir("out");

        using var command = BuildCommand(new { WritableDirs = new[] { dir }, Isolation = "Restricted" });

        Assert.Contains("--restricted", command.Arguments);
    }

    [Fact]
    public void In_Tags_mode_the_option_is_ignored_and_reported_because_there_are_no_built_in_tools()
    {
        var dir = MakeDir("out");

        var settings = ClaudeCodeSettings.From(_h.Request("x", new { ToolMode = "Tags", WritableDirs = new[] { dir } }));

        Assert.Empty(settings.WritableDirs);
        Assert.Contains("WritableDirs", settings.IgnoredInTagsMode);
    }

    [Fact]
    public async Task The_fake_cli_receives_the_rule_the_folder_and_the_restricted_flag_through_the_service()
    {
        var dir = MakeDir("out");

        var result = await _h.Service.InvokeAsync(_h.Request("hola [[fake:success]]", new { WritableDirs = new[] { dir } }));

        Assert.True(result.IsSuccess, result.Error?.Message);
        var args = Harness.Args(Assert.Single(_h.Calls()));
        Assert.Contains("--restricted", args);
        Assert.Contains(ExpectedRule(dir), Harness.After(args, "--allowedTools")!.Split(','));
        Assert.DoesNotContain("Write", Harness.After(args, "--disallowedTools")!.Split(','));
    }

    // ───────────────────────── which files were written ─────────────────────────

    private static string Use(string id, string tool, string input) =>
        "{\"type\":\"assistant\",\"message\":{\"id\":\"m" + id + "\",\"content\":[{\"type\":\"tool_use\",\"id\":\"" + id + "\",\"name\":\"" + tool + "\",\"input\":" + input + "}]}}";

    private static string Result(string id, string text, bool error) =>
        "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"" + id + "\",\"content\":\"" + text + "\",\"is_error\":" + (error ? "true" : "false") + "}]}}";

    [Fact]
    public void The_recorder_lists_only_the_successful_Write_and_Edit_results_once_each_with_the_path_resolved()
    {
        var inner = new List<string>();
        var recorder = new ClaudeCodeWriteRecorder(new InnerRecorder(inner), baseDirectory: _h.Dir);
        var monitor = new ClaudeCodeStreamMonitor(new ClaudeCodeSettings { QuotaStopUtilization = 0 }, recorder);
        var good = Path.Combine(_h.Dir, "out", "nota.md").Replace('\\', '/');
        var dotted = Path.Combine(_h.Dir, "out", "..", "out", "nota.md").Replace('\\', '/');
        var outside = Path.Combine(_h.Dir, "fuera", "nota.md").Replace('\\', '/');

        string[] lines =
        [
            Use("t1", "Write", $$"""{"file_path":"{{good}}","content":"hola"}"""),
            Result("t1", "File created successfully", false),
            Use("t2", "Write", $$"""{"file_path":"{{outside}}","content":"hola"}"""),
            Result("t2", "is outside the working directory", true),
            Use("t3", "Edit", $$"""{"file_path":"{{dotted}}","old_string":"hola","new_string":"adios"}"""),
            Result("t3", "updated", false),
            Use("t4", "Edit", """{"file_path":"rel/otro.md","old_string":"a","new_string":"b"}"""),
            Result("t4", "updated", false),
            Use("t5", "Read", $$"""{"file_path":"{{good}}"}"""),
            Result("t5", "1\\thola", false)
        ];
        foreach (var line in lines)
            monitor.OnLine(line);

        var files = recorder.Files;
        Assert.Equal(2, files.Count);
        Assert.Equal(Path.GetFullPath(good), files[0].Path);
        Assert.Equal(("Write", "t1"), (files[0].Tool, files[0].ToolUseId));
        Assert.Equal(Path.GetFullPath(Path.Combine("rel", "otro.md"), _h.Dir), files[1].Path);
        // Everything still reaches the inner observer.
        Assert.Equal(5, inner.Count(x => x.StartsWith("use ", StringComparison.Ordinal)));
        Assert.Equal(5, inner.Count(x => x.StartsWith("result ", StringComparison.Ordinal)));
    }

    private sealed class InnerRecorder(List<string> log) : IClaudeCodeActivityObserver
    {
        public void OnToolUse(ClaudeCodeToolUse use) => log.Add("use " + use.Name);

        public void OnToolResult(ClaudeCodeToolResult result) => log.Add("result " + result.Name);
    }
}
