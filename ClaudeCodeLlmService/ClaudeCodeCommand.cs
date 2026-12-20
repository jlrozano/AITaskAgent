using System.Security.Cryptography;
using System.Text;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode;

/// <summary>
/// The process to launch for one call: executable, argument list (never a command line string: the runtime does the
/// quoting, so nothing a prompt, a path or a rule contains can become a shell construct), stdin, working directory, the
/// minimal environment and the temp files to delete afterwards. Building it is pure apart from creating those files.
/// </summary>
internal sealed class ClaudeCodeCommand : IDisposable
{
    /// <summary>Environment variables of the host that are passed through: what <c>claude</c> needs to find its login and to cross a corporate proxy.</summary>
    internal static readonly string[] PassThroughEnvironment =
    [
        "PATH", "PATHEXT", "SystemRoot", "SystemDrive", "windir", "ComSpec", "TEMP", "TMP", "TMPDIR",
        "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "HOME", "APPDATA", "LOCALAPPDATA", "ProgramData",
        "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "USERNAME", "USERDOMAIN", "COMPUTERNAME", "OS",
        "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS", "LANG", "LC_ALL", "TERM",
        "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "no_proxy", "all_proxy",
        "NODE_EXTRA_CA_CERTS", "SSL_CERT_FILE", "SSL_CERT_DIR", "CLAUDE_CONFIG_DIR",
        "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_RUNTIME_DIR"
    ];

    /// <summary>
    /// Variables that would send the call to a paid API account instead of the subscription (or hand Claude Code a
    /// credential this provider must not touch): refused in <c>Env</c> and <c>PassEnv</c>.
    /// </summary>
    internal static readonly string[] ForbiddenEnvironment =
    [
        "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "ANTHROPIC_CUSTOM_HEADERS",
        "CLAUDE_CODE_OAUTH_TOKEN", "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY"
    ];

    /// <summary>Built-in tools that run commands: never allowed whole because they appear in <c>Tools</c>, only through narrow rules.</summary>
    internal static readonly string[] CommandTools = ["Bash", "PowerShell"];

    /// <summary>Variables of Claude Code that choose the prompt cache: one of them in <c>Env</c> (or <c>PassEnv</c>) wins over <see cref="ClaudeCodeSettings.PromptCache"/>.</summary>
    internal static readonly string[] PromptCacheEnvironment = ["DISABLE_PROMPT_CACHING", "CLAUDE_CODE_PROMPT_CACHE_TTL"];

    /// <summary>Makes the CLI report <c>session_state_changed</c> (set by the Agent SDK too); used by the interactive transport (in-process tools or hooks).</summary>
    internal const string SessionStateVariable = "CLAUDE_CODE_SDK_READS_SESSION_STATE";

    /// <summary>The flag that makes <c>stream-json</c> print the deltas of each message as <c>stream_event</c> lines.</summary>
    internal const string PartialMessagesFlag = "--include-partial-messages";

    private readonly List<string> _tempFiles = [];
    private readonly List<ClaudeCodeAttachmentPlan> _attachmentFolders = [];
    private ILogger? _logger;

    public required string FileName { get; init; }

    public List<string> Arguments { get; } = [];

    /// <summary>The prompt (system prompt included when it travels in the prompt).</summary>
    public required string StandardInput { get; init; }

    public required string WorkingDirectory { get; init; }

    public Dictionary<string, string> Environment { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Path of the system prompt file, when it goes in one.</summary>
    public string? SystemPromptFile { get; private set; }

    /// <summary>Path of the generated MCP config, when there is one.</summary>
    public string? GeneratedMcpConfig { get; private set; }

    /// <summary>The prompt cache as applied to the environment: a <see cref="PromptCacheMode"/> name, or <c>Env</c> when the configuration set the variables itself.</summary>
    public string PromptCacheApplied { get; private set; } = nameof(PromptCacheMode.Default);

    /// <summary>
    /// The process to launch. With <paramref name="sessionId"/> the session is saved under that id (<c>--session-id</c>) instead of
    /// <c>--no-session-persistence</c>; with <paramref name="resume"/> as well, it is the resumed run of that session (<c>--resume</c>) with
    /// <see cref="ClaudeCodeSettings.MaxTurnsAnswerPrompt"/> as stdin (or <paramref name="resumeStdin"/>, the new messages of a session by conversation)
    /// and every other argument as in the first run, so the cached prefix is read back.
    /// With <c>sentTurns</c> (the tail of a resumed session; by default all the messages, or none for a resumed run that carries no new ones) the attachments
    /// of those messages are saved as files: the folder is named in the arguments either way, so the cached prefix is read back. <c>logger</c> receives the
    /// Debug line of a temp folder that could not be deleted.
    /// </summary>
    public static ClaudeCodeCommand Build(
        ClaudeCodeSettings settings, ClaudeCodePrompt.Built built, int? maxTokens, Func<string, string?>? getEnvironmentVariable = null,
        string? sessionId = null, bool resume = false, string? resumeStdin = null, IReadOnlyList<Message>? sentTurns = null, ILogger? logger = null)
    {
        getEnvironmentVariable ??= System.Environment.GetEnvironmentVariable;
        var executable = ClaudeCodeExecutable.Resolve(settings.CliPath, getEnvironmentVariable);

        var tempRoot = ClaudeCodeSessionIndex.TempRoot(settings.TempDirectory);
        Directory.CreateDirectory(tempRoot);
        var workingDirectory = settings.WorkingDirectory is { Length: > 0 } w ? w : Path.Combine(tempRoot, "cwd");
        Directory.CreateDirectory(workingDirectory);

        built = built with { System = ClaudeCodeHints.Compose(settings, built.System) };

        var stdin = built.Prompt;
        if (resume)
            stdin = resumeStdin ?? settings.MaxTurnsAnswerPrompt; // the system prompt and the conversation are in the session already
        else if (settings.SystemPrompt == SystemPromptMode.InPrompt)
            stdin = built.System + "\n\n---\n\n" + built.Prompt;

        var command = new ClaudeCodeCommand
        {
            FileName = executable,
            StandardInput = stdin,
            WorkingDirectory = workingDirectory,
            _logger = logger
        };

        try
        {
            if (built.Attachments is { } plan)
            {
                // Registered before the files are written: a failure half way still deletes the folder.
                command._attachmentFolders.Add(plan);
                plan.Materialize(sentTurns ?? (resume ? [] : built.Turns ?? []));
            }

            command.AddArguments(settings, built, tempRoot, sessionId, resume);
            command.BuildEnvironment(settings, maxTokens, getEnvironmentVariable);
        }
        catch
        {
            command.Dispose();
            throw;
        }

        return command;
    }

    private void AddArguments(ClaudeCodeSettings settings, ClaudeCodePrompt.Built built, string tempRoot, string? sessionId, bool resume)
    {
        var args = Arguments;
        args.Add("-p");
        if (settings.Interactive)
        {
            // The prompt goes as a user message line and stdin stays open for the answers to the control requests (ClaudeCodeProcessRunner):
            // the in-process server's and the hooks'.
            args.Add("--input-format");
            args.Add("stream-json");
        }

        args.Add("--output-format");
        if (settings.Output == OutputMode.Stream)
        {
            args.Add("stream-json");
            args.Add("--verbose"); // stream-json needs it
            // The text in pieces (stream_event lines), only when the framework streams; ExtraArgs may already carry it.
            if (settings.PartialMessages && !settings.ExtraArgs.Contains(PartialMessagesFlag, StringComparer.Ordinal))
                args.Add(PartialMessagesFlag);
        }
        else
        {
            args.Add("json");
        }

        if (sessionId == null)
        {
            // The conversation is AITask's: nothing of this call is kept on disk by Claude Code and nothing can be resumed.
            args.Add("--no-session-persistence");
        }
        else
        {
            // OnMaxTurns ResumeForAnswer or SessionMode Conversation: the session is saved under an id the service chose (deleted when the call ends only for ResumeForAnswer alone, unless KeepSessions).
            args.Add(resume ? "--resume" : "--session-id");
            args.Add(sessionId);
        }

        if (!string.IsNullOrWhiteSpace(settings.Model))
        {
            args.Add("--model");
            args.Add(settings.Model);
        }

        switch (settings.EffectiveIsolationFor(built.Attachments != null))
        {
            case IsolationMode.Safe:
                args.Add("--safe-mode");
                break;
            case IsolationMode.Restricted:
                args.Add("--restricted");
                break;
        }

        // User and project MCP servers never load: the only ones are the ones this configuration names.
        var mcpFiles = new List<string>();
        if (settings.McpServers.Count > 0)
            mcpFiles.Add(GeneratedMcpConfig = WriteMcpConfig(settings, tempRoot));
        if (!string.IsNullOrWhiteSpace(settings.McpConfig))
            mcpFiles.Add(settings.McpConfig);
        // The in-process server goes inline, the form checked with 2.1.325 (a config file with an sdk entry was not tried). It is not a stdio
        // server: it does not count for Isolation Auto, and it loads under --safe-mode too.
        if (settings.ToolMode == ToolMode.InProcess)
            mcpFiles.Add(InProcessMcpConfig(settings.InProcessServerName));
        if (mcpFiles.Count > 0)
        {
            args.Add("--mcp-config");
            args.AddRange(mcpFiles);
        }

        args.Add("--strict-mcp-config");

        // Built-in tool set: --tools "" means none. A call with attachments also needs Read (the files are read by path), whatever the profile has.
        var tools = EffectiveTools(settings, built.Attachments != null);
        args.Add("--tools");
        args.Add(string.Join(',', tools));

        var allowed = AllowedRules(settings, tools);
        if (allowed.Count > 0)
        {
            args.Add("--allowedTools");
            args.Add(string.Join(',', allowed));
        }

        var disallowed = DisallowedRules(settings);
        if (built.Attachments is { } attachmentPlan && NeedsReadTool(settings))
            disallowed = [.. disallowed, .. AttachmentReadFence(attachmentPlan.Directory, [WorkingDirectory, .. settings.AddDirs])];
        if (disallowed.Count > 0)
        {
            args.Add("--disallowedTools");
            args.Add(string.Join(',', disallowed));
        }

        args.Add("--permission-mode");
        args.Add(settings.PermissionMode);

        if (!string.IsNullOrWhiteSpace(settings.PermissionPrompts))
        {
            args.Add("--permission-prompts");
            args.Add(settings.PermissionPrompts);
        }

        if (settings.MaxTurns > 0)
        {
            args.Add("--max-turns");
            args.Add(settings.MaxTurns.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (settings.MaxBudgetUsd is { } budget)
        {
            args.Add("--max-budget-usd");
            args.Add(budget.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrWhiteSpace(settings.Effort))
        {
            args.Add("--effort");
            args.Add(settings.Effort);
        }

        var addDirs = settings.AddDirs.Concat(settings.WritableDirs).Concat(built.Attachments != null ? [built.Attachments.Directory] : []).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (addDirs.Count > 0)
        {
            args.Add("--add-dir");
            args.AddRange(addDirs);
        }

        if (settings.SystemPrompt != SystemPromptMode.InPrompt)
        {
            SystemPromptFile = Path.Combine(tempRoot, $"system-{Guid.NewGuid():N}.txt");
            File.WriteAllText(SystemPromptFile, built.System, new UTF8Encoding(false));
            _tempFiles.Add(SystemPromptFile);
            args.Add(settings.SystemPrompt == SystemPromptMode.Append ? "--append-system-prompt-file" : "--system-prompt-file");
            args.Add(SystemPromptFile);
        }

        args.AddRange(settings.ExtraArgs);
    }

    /// <summary>
    /// The permission rules allowed: the built-in tools, each MCP server as a whole, one narrow rule per allowed command and the extra rules.
    /// A command tool (<see cref="CommandTools"/>) in <c>Tools</c> is never allowed whole: it would run anything.
    /// </summary>
    internal static List<string> AllowedRules(ClaudeCodeSettings settings, IReadOnlyList<string>? tools = null)
    {
        var rules = new List<string>();
        // With WritableDirs the file-writing tools are never allowed whole: the only permission they get is the narrow rule of each folder.
        var writeTools = settings.WritableDirs.Count > 0 ? ClaudeCodeSettings.WriteTools : [];
        rules.AddRange((tools ?? settings.Tools).Where(t => !t.Contains('(') && !CommandTools.Contains(t, StringComparer.OrdinalIgnoreCase) && !writeTools.Contains(t, StringComparer.OrdinalIgnoreCase)));
        rules.AddRange(settings.McpServers.Keys.Select(name => "mcp__" + name));
        if (settings.ToolMode == ToolMode.InProcess)
            rules.Add("mcp__" + settings.InProcessServerName);
        rules.AddRange(settings.AllowedCommands.Select(path => $"{settings.EffectiveCommandShell}({path} *)"));
        rules.AddRange(settings.WritableDirs.Select(WritableRule));
        rules.AddRange(settings.AllowedTools);
        return [.. rules.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// The permission rule of a writable folder: <c>Edit(//&lt;path&gt;/**)</c>, with the absolute path after <c>//</c> and the drive letter as a folder in
    /// lower case on Windows (<c>C:/a/b</c> becomes <c>//c/a/b</c>). It is an <c>Edit</c> rule because that is the one Claude Code matches for <c>Write</c> as
    /// well; a <c>Write(path)</c> rule is accepted and never matches (2.1.325, and the documentation of permissions).
    /// </summary>
    internal static string WritableRule(string directory) => $"Edit({RulePath(directory)}/**)";

    /// <summary>The absolute path of a folder in permission-rule syntax: <c>C:\a\b</c> becomes <c>//c/a/b</c>, <c>/a/b</c> becomes <c>//a/b</c>.</summary>
    internal static string RulePath(string directory)
    {
        var path = directory.Replace('\\', '/').TrimEnd('/');
        if (path.Length >= 2 && path[1] == ':')
            path = "/" + char.ToLowerInvariant(path[0]) + path[2..];
        return "/" + path;
    }

    /// <summary>
    /// When the call has <c>Read</c> only because of its attachments, <c>Read(//&lt;folder&gt;/**)</c> denials for the working directory and each of
    /// <see cref="ClaudeCodeSettings.AddDirs"/>: under <c>--restricted</c> a Read inside a working directory is allowed by the mode with no rule at all (measured with
    /// 2.1.325 on 2026-11-16, <c>reason_type: mode</c>), so the Read added for the attachments would otherwise also open folders the profile could not read. A folder that
    /// holds the attachments folder is left out (a denial would win over it), and so is one whose path would break the comma-separated rule list.
    /// </summary>
    internal static List<string> AttachmentReadFence(string attachmentsDirectory, IEnumerable<string> readableDirectories)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var attachments = Path.TrimEndingDirectorySeparator(Path.GetFullPath(attachmentsDirectory)) + Path.DirectorySeparatorChar;
        var rules = new List<string>();
        foreach (var directory in readableDirectories.Where(d => !string.IsNullOrWhiteSpace(d)))
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
            if (attachments.StartsWith(full, comparison) || full.IndexOfAny([',', '(', ')']) >= 0)
                continue;
            rules.Add($"{ClaudeCodeAttachmentPlan.ReadTool}({RulePath(full)}/**)");
        }

        return rules;
    }

    /// <summary>
    /// The built-in tools of the call: <see cref="ClaudeCodeSettings.Tools"/>, plus <c>Read</c> when the call carries attachments and the configuration does not
    /// have it (this is also the case of <see cref="ToolMode.Tags"/> and <see cref="ToolMode.InProcess"/>, which run without built-in tools: the one exception
    /// to that). <see cref="ClaudeCodeSettings.DenyReadPaths"/> and the isolation are not relaxed.
    /// </summary>
    /// <exception cref="NotSupportedException">The configuration denies Read as a whole: the attachments could not be opened.</exception>
    internal static IReadOnlyList<string> EffectiveTools(ClaudeCodeSettings settings, bool hasAttachments)
    {
        if (!hasAttachments || !NeedsReadTool(settings))
            return settings.Tools;
        if (settings.DisallowedTools.Contains(ClaudeCodeAttachmentPlan.ReadTool, StringComparer.OrdinalIgnoreCase))
            throw new NotSupportedException(
                $"The call carries attachments, which Claude Code reads with its Read tool, and {ClaudeCodeSettings.DisallowedToolsKey} denies Read. " +
                $"Remove Read from {ClaudeCodeSettings.DisallowedToolsKey} or set {ClaudeCodeSettings.AttachmentsKey} to {nameof(AttachmentsMode.Reject)}.");
        return [.. settings.Tools, ClaudeCodeAttachmentPlan.ReadTool];
    }

    /// <summary>Whether the configuration lacks the Read tool (so a call with attachments adds it).</summary>
    internal static bool NeedsReadTool(ClaudeCodeSettings settings) =>
        !settings.Tools.Contains(ClaudeCodeAttachmentPlan.ReadTool, StringComparer.OrdinalIgnoreCase);

    /// <summary>The permission rules denied: <see cref="ClaudeCodeSettings.DisallowedTools"/> plus Read, Grep and Glob rules for each of <see cref="ClaudeCodeSettings.DenyReadPaths"/>.</summary>
    internal static List<string> DisallowedRules(ClaudeCodeSettings settings)
    {
        var rules = new List<string>(settings.DisallowedTools);
        foreach (var path in settings.DenyReadPaths)
        {
            foreach (var tool in new[] { "Read", "Grep", "Glob" })
                rules.Add($"{tool}({path})");
        }

        return [.. rules.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The declaration of the in-process server: <c>{"mcpServers":{"&lt;name&gt;":{"type":"sdk","name":"&lt;name&gt;"}}}</c>, as the Agent SDK passes it.</summary>
    internal static string InProcessMcpConfig(string name) =>
        new JObject { ["mcpServers"] = new JObject { [name] = new JObject { ["type"] = "sdk", ["name"] = name } } }.ToString(Formatting.None);

    private static string WriteMcpConfig(ClaudeCodeSettings settings, string tempRoot)
    {
        var servers = new JObject();
        foreach (var (name, server) in settings.McpServers.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            var entry = new JObject
            {
                ["type"] = "stdio",
                ["command"] = server.Command,
                ["args"] = new JArray(server.Args)
            };
            if (server.Env.Count > 0)
                entry["env"] = JObject.FromObject(server.Env);
            servers[name] = entry;
        }

        var json = new JObject { ["mcpServers"] = servers }.ToString(Formatting.Indented);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..16].ToLowerInvariant();
        var path = Path.Combine(tempRoot, $"mcp-{hash}.json");
        // Named by content: concurrent calls with the same servers share one file, and an existing one is the same text.
        if (!File.Exists(path))
        {
            var staging = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllText(staging, json, new UTF8Encoding(false));
            try
            {
                File.Move(staging, path, overwrite: true);
            }
            catch (IOException) when (File.Exists(path))
            {
                File.Delete(staging);
            }
        }

        return path;
    }

    private void BuildEnvironment(ClaudeCodeSettings settings, int? maxTokens, Func<string, string?> getEnvironmentVariable)
    {
        foreach (var name in PassThroughEnvironment.Concat(settings.PassEnv))
        {
            if (IsForbiddenEnvironment(name))
                throw new ArgumentException($"PassEnv names '{name}', which the provider never passes (it would bill an API account or hand over a credential).");
            if (getEnvironmentVariable(name) is { } value)
                Environment[name] = value;
        }

        foreach (var (name, value) in settings.Env)
        {
            if (IsForbiddenEnvironment(name))
                throw new ArgumentException($"Env sets '{name}', which the provider never passes (it would bill an API account or hand over a credential).");
            Environment[name] = value;
        }

        // A background self-update replacing the executable in the middle of a run helps nobody.
        Environment["DISABLE_AUTOUPDATER"] = "1";

        // What the Agent SDK sets: the CLI then prints session_state_changed, and "idle" after the result says the turn is over and stdin may close.
        if (settings.Interactive && !Environment.ContainsKey(SessionStateVariable))
            Environment[SessionStateVariable] = "1";

        if (PromptCacheEnvironment.Any(Environment.ContainsKey))
        {
            PromptCacheApplied = "Env";
        }
        else
        {
            var cache = settings.EffectivePromptCache;
            PromptCacheApplied = cache.ToString();
            switch (cache)
            {
                case PromptCacheMode.Off:
                    Environment["DISABLE_PROMPT_CACHING"] = "1";
                    break;
                case PromptCacheMode.FiveMinutes:
                    Environment["CLAUDE_CODE_PROMPT_CACHE_TTL"] = "5m";
                    break;
                case PromptCacheMode.OneHour:
                    Environment["CLAUDE_CODE_PROMPT_CACHE_TTL"] = "1h";
                    break;
            }
        }

        if (settings.PassMaxTokens && maxTokens is > 0)
            Environment["CLAUDE_CODE_MAX_OUTPUT_TOKENS"] = maxTokens.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static bool IsForbiddenEnvironment(string name) =>
        ForbiddenEnvironment.Contains(name, StringComparer.OrdinalIgnoreCase);

    public void Dispose()
    {
        foreach (var file in _tempFiles)
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // a temp prompt file left behind is harmless; the call already finished
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        _tempFiles.Clear();

        foreach (var folder in _attachmentFolders)
            folder.Delete(_logger);
        _attachmentFolders.Clear();
    }
}

/// <summary>Finds the <c>claude</c> executable: an explicit path, or a bare name looked up in PATH.</summary>
internal static class ClaudeCodeExecutable
{
    private static readonly string[] ScriptExtensions = [".cmd", ".bat", ".ps1", ".sh", ".vbs", ".js"];

    /// <summary>Whether the path names a script (its arguments would go through a shell or an interpreter).</summary>
    public static bool IsScript(string path) => ScriptExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <exception cref="FileNotFoundException">Nothing at that path or in PATH.</exception>
    /// <exception cref="NotSupportedException">A script: arguments of a script go through a shell, which the provider never uses.</exception>
    public static string Resolve(string cliPath, Func<string, string?> getEnvironmentVariable)
    {
        var path = cliPath.Trim().Trim('"');
        string? found = null;
        if (Path.IsPathRooted(path) || path.Contains('/') || path.Contains('\\'))
        {
            found = File.Exists(path) ? Path.GetFullPath(path) : null;
        }
        else
        {
            var extensions = Path.HasExtension(path) ? [""] : OperatingSystem.IsWindows() ? new[] { ".exe" } : [""];
            foreach (var directory in (getEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (var extension in extensions)
                {
                    var candidate = Path.Combine(directory.Trim('"'), path + extension);
                    if (File.Exists(candidate))
                    {
                        found = candidate;
                        break;
                    }
                }

                if (found != null)
                    break;
            }
        }

        if (found == null)
            throw new FileNotFoundException(
                $"The Claude Code executable '{cliPath}' was not found. Set the provider's BaseUrl (or the CliPath option) to the path of claude{(OperatingSystem.IsWindows() ? ".exe" : "")}, or put it in PATH.");

        if (IsScript(found))
            throw new NotSupportedException(
                $"'{found}' is a script: the arguments of a script would go through a shell. Point CliPath at the claude executable itself.");

        return found;
    }
}

/// <summary>The session file Claude Code saves for a call that does not run with <c>--no-session-persistence</c>.</summary>
internal static class ClaudeCodeSessionFiles
{
    /// <summary>
    /// Deletes <c>&lt;CLAUDE_CONFIG_DIR or ~/.claude&gt;/projects/*/&lt;id&gt;.jsonl</c> and a folder <c>&lt;id&gt;</c> next to it if there is one, using the
    /// environment the process ran with. Best effort: returns what could not be deleted (or looked up), never throws.
    /// </summary>
    public static List<string> Delete(string sessionId, IReadOnlyDictionary<string, string> environment)
    {
        var problems = new List<string>();
        // Only an id this service generated: a GUID cannot carry separators or '..', so nothing outside projects/*/ can be named.
        if (!Guid.TryParseExact(sessionId, "D", out _))
        {
            problems.Add($"'{sessionId}' is not a session id of this service; nothing deleted.");
            return problems;
        }

        try
        {
            var configDir = environment.GetValueOrDefault("CLAUDE_CONFIG_DIR") is { Length: > 0 } c
                ? c
                : Path.Combine(
                    environment.GetValueOrDefault("USERPROFILE") is { Length: > 0 } u ? u
                    : environment.GetValueOrDefault("HOME") is { Length: > 0 } h ? h
                    : System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile),
                    ".claude");
            var projects = Path.Combine(configDir, "projects");
            if (!Directory.Exists(projects))
                return problems;

            foreach (var project in Directory.EnumerateDirectories(projects))
            {
                var file = Path.Combine(project, sessionId + ".jsonl");
                var folder = Path.Combine(project, sessionId);
                try
                {
                    if (File.Exists(file))
                        File.Delete(file);
                    if (Directory.Exists(folder))
                        Directory.Delete(folder, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    problems.Add($"{file}: {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            problems.Add(ex.Message);
        }

        return problems;
    }
}
