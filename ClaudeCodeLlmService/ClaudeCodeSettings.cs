using AITaskAgent.LLM.Models;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode;

/// <summary>What the service does with the framework tools a request carries (<see cref="LlmRequest.Tools"/>).</summary>
public enum FrameworkToolsPolicy
{
    /// <summary>Ignored, with one warning per distinct tool set: Claude Code runs its own tool loop and cannot call them.</summary>
    Warn,

    /// <summary>Ignored without a warning.</summary>
    Ignore,

    /// <summary>The call fails (typed, not retriable) so a step that needs its tools falls back to a provider that has a tool loop.</summary>
    Reject
}

/// <summary>Where the system prompt of the step goes.</summary>
public enum SystemPromptMode
{
    /// <summary><c>--system-prompt-file</c>: replaces Claude Code's own system prompt (the default; no coding-assistant persona, fewer tokens).</summary>
    Replace,

    /// <summary><c>--append-system-prompt-file</c>: after Claude Code's own prompt.</summary>
    Append,

    /// <summary>No flag: the system prompt is the first block of the stdin prompt.</summary>
    InPrompt
}

/// <summary>How much of the user's own Claude Code setup (settings, CLAUDE.md, hooks, skills, plugins, user MCP servers) the call may load.</summary>
public enum IsolationMode
{
    /// <summary><see cref="Restricted"/> when the call has file tools, MCP servers, commands or writable folders (<c>--safe-mode</c> drops <c>--mcp-config</c> and lets the file tools read outside the allowed folders); <see cref="Safe"/> otherwise.</summary>
    Auto,

    /// <summary><c>--safe-mode</c>: every customization off except the user's permanent permission rules and plugins. Verified: 792 tokens of overhead for a call without tools; MCP servers do NOT load under it; Read, Grep and Glob DO read outside the working directory and <c>AddDirs</c> (2.1.325). Not for calls with file tools.</summary>
    Safe,

    /// <summary><c>--restricted</c>: settings files ignored, file tools confined to the working directories (Read, Grep and Glob outside them are denied: measured 2026-11-16). Verified: MCP servers load; user skills still appear in the session (its plugins do not: only the built-in ones); a narrow <c>PowerShell(&lt;exe&gt; *)</c> rule runs under it (2.1.325).</summary>
    Restricted,

    /// <summary>No isolation flag: the user's settings, hooks and plugins apply. Not recommended.</summary>
    None
}

/// <summary>What the service asks Claude Code to print.</summary>
public enum OutputMode
{
    /// <summary><c>stream-json --verbose</c>: every message as it happens. Lets the service enforce <see cref="ClaudeCodeSettings.MaxTurns"/>, check the MCP servers connected and watch the subscription's utilization.</summary>
    Stream,

    /// <summary><c>json</c>: only the final result object. No control while the call runs.</summary>
    Json
}

/// <summary>How the framework tools of a request reach the model.</summary>
public enum ToolMode
{
    /// <summary>The default: Claude Code runs its own tool loop (Read/Grep/Glob and the MCP servers of the configuration) inside the call and the framework tools of the request are not callable (see <see cref="FrameworkToolsPolicy"/>).</summary>
    Native,

    /// <summary>
    /// The framework tools are text: the catalog of the request goes into the system prompt, the built-in tools and the MCP servers of Claude Code are switched off
    /// (<c>--tools ""</c>), the model writes <c>&lt;tool name="..."&gt;{json}&lt;/tool&gt;</c> tags, and the service returns them as tool calls of the framework, whose own loop
    /// runs them (limiter, ledger, note protocol) and sends the conversation again. No session unless <c>SessionMode</c> is Conversation: otherwise every call carries the whole conversation.
    /// </summary>
    Tags,

    /// <summary>
    /// The framework tools of the request are native tools of Claude Code served from this process: an MCP server of type <c>sdk</c>
    /// (<see cref="ClaudeCodeSettings.InProcessServerName"/>) answered over the control protocol of the Agent SDK on stdin/stdout
    /// (<c>--input-format stream-json</c>). The provider runs none of them: a call of the model comes back to the framework as a tool call, the
    /// framework's own loop runs it and invokes the provider again with the result, which goes to the same Claude Code process, kept alive between the
    /// invocations (one process per turn). Built-in tools and external MCP servers, when the configuration enables them, are run by Claude Code alone.
    /// Without tools in the request it is a plain call. See <c>docs/claude-code/MODO-EN-PROCESO.md</c>.
    /// </summary>
    InProcess
}

/// <summary>
/// Prompt cache of the call, set through Claude Code's environment. Measured with 2.1.325 on a subscription: the main conversation writes its cache with a
/// 1-hour TTL, billed at 2x the input; a single call writes almost all its input and nobody reads it back (<c>DISABLE_PROMPT_CACHING=1</c> cut the list
/// cost of one call by 49 %, <c>CLAUDE_CODE_PROMPT_CACHE_TTL=5m</c> by 36 %), while a native tool loop reads the cache incrementally round after round.
/// </summary>
public enum PromptCacheMode
{
    /// <summary><see cref="Off"/> for a call that is one model request by construction (native, no tools, no MCP, no commands); <see cref="FiveMinutes"/> otherwise.</summary>
    Auto,

    /// <summary>Nothing is set: the CLI's own behaviour.</summary>
    Default,

    /// <summary><c>DISABLE_PROMPT_CACHING=1</c>.</summary>
    Off,

    /// <summary><c>CLAUDE_CODE_PROMPT_CACHE_TTL=5m</c> (also written <c>5m</c>).</summary>
    FiveMinutes,

    /// <summary><c>CLAUDE_CODE_PROMPT_CACHE_TTL=1h</c> (also written <c>1h</c>).</summary>
    OneHour
}

/// <summary>The command-running tool that <see cref="ClaudeCodeSettings.AllowedCommands"/> go through.</summary>
public enum CommandShellKind
{
    /// <summary><see cref="PowerShell"/> on Windows (measured with 2.1.325: there is no <c>Bash</c> tool there), <see cref="Bash"/> elsewhere.</summary>
    Auto,

    /// <summary>The PowerShell tool.</summary>
    PowerShell,

    /// <summary>The Bash tool.</summary>
    Bash
}

/// <summary>What happens when the service stops a call for <see cref="ClaudeCodeSettings.MaxTurns"/>.</summary>
public enum MaxTurnsPolicy
{
    /// <summary>The call fails (<c>MaxTurns</c>, not retriable) and what it spent is lost.</summary>
    Fail,

    /// <summary>
    /// The call runs with a saved session; when it is stopped, one resumed run (<c>--resume</c>, same arguments) asks for the answer with what was
    /// already read. Only with <see cref="OutputMode.Stream"/> and <see cref="ToolMode.Native"/>: in <see cref="ToolMode.Tags"/> and
    /// <see cref="ToolMode.InProcess"/> it is ignored (with a warning) and a stop for MaxTurns fails the call.
    /// </summary>
    ResumeForAnswer
}

/// <summary>Whether Claude Code keeps a session per AITask conversation.</summary>
public enum SessionMode
{
    /// <summary>The default: no session (<c>--no-session-persistence</c>); every call carries the whole history.</summary>
    None,

    /// <summary>
    /// One Claude Code session per conversation, kept in <c>ConversationContext.Metadata</c>: while the history that arrives extends what the session
    /// already saw, the call is a <c>--resume</c> that sends only the new messages; otherwise a new session starts with the whole history.
    /// AITask stays the owner of the history, the session is an optimization.
    /// </summary>
    Conversation
}

/// <summary>An MCP server (stdio) that Claude Code starts for the call; written to the <c>--mcp-config</c> file.</summary>
public sealed class ClaudeCodeMcpServer
{
    /// <summary>Executable to launch.</summary>
    public string Command { get; set; } = "";

    /// <summary>Arguments of the executable (passed as given; the CLI does the quoting).</summary>
    public List<string> Args { get; set; } = [];

    /// <summary>Extra environment of the server process. Never put credentials here.</summary>
    public Dictionary<string, string> Env { get; set; } = [];
}

/// <summary>
/// Settings of the Claude Code provider, read from the <c>Options</c> of the provider's (and the profile's) <c>Inference</c>
/// plus the request itself: <see cref="LlmRequest.BaseUrl"/> is the path of the <c>claude</c> executable (optional:
/// <c>claude</c> in PATH by default, see <c>ClaudeCodeLlmService.Describe</c>; a URL means nothing here), <see cref="LlmRequest.Model"/> is the alias
/// (<c>sonnet</c>, <c>opus</c>, <c>haiku</c>) or full model id, and <c>RequestTimeoutSeconds</c> is the per-attempt limit.
/// </summary>
/// <remarks>
/// Array options accept a JSON array or a comma/space separated string (an empty array does not survive
/// <c>IConfiguration</c>: use <c>""</c> or <c>"none"</c> for "no built-in tools").
/// </remarks>
public sealed class ClaudeCodeSettings
{
    /// <summary>Option name of <see cref="CliPath"/>.</summary>
    public const string CliPathKey = "CliPath";
    /// <summary>Option name of <see cref="AddDirs"/>.</summary>
    public const string AddDirsKey = "AddDirs";
    /// <summary>Option name of <see cref="WorkingDirectory"/>.</summary>
    public const string WorkingDirectoryKey = "WorkingDirectory";
    /// <summary>Option name of <see cref="McpConfig"/>.</summary>
    public const string McpConfigKey = "McpConfig";
    /// <summary>Option name of <see cref="McpServers"/>.</summary>
    public const string McpServersKey = "McpServers";
    /// <summary>Option name of <c>ToolMode</c>.</summary>
    public const string ToolModeKey = "ToolMode";
    /// <summary>Option name of <see cref="Tools"/>.</summary>
    public const string ToolsKey = "Tools";
    /// <summary>Option name of <see cref="AllowedTools"/>.</summary>
    public const string AllowedToolsKey = "AllowedTools";
    /// <summary>Option name of <see cref="DisallowedTools"/>.</summary>
    public const string DisallowedToolsKey = "DisallowedTools";
    /// <summary>Option name of <see cref="PermissionMode"/>.</summary>
    public const string PermissionModeKey = "PermissionMode";
    /// <summary>Option name of <see cref="PermissionPrompts"/>.</summary>
    public const string PermissionPromptsKey = "PermissionPrompts";
    /// <summary>Option name of <see cref="MaxTurns"/>.</summary>
    public const string MaxTurnsKey = "MaxTurns";
    /// <summary>Option name of <see cref="MaxBudgetUsd"/>.</summary>
    public const string MaxBudgetUsdKey = "MaxBudgetUsd";
    /// <summary>Option name of <see cref="Effort"/>.</summary>
    public const string EffortKey = "Effort";
    /// <summary>Option name of <see cref="Isolation"/>.</summary>
    public const string IsolationKey = "Isolation";
    /// <summary>Option name of <see cref="Output"/>.</summary>
    public const string OutputModeKey = "OutputMode";
    /// <summary>Option name of <see cref="QuotaStopUtilization"/>.</summary>
    public const string QuotaStopUtilizationKey = "QuotaStopUtilization";
    /// <summary>Option name of <see cref="SystemPrompt"/>.</summary>
    public const string SystemPromptModeKey = "SystemPromptMode";
    /// <summary>Option name of <see cref="ExtraArgs"/>.</summary>
    public const string ExtraArgsKey = "ExtraArgs";
    /// <summary>Option name of <see cref="Env"/>.</summary>
    public const string EnvKey = "Env";
    /// <summary>Option name of <see cref="PassEnv"/>.</summary>
    public const string PassEnvKey = "PassEnv";
    /// <summary>Option name of <see cref="FrameworkTools"/>.</summary>
    public const string FrameworkToolsKey = "FrameworkTools";
    /// <summary>Option name of <see cref="PassMaxTokens"/>.</summary>
    public const string PassMaxTokensKey = "PassMaxTokens";
    /// <summary>Option name of <see cref="TempDirectory"/>.</summary>
    public const string TempDirectoryKey = "TempDirectory";
    /// <summary>Option name of <see cref="ContextTokens"/>.</summary>
    public const string ContextTokensKey = "ContextTokens";
    /// <summary>Option name of <see cref="QuotaCooldown"/>, in seconds.</summary>
    public const string QuotaCooldownSecondsKey = "QuotaCooldownSeconds";
    /// <summary>Option name of <see cref="TracePrompt"/>.</summary>
    public const string TracePromptKey = "TracePrompt";
    /// <summary>Option name of <see cref="ToolNameHints"/>.</summary>
    public const string ToolNameHintsKey = "ToolNameHints";
    /// <summary>Option name of <see cref="DenyReadPaths"/>.</summary>
    public const string DenyReadPathsKey = "DenyReadPaths";
    /// <summary>Option name of <see cref="TurnBudgetHint"/>.</summary>
    public const string TurnBudgetHintKey = "TurnBudgetHint";
    /// <summary>Option name of <see cref="VerifyHint"/>.</summary>
    public const string VerifyHintKey = "VerifyHint";
    /// <summary>Option name of <see cref="PromptCache"/>.</summary>
    public const string PromptCacheKey = "PromptCache";
    /// <summary>Option name of <see cref="AllowedCommands"/>.</summary>
    public const string AllowedCommandsKey = "AllowedCommands";
    /// <summary>Option name of <see cref="WritableDirs"/>.</summary>
    public const string WritableDirsKey = "WritableDirs";
    /// <summary>Option name of <see cref="CommandShell"/>.</summary>
    public const string CommandShellKey = "CommandShell";
    /// <summary>Option name of <see cref="OnMaxTurns"/>.</summary>
    public const string OnMaxTurnsKey = "OnMaxTurns";
    /// <summary>Option name of <see cref="MaxTurnsAnswerPrompt"/>.</summary>
    public const string MaxTurnsAnswerPromptKey = "MaxTurnsAnswerPrompt";
    /// <summary>Option name of <see cref="KeepSessions"/>.</summary>
    public const string KeepSessionsKey = "KeepSessions";
    /// <summary>Option name of <see cref="Session"/>.</summary>
    public const string SessionModeKey = "SessionMode";
    /// <summary>Option name of <see cref="SessionRetentionHours"/>.</summary>
    public const string SessionRetentionHoursKey = "SessionRetentionHours";
    /// <summary>Option name of <see cref="InProcessServerName"/>.</summary>
    public const string InProcessServerNameKey = "InProcessServerName";
    /// <summary>Option name of <see cref="InProcessQualifyToolNames"/>.</summary>
    public const string InProcessQualifyToolNamesKey = "InProcessQualifyToolNames";
    /// <summary>Option name of <see cref="InProcessIdleTimeout"/>, in seconds.</summary>
    public const string InProcessIdleTimeoutSecondsKey = "InProcessIdleTimeoutSeconds";
    /// <summary>Option name of <see cref="InProcessMaxResultSizeChars"/>.</summary>
    public const string InProcessMaxResultSizeCharsKey = "InProcessMaxResultSizeChars";
    /// <summary>Option name of <see cref="Attachments"/>.</summary>
    public const string AttachmentsKey = "Attachments";
    /// <summary>Option name of <see cref="MaxAttachmentBytes"/>.</summary>
    public const string MaxAttachmentBytesKey = "MaxAttachmentBytes";

    // Shared with the OpenAI service so one JSON block configures any provider the same way.
    /// <summary>Option name of <see cref="MaxConcurrentRequests"/>.</summary>
    public const string MaxConcurrentRequestsKey = "MaxConcurrentRequests";
    /// <summary>Option name of <see cref="RetryMaxAttempts"/>.</summary>
    public const string RetryMaxAttemptsKey = "RetryMaxAttempts";
    /// <summary>Option name of <see cref="RetryInitialDelay"/>, in seconds.</summary>
    public const string RetryInitialDelaySecondsKey = "RetryInitialDelaySeconds";
    /// <summary>Option name of <see cref="RetryMaxDelay"/>, in seconds.</summary>
    public const string RetryMaxDelaySecondsKey = "RetryMaxDelaySeconds";

    /// <summary>Default <see cref="CliPath"/>: the bare name <c>claude</c>, looked up in PATH.</summary>
    public const string DefaultCliPath = "claude";
    /// <summary>Default <see cref="MaxTurns"/>: model round trips per call.</summary>
    public const int DefaultMaxTurns = 10;
    /// <summary>Default time limit per attempt, in seconds, when the request sets no timeout.</summary>
    public const int DefaultTimeoutSeconds = 600;
    /// <summary>Default <see cref="MaxConcurrentRequests"/>.</summary>
    public const int DefaultMaxConcurrentRequests = 2;
    /// <summary>Default <see cref="RetryMaxAttempts"/>: total attempts of a call, the first one included.</summary>
    public const int DefaultRetryMaxAttempts = 2;
    /// <summary>Default <see cref="QuotaCooldown"/>, in seconds (5 minutes).</summary>
    public const int DefaultQuotaCooldownSeconds = 300;
    /// <summary>Default <see cref="ContextTokens"/>: 200,000 tokens.</summary>
    public const int DefaultContextTokens = 200_000;
    /// <summary>Default <see cref="SessionRetentionHours"/>: 168 hours (7 days).</summary>
    public const double DefaultSessionRetentionHours = 168;
    /// <summary>Default <see cref="QuotaStopUtilization"/>: 0.95 (95 %).</summary>
    public const double DefaultQuotaStopUtilization = 0.95;
    /// <summary>Default <see cref="InProcessServerName"/>.</summary>
    public const string DefaultInProcessServerName = "aitask";
    /// <summary>Default <see cref="InProcessIdleTimeout"/>, in seconds (10 minutes).</summary>
    public const double DefaultInProcessIdleTimeoutSeconds = 600;

    /// <summary>
    /// The largest size Claude Code lets an MCP tool declare for its results, in characters: a longer result is saved to a
    /// file whatever the tool declares. Measured with 2.1.355: 500,000 characters reach the model, 500,001 do not.
    /// </summary>
    public const int MaxResultSizeCharsCeiling = 500_000;

    /// <summary>Largest attachment (decoded) the provider saves for Claude Code to read: 20 MB.</summary>
    public const long DefaultMaxAttachmentBytes = 20L * 1024 * 1024;

    /// <summary>Model round trips the resumed run of <see cref="MaxTurnsPolicy.ResumeForAnswer"/> may take before the call fails as it does without it.</summary>
    public const int ResumeMaxTurns = 3;

    /// <summary>Default <see cref="MaxTurnsAnswerPrompt"/>: stop investigating and write the final answer without tools.</summary>
    public const string DefaultMaxTurnsAnswerPrompt =
        "Stop investigating now. Do not call any tool. Using only what you have already gathered, write the complete final answer now, " +
        "in the format the instructions ask for.";

    /// <summary>Flags the service refuses in <see cref="ExtraArgs"/>: they break the isolation, the statelessness or the permission floor.</summary>
    internal static readonly string[] ForbiddenExtraFlags =
    [
        "--dangerously-skip-permissions", "--allow-dangerously-skip-permissions", "--bare",
        "--resume", "-r", "--continue", "-c", "--session-id", "--fork-session", "--from-pr", "--teleport",
        "--bg", "--background", "--cloud", "--remote-control", "--worktree", "-w", "--chrome", "--ide", "--plugin-url"
    ];

    /// <summary>
    /// Flags the provider writes itself from its own options: one in <see cref="ExtraArgs"/> would be a second, conflicting value (or, for the transport and the
    /// permissions, a way round the provider's checks), so it is refused naming the option to use instead.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> ManagedFlags = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["--input-format"] = "the transport is the provider's (stdin text, or stream-json for ToolMode InProcess and hooks): use ToolMode or the hooks of the request",
        ["--output-format"] = $"use {OutputModeKey}",
        ["--mcp-config"] = $"use {McpServersKey} or {McpConfigKey}",
        ["--strict-mcp-config"] = "the provider always passes it: no MCP server outside the configuration loads",
        ["--permission-prompt-tool"] = $"it hands the permission prompts to an MCP tool; use {PermissionPromptsKey}",
        ["--settings"] = "it loads settings (permissions, hooks) outside the isolation; use Isolation, the hooks of the request and the permission options",
        ["--system-prompt"] = $"use the system prompt of the step and {SystemPromptModeKey}",
        ["--system-prompt-file"] = $"use the system prompt of the step and {SystemPromptModeKey}",
        ["--append-system-prompt"] = $"use the system prompt of the step and {SystemPromptModeKey}",
        ["--append-system-prompt-file"] = $"use the system prompt of the step and {SystemPromptModeKey}",
        ["--tools"] = $"use {ToolsKey}",
        ["--allowedTools"] = $"use {AllowedToolsKey}, {AllowedCommandsKey} or {McpServersKey}",
        ["--allowed-tools"] = $"use {AllowedToolsKey}, {AllowedCommandsKey} or {McpServersKey}",
        ["--disallowedTools"] = $"use {DisallowedToolsKey} or {DenyReadPathsKey}",
        ["--disallowed-tools"] = $"use {DisallowedToolsKey} or {DenyReadPathsKey}",
        ["--permission-mode"] = $"use {PermissionModeKey}",
        ["--safe-mode"] = $"use {IsolationKey}",
        ["--restricted"] = $"use {IsolationKey}",
        ["--setting-sources"] = $"it chooses which settings files load (the user's permission rules, hooks) outside the isolation; use {IsolationKey}",
        ["--plugin-dir"] = "it loads a plugin (hooks that run commands, MCP servers, skills) outside the isolation; the provider does not load plugins"
    };

    /// <summary>The values of --effort, from least to most reasoning (the reasoning option of the schema).</summary>
    internal static readonly string[] EffortLevels = ["low", "medium", "high", "xhigh", "max"];

    /// <summary>Permission modes accepted: <c>bypassPermissions</c> is not one of them.</summary>
    internal static readonly string[] AllowedPermissionModes = ["acceptEdits", "auto", "manual", "dontAsk", "plan"];

    /// <summary>Path of the <c>claude</c> executable (BaseUrl of the provider, or this option); a bare name is looked up in PATH.</summary>
    public string CliPath { get; init; } = DefaultCliPath;

    /// <summary>The model: alias or full id (the profile's Model).</summary>
    public string Model { get; init; } = "";

    /// <summary>Directories Claude Code may read besides its working directory (<c>--add-dir</c>), typically the repository analysed.</summary>
    public IReadOnlyList<string> AddDirs { get; init; } = [];

    /// <summary>Working directory of the process. Null: an empty directory under the temp folder, so no project CLAUDE.md is loaded by accident.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>A ready MCP config file (<c>--mcp-config</c>); it is combined with <see cref="McpServers"/>.</summary>
    public string? McpConfig { get; init; }

    /// <summary>MCP servers to start, written to a generated config file. Each gets <c>mcp__&lt;name&gt;</c> allowed.</summary>
    public IReadOnlyDictionary<string, ClaudeCodeMcpServer> McpServers { get; init; } = new Dictionary<string, ClaudeCodeMcpServer>();

    /// <summary>Built-in tools Claude Code offers (<c>--tools</c>); empty = none. Default read-only: Read, Grep, Glob.</summary>
    public IReadOnlyList<string> Tools { get; init; } = ["Read", "Grep", "Glob"];

    /// <summary>Extra permission rules to allow (<c>--allowedTools</c>) besides the tools, the MCP servers and the writable directories.</summary>
    public IReadOnlyList<string> AllowedTools { get; init; } = [];

    /// <summary>Tools denied (<c>--disallowedTools</c>). Default: everything that runs commands, writes or reaches the network.</summary>
    public IReadOnlyList<string> DisallowedTools { get; init; } = DefaultDisallowedTools;

    /// <summary>Default <see cref="DisallowedTools"/>: the tools that run commands, write files or reach the network.</summary>
    public static IReadOnlyList<string> DefaultDisallowedTools { get; } =
        ["Bash", "PowerShell", "Edit", "Write", "NotebookEdit", "WebFetch", "WebSearch"];

    /// <summary><c>--permission-mode</c>; <c>dontAsk</c> denies whatever is not allowed by a rule.</summary>
    public string PermissionMode { get; init; } = "dontAsk";

    /// <summary><c>--permission-prompts</c> (<c>none</c>: nobody answers prompts, so anything that would prompt is denied). Empty omits the flag.</summary>
    public string? PermissionPrompts { get; init; } = "none";

    /// <summary>
    /// Cap of the tool loop inside one call, counted in model round trips (distinct assistant message ids of the stream; not
    /// the CLI's <c>num_turns</c>, which counts differently). Enforced by this service in <see cref="OutputMode.Stream"/>: it
    /// stops the process when one more round trip would exceed it. It is also passed as <c>--max-turns</c>, a flag missing
    /// from <c>claude --help</c> that 2.1.319 accepts; its effect was not demonstrated (the real call used exactly the 2
    /// round trips allowed). The default is <see cref="DefaultMaxTurns"/>, also when the option is 0 or less in <see cref="ToolMode.Native"/> and
    /// <see cref="ToolMode.Tags"/>; only <see cref="ToolMode.InProcess"/> defaults to 0 (no cap: neither the flag nor the stop), because there the
    /// framework's loop bounds the framework calls (<c>MaxToolIterations</c>) and the option can still set a cap.
    /// </summary>
    public int MaxTurns { get; init; } = DefaultMaxTurns;

    /// <summary><c>--max-budget-usd</c> per call (list price); null = no cap.</summary>
    public decimal? MaxBudgetUsd { get; init; }

    /// <summary><c>--effort</c> (low, medium, high, xhigh, max); null = the CLI's default.</summary>
    public string? Effort { get; init; }

    /// <summary>How much of the user's own Claude Code setup the call loads. <see cref="IsolationMode.Auto"/> by default.</summary>
    public IsolationMode Isolation { get; init; } = IsolationMode.Auto;

    /// <summary>What Claude Code prints for the call. <see cref="OutputMode.Stream"/> by default.</summary>
    public OutputMode Output { get; init; } = OutputMode.Stream;

    /// <summary>
    /// Stop the call, and fail with a quota error, when Claude Code reports a utilization of the subscription's window
    /// (five-hour or seven-day) at or above this fraction. 0 disables the check.
    /// </summary>
    public double QuotaStopUtilization { get; init; } = DefaultQuotaStopUtilization;

    /// <summary>Where the system prompt of the step goes. <see cref="SystemPromptMode.Replace"/> by default.</summary>
    public SystemPromptMode SystemPrompt { get; init; } = SystemPromptMode.Replace;

    /// <summary>Raw extra arguments, appended last. A few flags are refused (see <see cref="ForbiddenExtraFlags"/>).</summary>
    public IReadOnlyList<string> ExtraArgs { get; init; } = [];

    /// <summary>Extra environment variables of the process (never credentials).</summary>
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();

    /// <summary>Names of environment variables of the host that are also passed (beyond the minimal set).</summary>
    public IReadOnlyList<string> PassEnv { get; init; } = [];

    /// <summary>What happens to the framework tools of a request. <see cref="FrameworkToolsPolicy.Warn"/> by default.</summary>
    public FrameworkToolsPolicy FrameworkTools { get; init; } = FrameworkToolsPolicy.Warn;

    /// <summary>How the framework tools reach the model (<see cref="ToolMode"/>); <see cref="ToolMode.Native"/> by default.</summary>
    public ToolMode ToolMode { get; init; } = ToolMode.Native;

    /// <summary>Name of the in-process MCP server of <see cref="ToolMode.InProcess"/>: the model sees its tools as <c>mcp__&lt;name&gt;__&lt;tool&gt;</c>.</summary>
    public string InProcessServerName { get; init; } = DefaultInProcessServerName;

    /// <summary>
    /// <see cref="ToolMode.InProcess"/>: how long a live turn may wait for the framework to come back with the results of the calls it was given before
    /// its process is killed (<see cref="DefaultInProcessIdleTimeoutSeconds"/>). It must be longer than the slowest framework tool.
    /// </summary>
    public TimeSpan InProcessIdleTimeout { get; init; } = TimeSpan.FromSeconds(DefaultInProcessIdleTimeoutSeconds);

    /// <summary><see cref="ToolMode.InProcess"/> or hooks with <c>OutputMode: Json</c>: the control protocol needs the stream, so it is used anyway (the service warns once).</summary>
    public bool OutputForcedToStream { get; init; }

    /// <summary>The request carries Claude Code hooks (<see cref="ClaudeCodeHooks"/> in the conversation's metadata).</summary>
    public bool HasHooks { get; init; }

    /// <summary>
    /// The call streams (<see cref="ClaudeCodeLlmService.InvokeStreamingAsync"/>, a profile with <c>UseStreaming</c>) on <see cref="OutputMode.Stream"/>:
    /// <c>--include-partial-messages</c> is added so the text arrives in pieces. Set by the service, never from the options.
    /// </summary>
    public bool PartialMessages { get; internal set; }

    /// <summary>The call runs on the interactive transport (<c>--input-format stream-json</c>, stdin open): <see cref="ToolMode.InProcess"/> or hooks.</summary>
    public bool Interactive => ToolMode == ToolMode.InProcess || HasHooks;

    /// <summary>The prefix of the in-process tools as the model sees them: <c>mcp__&lt;name&gt;__</c>.</summary>
    public string InProcessToolPrefix => "mcp__" + InProcessServerName + "__";

    /// <summary>With <see cref="ToolMode.InProcess"/>, the names of the framework tools of the request (as the step names them, without prefix); empty otherwise.</summary>
    public IReadOnlyList<string> InProcessToolNames { get; init; } = [];

    /// <summary>
    /// With <see cref="ToolMode.InProcess"/>, write the tool names of the step's system prompt with their prefix (<c>read_source</c> becomes
    /// <c>mcp__aitask__read_source</c>) before Claude Code receives it; on by default. Without it the model tends to call the bare name first, which
    /// Claude Code rejects as an unknown tool (a wasted round trip; measured on 2026-11-16). See <see cref="ClaudeCodeHints.QualifyToolNames"/>.
    /// </summary>
    public bool InProcessQualifyToolNames { get; init; } = true;

    /// <summary>
    /// <see cref="ToolMode.InProcess"/>: the size of result, in characters, that each framework tool declares to Claude Code
    /// (<c>_meta["anthropic/maxResultSizeChars"]</c> in <c>tools/list</c>). 0 (the default): nothing is declared, and Claude
    /// Code saves a result over about 50,000 characters to a file instead of showing it to the model. It caps what it honours at
    /// <see cref="MaxResultSizeCharsCeiling"/>.
    /// </summary>
    public int InProcessMaxResultSizeChars { get; init; }

    /// <summary>With <see cref="ToolMode.Tags"/>, the options of the native tool loop that were set and are ignored (<c>Tools</c>, <c>AllowedTools</c>, <c>McpServers</c>, <c>McpConfig</c>, <c>AddDirs</c>, <c>AllowedCommands</c>, <c>WritableDirs</c>): the service warns once.</summary>
    public IReadOnlyList<string> IgnoredInTagsMode { get; init; } = [];

    /// <summary>
    /// The isolation flag in force for a call without attachments: see <see cref="EffectiveIsolationFor"/>.
    /// </summary>
    public IsolationMode EffectiveIsolation => EffectiveIsolationFor(hasAttachments: false);

    /// <summary>
    /// The isolation flag in force: <see cref="IsolationMode.Auto"/> resolved to <see cref="IsolationMode.Restricted"/> when the call has any Claude Code file tool
    /// (<see cref="FileTools"/>, also the <c>Read</c> that a call with attachments adds), MCP servers, <see cref="AllowedCommands"/> or <see cref="WritableDirs"/>,
    /// and to <see cref="IsolationMode.Safe"/> otherwise (plain text, <see cref="ToolMode.Tags"/>, in-process framework tools without built-in ones).
    /// Measured with 2.1.325 (2026-11-16, <c>docs/claude-code/AISLAMIENTO.md</c>): under <c>--safe-mode</c> the user's own permanent permission rules
    /// still apply (<c>source: user_permanent</c>) and Read, Grep and Glob reach folders outside the working directory and <c>AddDirs</c>; under
    /// <c>--restricted</c> the file tools are confined to them.
    /// </summary>
    public IsolationMode EffectiveIsolationFor(bool hasAttachments) => Isolation != IsolationMode.Auto
        ? Isolation
        : McpServers.Count > 0 || !string.IsNullOrWhiteSpace(McpConfig) || AllowedCommands.Count > 0 || WritableDirs.Count > 0 || HasFileTools(hasAttachments)
            ? IsolationMode.Restricted
            : IsolationMode.Safe;

    /// <summary>The Claude Code built-in tools that read or write files (the rule name, without arguments, compared ignoring case).</summary>
    internal static readonly string[] FileTools = ["Read", "Grep", "Glob", "Write", "Edit", "MultiEdit", "NotebookEdit", "NotebookRead"];

    /// <summary>Whether the call has a built-in file tool: one of <see cref="Tools"/>, or the <c>Read</c> that a call with attachments adds.</summary>
    internal bool HasFileTools(bool hasAttachments) =>
        hasAttachments || Tools.Any(t => FileTools.Contains(t.Split('(', 2)[0].Trim(), StringComparer.OrdinalIgnoreCase));

    /// <summary>Prompt cache requested (<see cref="PromptCacheMode"/>); see <see cref="EffectivePromptCache"/>.</summary>
    public PromptCacheMode PromptCache { get; init; } = PromptCacheMode.Auto;

    /// <summary>
    /// <see cref="PromptCacheMode.Auto"/> resolved: a native call without tools, MCP servers or commands is one model request, so the cache it would
    /// write is never read; anything with a loop (native tools, or <see cref="ToolMode.Tags"/>, whose fixed start and catalog repeat between rounds)
    /// reads it back within minutes.
    /// </summary>
    public PromptCacheMode EffectivePromptCache => PromptCache != PromptCacheMode.Auto
        ? PromptCache
        : ToolMode == ToolMode.Native && Tools.Count == 0 && McpServers.Count == 0 && string.IsNullOrWhiteSpace(McpConfig) && AllowedCommands.Count == 0
            ? PromptCacheMode.Off
            : PromptCacheMode.FiveMinutes;

    /// <summary>
    /// Absolute paths of executables Claude Code may run (forward slashes), each through one rule <c>&lt;Shell&gt;(&lt;path&gt; *)</c>. Measured with
    /// 2.1.325 on Windows: the rule matches the literal command text, so only the absolute path with forward slashes runs; chaining with
    /// <c>&amp;&amp;</c>, redirections and other executables are denied in <c>dontAsk</c>. Built-in read-only commands are not configurable (see the README).
    /// </summary>
    public IReadOnlyList<string> AllowedCommands { get; init; } = [];

    /// <summary>
    /// Absolute folders (forward slashes, validated by <see cref="From"/>) where Claude Code may create and edit text files with its own <c>Write</c> and
    /// <c>Edit</c> tools, and nowhere else. Empty by default: Claude Code writes nothing. Each folder becomes the rule <c>Edit(//&lt;path&gt;/**)</c>
    /// (the <c>Edit</c> rule is the one that governs <c>Write</c> too; a <c>Write(path)</c> rule matches nothing) and an <c>--add-dir</c>;
    /// the call runs with <c>--restricted</c> and <c>dontAsk</c>. See <c>docs/claude-code/ESCRITURA.md</c>.
    /// </summary>
    public IReadOnlyList<string> WritableDirs { get; init; } = [];

    /// <summary>The command tool requested; see <see cref="EffectiveCommandShell"/>.</summary>
    public CommandShellKind CommandShell { get; init; } = CommandShellKind.Auto;

    /// <summary>The tool name of the command shell: <c>PowerShell</c> or <c>Bash</c>.</summary>
    public string EffectiveCommandShell => (CommandShell == CommandShellKind.Auto
        ? OperatingSystem.IsWindows() ? CommandShellKind.PowerShell : CommandShellKind.Bash
        : CommandShell).ToString();

    /// <summary>What a stop for <see cref="MaxTurns"/> does; already <see cref="MaxTurnsPolicy.Fail"/> when the output or tool mode does not allow resuming.</summary>
    public MaxTurnsPolicy OnMaxTurns { get; init; } = MaxTurnsPolicy.Fail;

    /// <summary><see cref="MaxTurnsPolicy.ResumeForAnswer"/> was asked for but does not apply (Json output or Tags mode): the service warns once.</summary>
    public bool OnMaxTurnsIgnored { get; init; }

    /// <summary>The prompt of the resumed run of <see cref="MaxTurnsPolicy.ResumeForAnswer"/>.</summary>
    public string MaxTurnsAnswerPrompt { get; init; } = DefaultMaxTurnsAnswerPrompt;

    /// <summary>Keep the session file a <see cref="MaxTurnsPolicy.ResumeForAnswer"/> call saves; off: it is deleted when the call ends.</summary>
    public bool KeepSessions { get; init; }

    /// <summary>Session per conversation (<see cref="SessionMode"/>); with it no session file is deleted, <see cref="KeepSessions"/> does not apply.</summary>
    public SessionMode Session { get; init; } = SessionMode.None;

    /// <summary>Hours of disuse after which a session created by conversation is deleted (<see cref="DefaultSessionRetentionHours"/>); 0: never.</summary>
    public double SessionRetentionHours { get; init; } = DefaultSessionRetentionHours;

    /// <summary>Whether the profile's MaxTokens goes to Claude Code as <c>CLAUDE_CODE_MAX_OUTPUT_TOKENS</c>. Off: the variable is documented by Claude Code but not checked here.</summary>
    public bool PassMaxTokens { get; init; }

    /// <summary>Folder for the temp files of a call (system prompt, generated MCP config). Null: <c>%TEMP%/aitask-claude-code</c>.</summary>
    public string? TempDirectory { get; init; }

    /// <summary>What happens with the attachments of a message (<see cref="AttachmentsMode"/>); <see cref="AttachmentsMode.Files"/> by default.</summary>
    public AttachmentsMode Attachments { get; init; } = AttachmentsMode.Files;

    /// <summary>Largest attachment (decoded bytes) that is saved for Claude Code; a bigger one fails the call (<c>NotSupported</c>). <see cref="DefaultMaxAttachmentBytes"/> by default.</summary>
    public long MaxAttachmentBytes { get; init; } = DefaultMaxAttachmentBytes;

    /// <summary>Context window reported to the framework.</summary>
    public int ContextTokens { get; init; } = DefaultContextTokens;

    /// <summary>Time limit per attempt. Null (no limit) when the request timeout is zero, negative or above 86,400 seconds.</summary>
    public TimeSpan? Timeout { get; init; } = TimeSpan.FromSeconds(DefaultTimeoutSeconds);

    /// <summary>Maximum number of calls running at once against the same CLI path.</summary>
    public int MaxConcurrentRequests { get; init; } = DefaultMaxConcurrentRequests;

    /// <summary>Total attempts of a call that fails with a retriable error. A timeout is never retried.</summary>
    public int RetryMaxAttempts { get; init; } = DefaultRetryMaxAttempts;

    /// <summary>Delay before the first retry, 5 seconds by default. It doubles after each retry, up to <see cref="RetryMaxDelay"/>.</summary>
    public TimeSpan RetryInitialDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Upper bound of the delay between retries, 60 seconds by default.</summary>
    public TimeSpan RetryMaxDelay { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>After a quota failure, calls fail at once without launching Claude Code for this long.</summary>
    public TimeSpan QuotaCooldown { get; init; } = TimeSpan.FromSeconds(DefaultQuotaCooldownSeconds);

    /// <summary>Writes the prompt to the Trace log. Off by default: a prompt can carry the source code under analysis.</summary>
    public bool TracePrompt { get; init; }

    /// <summary>
    /// Tool names the step's instructions use (key) and what they are called in this session (value), for example
    /// <c>view_file</c> to <c>Read</c> or <c>graph_neighbors</c> to <c>mcp__graph__graph_neighbors</c>. When not empty, a short
    /// paragraph with the equivalences goes at the head of the system prompt (<see cref="ClaudeCodeHints"/>). Nothing is guessed:
    /// the pairs are the configuration's.
    /// </summary>
    public IReadOnlyDictionary<string, string> ToolNameHints { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Path patterns Claude Code must not read or search (permission-rule syntax: an absolute path starts with <c>//</c>, for example
    /// <c>//c/repo/Vuelta.*/**</c> or <c>//c/repo/**/lib/**</c>; relative patterns do not match the folders of <c>AddDirs</c>). Each one becomes
    /// <c>Read(p)</c>, <c>Grep(p)</c> and <c>Glob(p)</c> in <c>--disallowedTools</c>: Read is refused and Grep/Glob leave those paths out of
    /// their results. Checked with 2.1.319 (see the README).
    /// </summary>
    public IReadOnlyList<string> DenyReadPaths { get; init; } = [];

    /// <summary>Tell the model, in the same paragraph as the tool hints, how many model round trips it has (<see cref="MaxTurns"/>) so it writes the answer before the call is cut.</summary>
    public bool TurnBudgetHint { get; init; }

    /// <summary>
    /// Tell the model that the data and excerpts in the request are leads and that it must confirm each finding by opening the code with its
    /// tools (and cite complete paths). Without it a capable model may answer from the excerpts alone and never call a tool (seen with Sonnet
    /// on a code-smells audit: 1 turn, 0 tool calls).
    /// </summary>
    public bool VerifyHint { get; init; }

    /// <summary>Reads the settings of a request. Throws <see cref="ArgumentException"/> with every problem found.</summary>
    public static ClaudeCodeSettings From(LlmRequest request)
    {
        var errors = new List<string>();
        var cli = request.GetOption<string>(CliPathKey);
        if (string.IsNullOrWhiteSpace(cli))
            cli = string.IsNullOrWhiteSpace(request.BaseUrl) ? DefaultCliPath : request.BaseUrl;

        var permission = request.GetOption<string>(PermissionModeKey) is { Length: > 0 } pm ? pm.Trim() : "dontAsk";
        if (!AllowedPermissionModes.Contains(permission, StringComparer.OrdinalIgnoreCase))
            errors.Add($"{PermissionModeKey} '{permission}' is not accepted (allowed: {string.Join(", ", AllowedPermissionModes)}; bypassPermissions never).");

        var extra = List(request, ExtraArgsKey);
        foreach (var arg in extra)
        {
            var flag = arg.Split('=', 2)[0];
            if (ManagedFlags.TryGetValue(flag, out var instead))
                errors.Add($"{ExtraArgsKey} contains '{flag}', which the provider writes itself from its options: {instead}.");
            else if (ForbiddenExtraFlags.Contains(flag, StringComparer.Ordinal))
                errors.Add($"{ExtraArgsKey} contains '{flag}', which the provider does not allow (it breaks isolation, statelessness or the permission floor).");
        }

        var servers = new Dictionary<string, ClaudeCodeMcpServer>(StringComparer.Ordinal);
        if (request.Options.GetValue(McpServersKey, StringComparison.OrdinalIgnoreCase) is JObject raw)
        {
            foreach (var property in raw.Properties())
            {
                var server = property.Value.ToObject<ClaudeCodeMcpServer>() ?? new ClaudeCodeMcpServer();
                if (string.IsNullOrWhiteSpace(server.Command))
                    errors.Add($"{McpServersKey}:{property.Name} has no Command.");
                else if (!IsSafeServerName(property.Name))
                    errors.Add($"{McpServersKey}:{property.Name} is not a valid server name (letters, digits, '-' and '_').");
                servers[property.Name] = server;
            }
        }

        var toolMode = ReadEnum(request, ToolModeKey, ToolMode.Native, errors);
        var inProcessServer = Text(request, InProcessServerNameKey) ?? DefaultInProcessServerName;
        if (toolMode == ToolMode.InProcess)
        {
            if (!IsSafeServerName(inProcessServer))
                errors.Add($"{InProcessServerNameKey} '{inProcessServer}' is not a valid server name (letters, digits, '-' and '_').");
            else if (servers.ContainsKey(inProcessServer))
                errors.Add($"{InProcessServerNameKey} '{inProcessServer}' is also a key of {McpServersKey}: give the in-process server another name.");

            // In process only when there is something to serve; otherwise the native loop of always.
            if (request.Tools is not { Count: > 0 })
                toolMode = ToolMode.Native;
        }

        // In process the framework tools come with their own controls: no built-in tool unless the configuration names them.
        var tools = request.Options.GetValue(ToolsKey, StringComparison.OrdinalIgnoreCase) is null
            ? toolMode == ToolMode.InProcess ? [] : ["Read", "Grep", "Glob"]
            : (IReadOnlyList<string>)List(request, ToolsKey).Where(t => !t.Equals("none", StringComparison.OrdinalIgnoreCase)).ToList();

        var explicitDisallowed = request.Options.GetValue(DisallowedToolsKey, StringComparison.OrdinalIgnoreCase) is not null;
        var disallowed = explicitDisallowed ? List(request, DisallowedToolsKey) : DefaultDisallowedTools;

        var commandShell = ReadEnum(request, CommandShellKey, CommandShellKind.Auto, errors);
        var isolation = ReadEnum(request, IsolationKey, IsolationMode.Auto, errors);
        var commands = List(request, AllowedCommandsKey);
        if (toolMode is ToolMode.Native or ToolMode.InProcess && commands.Count > 0)
        {
            commands = ValidateCommands(commands, errors);
            var shell = new ClaudeCodeSettings { CommandShell = commandShell }.EffectiveCommandShell;
            if (explicitDisallowed)
            {
                if (disallowed.Contains(shell, StringComparer.OrdinalIgnoreCase))
                    errors.Add($"{AllowedCommandsKey} needs the {shell} tool, and {DisallowedToolsKey} denies it: remove {shell} from {DisallowedToolsKey} or drop {AllowedCommandsKey}.");
            }
            else
            {
                // The default denial list names every command tool; the one the commands go through leaves it (its rules stay narrow, see AllowedRules).
                disallowed = [.. disallowed.Where(t => !t.Equals(shell, StringComparison.Ordinal))];
            }

            if (!tools.Contains(shell, StringComparer.Ordinal))
                tools = [.. tools, shell];
        }

        var writableDirs = List(request, WritableDirsKey);
        if (toolMode is ToolMode.Native or ToolMode.InProcess && writableDirs.Count > 0)
        {
            writableDirs = ValidateWritableDirs(writableDirs, errors);
            if (!permission.Equals("dontAsk", StringComparison.OrdinalIgnoreCase))
                errors.Add($"{WritableDirsKey} needs {PermissionModeKey} dontAsk: acceptEdits would also make every folder of {AddDirsKey} writable.");
            if (isolation is IsolationMode.Safe or IsolationMode.None)
                errors.Add($"{WritableDirsKey} needs {IsolationKey} Restricted (or Auto): with {isolation} Claude Code applies the user's own permission rules, which can allow writing anywhere.");
            if (explicitDisallowed)
            {
                foreach (var tool in WriteTools.Where(t => disallowed.Contains(t, StringComparer.OrdinalIgnoreCase)))
                    errors.Add($"{WritableDirsKey} needs the {tool} tool, and {DisallowedToolsKey} denies it: remove {tool} from {DisallowedToolsKey} or drop {WritableDirsKey}.");
            }
            else
            {
                // The default denial list names the file-writing tools; they leave it, and the only permission they get is the narrow rule per folder (see AllowedRules).
                disallowed = [.. disallowed.Where(t => !WriteTools.Contains(t, StringComparer.OrdinalIgnoreCase))];
            }

            // Edit demands that the file was read first, and the folders are readable anyway (they are working directories).
            tools = [.. tools, .. new[] { "Read", "Write", "Edit" }.Where(t => !tools.Contains(t, StringComparer.OrdinalIgnoreCase))];
            // Any writing rule, with or without a path: a broad one (Edit(//c/**)) would make writable every AddDirs folder under it, and the folders the model
            // may write are declared in one place only.
            foreach (var rule in List(request, AllowedToolsKey).Where(IsWriteRule))
                errors.Add($"{AllowedToolsKey} contains '{rule}', a file-writing rule, and it cannot go together with {WritableDirsKey}: declare the writable folders only in {WritableDirsKey}.");

            // A writable folder that holds (or is) a folder meant only to be read, or the working directory, would make that folder writable too.
            var tempRoot = ClaudeCodeSessionIndex.TempRoot(Text(request, TempDirectoryKey));
            var readOnly = new List<(string Path, string What)>();
            readOnly.AddRange(List(request, AddDirsKey).Select(d => (d, AddDirsKey)));
            readOnly.Add((Text(request, WorkingDirectoryKey) is { Length: > 0 } wd ? wd : Path.Combine(tempRoot, "cwd"), WorkingDirectoryKey));
            readOnly.Add((Path.Combine(tempRoot, "attachments"), "the attachments folder"));
            foreach (var writable in writableDirs)
            {
                foreach (var (path, what) in readOnly)
                {
                    if (Contains(writable, path))
                        errors.Add($"{WritableDirsKey}: '{writable}' contains or equals '{path}' ({what}), which would become writable too: write only a subfolder that holds nothing meant to be read-only.");
                }
            }
        }

        // A command tool allowed whole (or with a catch-all pattern) would run anything once AllowedCommands takes it out of the denial list.
        foreach (var rule in List(request, AllowedToolsKey).Where(IsWholeCommandRule))
            errors.Add($"{AllowedToolsKey} contains '{rule}', which allows every command: use {AllowedCommandsKey} for the executables the model may run.");

        var attachments = ReadEnum(request, AttachmentsKey, AttachmentsMode.Files, errors);

        var onMaxTurns = ReadOnMaxTurns(request, errors);
        var cache = ReadPromptCache(request, errors);
        var session = ReadSessionMode(request, errors);
        var output = ReadEnum(request, OutputModeKey, OutputMode.Stream, errors);
        var systemPromptMode = ReadEnum(request, SystemPromptModeKey, SystemPromptMode.Replace, errors);
        var frameworkTools = ReadEnum(request, FrameworkToolsKey, FrameworkToolsPolicy.Warn, errors);
        // The control protocol of the in-process server and of the hooks travels on the stream.
        var hasHooks = ClaudeCodeHooks.From(request) != null;
        var outputForced = (toolMode == ToolMode.InProcess || hasHooks) && output != OutputMode.Stream;
        if (outputForced)
            output = OutputMode.Stream;

        if (errors.Count > 0)
            throw new ArgumentException("Invalid Claude Code settings: " + string.Join(" ", errors));

        // Resuming needs the stream (to see the stop) and a tool loop inside Claude Code (Tags keeps no session and has nothing to resume). In process
        // the turn spans several invocations of the framework, and a second process for the answer would not fit it: left out.
        var onMaxTurnsIgnored = onMaxTurns == MaxTurnsPolicy.ResumeForAnswer && (output != OutputMode.Stream || toolMode is ToolMode.Tags or ToolMode.InProcess);
        if (onMaxTurnsIgnored)
            onMaxTurns = MaxTurnsPolicy.Fail;
        var ignored = new List<string>();
        var mcpConfig = Text(request, McpConfigKey);
        var addDirs = List(request, AddDirsKey);
        var allowedTools = List(request, AllowedToolsKey);
        if (toolMode == ToolMode.Tags)
        {
            // The tools are text: nothing native may run, so nothing that configures the native loop applies.
            if (request.Options.GetValue(ToolsKey, StringComparison.OrdinalIgnoreCase) is not null && tools.Count > 0)
                ignored.Add(ToolsKey);
            if (allowedTools.Count > 0)
                ignored.Add(AllowedToolsKey);
            if (servers.Count > 0)
                ignored.Add(McpServersKey);
            if (!string.IsNullOrWhiteSpace(mcpConfig))
                ignored.Add(McpConfigKey);
            if (addDirs.Count > 0)
                ignored.Add(AddDirsKey);
            if (commands.Count > 0)
                ignored.Add(AllowedCommandsKey);
            if (writableDirs.Count > 0)
                ignored.Add(WritableDirsKey);
            commands = [];
            writableDirs = [];
            tools = [];
            allowedTools = [];
            servers = new Dictionary<string, ClaudeCodeMcpServer>(StringComparer.Ordinal);
            mcpConfig = null;
            addDirs = [];
        }

        return new ClaudeCodeSettings
        {
            ToolMode = toolMode,
            InProcessServerName = inProcessServer,
            InProcessToolNames = toolMode == ToolMode.InProcess ? [.. request.Tools!.Select(t => t.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal)] : [],
            InProcessQualifyToolNames = request.GetOption<bool?>(InProcessQualifyToolNamesKey) ?? true,
            InProcessMaxResultSizeChars = request.GetOption<int?>(InProcessMaxResultSizeCharsKey) is { } size && size > 0 ? size : 0,
            InProcessIdleTimeout = request.GetOption<double?>(InProcessIdleTimeoutSecondsKey) is { } idle && idle > 0
                ? TimeSpan.FromSeconds(idle)
                : TimeSpan.FromSeconds(DefaultInProcessIdleTimeoutSeconds),
            OutputForcedToStream = outputForced,
            HasHooks = hasHooks,
            IgnoredInTagsMode = ignored,
            CliPath = cli.Trim(),
            Model = request.Model,
            AddDirs = addDirs,
            WorkingDirectory = Text(request, WorkingDirectoryKey),
            McpConfig = mcpConfig,
            McpServers = servers,
            Tools = tools,
            AllowedTools = allowedTools,
            DisallowedTools = disallowed,
            PermissionMode = permission,
            PermissionPrompts = request.Options.GetValue(PermissionPromptsKey, StringComparison.OrdinalIgnoreCase) is null
                ? "none"
                : Text(request, PermissionPromptsKey),
            // In process the framework's loop bounds the framework calls: no cap of round trips unless the configuration sets one.
            MaxTurns = request.GetOption<int?>(MaxTurnsKey) is { } turns && turns > 0 ? turns : toolMode == ToolMode.InProcess ? 0 : DefaultMaxTurns,
            MaxBudgetUsd = request.GetOption<decimal?>(MaxBudgetUsdKey) is { } budget && budget > 0 ? budget : null,
            Effort = Text(request, EffortKey),
            Isolation = isolation,
            Output = output,
            QuotaStopUtilization = request.GetOption<double?>(QuotaStopUtilizationKey) is { } qs && qs >= 0 ? qs : DefaultQuotaStopUtilization,
            SystemPrompt = systemPromptMode,
            ExtraArgs = extra,
            Env = request.Options.GetValue(EnvKey, StringComparison.OrdinalIgnoreCase) is JObject env
                ? env.Properties().ToDictionary(p => p.Name, p => p.Value.ToString(), StringComparer.Ordinal)
                : new Dictionary<string, string>(),
            PassEnv = List(request, PassEnvKey),
            FrameworkTools = frameworkTools,
            PassMaxTokens = request.GetOption<bool?>(PassMaxTokensKey) ?? false,
            TempDirectory = Text(request, TempDirectoryKey),
            ContextTokens = request.GetOption<int?>(ContextTokensKey) is { } ctx && ctx > 0 ? ctx : DefaultContextTokens,
            Timeout = request.RequestTimeoutSeconds switch
            {
                null => TimeSpan.FromSeconds(DefaultTimeoutSeconds),
                <= 0 => null,
                > 86_400 => null,
                { } s => TimeSpan.FromSeconds(s)
            },
            MaxConcurrentRequests = request.GetOption<int?>(MaxConcurrentRequestsKey) is { } mc && mc > 0 ? mc : DefaultMaxConcurrentRequests,
            RetryMaxAttempts = request.GetOption<int?>(RetryMaxAttemptsKey) is { } ra && ra > 0 ? ra : DefaultRetryMaxAttempts,
            RetryInitialDelay = request.GetOption<double?>(RetryInitialDelaySecondsKey) is { } id && id > 0 ? TimeSpan.FromSeconds(id) : TimeSpan.FromSeconds(5),
            RetryMaxDelay = request.GetOption<double?>(RetryMaxDelaySecondsKey) is { } md && md > 0 ? TimeSpan.FromSeconds(md) : TimeSpan.FromSeconds(60),
            QuotaCooldown = request.GetOption<double?>(QuotaCooldownSecondsKey) is { } qc && qc >= 0 ? TimeSpan.FromSeconds(qc) : TimeSpan.FromSeconds(DefaultQuotaCooldownSeconds),
            TracePrompt = request.GetOption<bool?>(TracePromptKey) ?? false,
            ToolNameHints = request.Options.GetValue(ToolNameHintsKey, StringComparison.OrdinalIgnoreCase) is JObject hints
                ? hints.Properties().Where(p => !string.IsNullOrWhiteSpace(p.Value.ToString())).ToDictionary(p => p.Name, p => p.Value.ToString(), StringComparer.Ordinal)
                : new Dictionary<string, string>(),
            DenyReadPaths = List(request, DenyReadPathsKey),
            TurnBudgetHint = request.GetOption<bool?>(TurnBudgetHintKey) ?? false,
            VerifyHint = request.GetOption<bool?>(VerifyHintKey) ?? false,
            PromptCache = cache,
            AllowedCommands = commands,
            WritableDirs = writableDirs,
            CommandShell = commandShell,
            OnMaxTurns = onMaxTurns,
            OnMaxTurnsIgnored = onMaxTurnsIgnored,
            MaxTurnsAnswerPrompt = Text(request, MaxTurnsAnswerPromptKey) ?? DefaultMaxTurnsAnswerPrompt,
            KeepSessions = request.GetOption<bool?>(KeepSessionsKey) ?? false,
            Session = session,
            SessionRetentionHours = request.GetOption<double?>(SessionRetentionHoursKey) is { } srh && srh >= 0 ? srh : DefaultSessionRetentionHours,
            Attachments = attachments,
            MaxAttachmentBytes = request.GetOption<long?>(MaxAttachmentBytesKey) is { } mab && mab > 0 ? mab : DefaultMaxAttachmentBytes
        };
    }

    /// <summary>
    /// Each command must be an absolute path to an existing executable that is not a script (its arguments would go through another interpreter),
    /// written with forward slashes: the permission rule matches the literal command text and only that form matched (2.1.325).
    /// </summary>
    private static List<string> ValidateCommands(List<string> commands, List<string> errors)
    {
        var normalized = new List<string>();
        foreach (var raw in commands)
        {
            var path = raw.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(path))
                errors.Add($"{AllowedCommandsKey}: '{raw}' is not an absolute path.");
            else if (!File.Exists(path))
                errors.Add($"{AllowedCommandsKey}: '{raw}' does not exist.");
            else if (ClaudeCodeExecutable.IsScript(path))
                errors.Add($"{AllowedCommandsKey}: '{raw}' is a script; name the executable itself.");
            else if (path.IndexOfAny([',', '(', ')', '*']) >= 0)
                errors.Add($"{AllowedCommandsKey}: '{raw}' contains ',', '(', ')' or '*', which break the permission rule list.");
            else if (path.Any(char.IsWhiteSpace))
                errors.Add($"{AllowedCommandsKey}: '{raw}' contains spaces: the shell needs the path quoted, the quoted text does not match the rule '<path> *', and that was not measured. Move the executable to a path without spaces.");
            else
                normalized.Add(Path.GetFullPath(path).Replace('\\', '/'));
        }

        return [.. normalized.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The built-in tools that write text files, which <see cref="WritableDirs"/> turns on (<c>NotebookEdit</c> stays denied).</summary>
    internal static readonly string[] WriteTools = ["Write", "Edit"];

    /// <summary>
    /// Each folder must be an absolute, existing, local directory that is not a drive or filesystem root, written without characters that break a permission
    /// rule or the comma-separated flag (<c>, ( ) * ? [ ] { } ! #</c>, quotes, spaces: spaces were not measured). A folder that is itself a link is replaced by
    /// its target. The result is normalized to forward slashes (<c>..</c> and repeated separators resolved).
    /// </summary>
    private static List<string> ValidateWritableDirs(List<string> dirs, List<string> errors)
    {
        var normalized = new List<string>();
        foreach (var raw in dirs)
        {
            var path = raw.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            {
                errors.Add($"{WritableDirsKey}: '{raw}' is not an absolute local path (network paths are not accepted).");
                continue;
            }

            var full = Path.GetFullPath(path);
            if (!Directory.Exists(full))
            {
                errors.Add($"{WritableDirsKey}: '{raw}' is not an existing directory.");
                continue;
            }

            // A drive or filesystem root cannot be a link (and asking for its target throws): it is checked below as it is.
            if (!string.Equals(Path.GetPathRoot(full), full, StringComparison.OrdinalIgnoreCase)
                && new DirectoryInfo(full).ResolveLinkTarget(returnFinalTarget: true) is { } target)
                full = target.FullName;
            var forward = full.Replace('\\', '/').TrimEnd('/');
            var root = (Path.GetPathRoot(full) ?? "").Replace('\\', '/').TrimEnd('/');
            if (forward.Length == 0 || string.Equals(root, forward, StringComparison.OrdinalIgnoreCase))
                errors.Add($"{WritableDirsKey}: '{raw}' is a drive or filesystem root, too broad to be writable.");
            else if (forward.IndexOfAny([',', '(', ')', '*', '?', '[', ']', '{', '}', '!', '#', '"', '\'', '`']) >= 0 || forward.Any(char.IsWhiteSpace))
                errors.Add($"{WritableDirsKey}: '{raw}' contains spaces or characters that break the permission rule (comma, parentheses, * ? [ ] braces, ! #, quotes); spaces were not measured. Use a folder without them.");
            else
                normalized.Add(forward);
        }

        return [.. normalized.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>A rule of a file-writing tool (<c>Write</c>, <c>Edit</c>, <c>NotebookEdit</c>, <c>MultiEdit</c>), whole or with any pattern.</summary>
    internal static bool IsWriteRule(string rule)
    {
        var open = rule.IndexOf('(');
        var name = (open < 0 ? rule : rule[..open]).Trim();
        return new[] { "Write", "Edit", "NotebookEdit", "MultiEdit" }.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Whether <paramref name="outer"/> is <paramref name="inner"/> or holds it: full paths, no case distinction (Windows), a trailing separator so <c>c:/a</c> does not hold <c>c:/ab</c>.</summary>
    private static bool Contains(string outer, string inner)
    {
        static string Norm(string p) => Path.GetFullPath(p.Trim().Trim('"')).Replace('\\', '/').TrimEnd('/') + "/";
        return Norm(inner).StartsWith(Norm(outer), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A command tool by its bare name, or with an empty or catch-all pattern (<c>Bash(*)</c>, <c>PowerShell( * )</c>).</summary>
    internal static bool IsWholeCommandRule(string rule)
    {
        var open = rule.IndexOf('(');
        var name = (open < 0 ? rule : rule[..open]).Trim();
        if (!ClaudeCodeCommand.CommandTools.Contains(name, StringComparer.OrdinalIgnoreCase))
            return false;
        if (open < 0)
            return true;
        var pattern = rule[(open + 1)..].TrimEnd().TrimEnd(')').Trim();
        return pattern.Length == 0 || pattern.Trim('*', ':', ' ').Length == 0;
    }

    private static MaxTurnsPolicy ReadOnMaxTurns(LlmRequest request, List<string> errors)
    {
        return ReadEnum(request, OnMaxTurnsKey, MaxTurnsPolicy.Fail, errors);
    }

    private static SessionMode ReadSessionMode(LlmRequest request, List<string> errors)
    {
        return ReadEnum(request, SessionModeKey, SessionMode.None, errors);
    }

    private static PromptCacheMode ReadPromptCache(LlmRequest request, List<string> errors)
    {
        var text = Text(request, PromptCacheKey);
        switch (text?.ToLowerInvariant())
        {
            case null:
                return PromptCacheMode.Auto;
            case "5m":
                return PromptCacheMode.FiveMinutes;
            case "1h":
                return PromptCacheMode.OneHour;
        }

        if (TryParseName<PromptCacheMode>(text, out var mode))
            return mode;
        errors.Add($"{PromptCacheKey} '{text}' is not one of {string.Join(", ", Enum.GetNames<PromptCacheMode>())}, 5m or 1h.");
        return PromptCacheMode.Auto;
    }

    /// <summary>
    /// An enum option: absent is <paramref name="fallback"/>; otherwise it must be one of the names of <typeparamref name="T"/> (case ignored), or it is a configuration
    /// error. Not <see cref="Enum.TryParse{TEnum}(string, bool, out TEnum)"/> alone: it also takes numbers (<c>"7"</c>, a value with no member, which for
    /// <see cref="IsolationMode"/> would launch the call with no isolation flag) and comma lists (<c>"Safe,Restricted"</c> is 3, <see cref="IsolationMode.None"/>).
    /// </summary>
    internal static T ReadEnum<T>(LlmRequest request, string key, T fallback, List<string> errors) where T : struct, Enum
    {
        var text = Text(request, key);
        if (text == null)
            return fallback;
        if (TryParseName<T>(text, out var value))
            return value;
        errors.Add($"{key} '{text}' is not one of {string.Join(", ", Enum.GetNames<T>())}.");
        return fallback;
    }

    private static bool TryParseName<T>(string text, out T value) where T : struct, Enum
    {
        value = default;
        return Enum.GetNames<T>().FirstOrDefault(n => n.Equals(text, StringComparison.OrdinalIgnoreCase)) is { } name
            && Enum.TryParse(name, out value);
    }

    internal static bool IsSafeServerName(string name) =>
        name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static string? Text(LlmRequest request, string key) =>
        request.Options.GetValue(key, StringComparison.OrdinalIgnoreCase) is { Type: not JTokenType.Null } token
        && token.ToString() is { Length: > 0 } text && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;

    /// <summary>A list option written as a JSON array or as a comma/space separated string.</summary>
    internal static List<string> List(LlmRequest request, string key)
    {
        var token = request.Options.GetValue(key, StringComparison.OrdinalIgnoreCase);
        return token switch
        {
            null => [],
            JArray array => [.. array.Select(t => t.ToString()).Where(s => !string.IsNullOrWhiteSpace(s))],
            _ => SplitList(token.ToString())
        };
    }

    /// <summary>Commas separate; spaces too, unless the text has a comma or a rule with parentheses (<c>Bash(git *)</c>).</summary>
    internal static List<string> SplitList(string text)
    {
        var separators = text.Contains(',') || text.Contains('(') ? new[] { ',' } : [',', ' '];
        return [.. text.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }
}
