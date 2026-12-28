using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Models;
using NJsonSchema;
using static AITaskAgent.ClaudeCode.ClaudeCodeSettings;

namespace AITaskAgent.ClaudeCode;

/// <summary>
/// The properties of a <c>claude-code</c> provider as a schema (<see cref="LlmProviderSchema"/>): exactly the options
/// <see cref="ClaudeCodeSettings.From"/> reads, with the defaults that method applies. A default that depends on
/// another option is left out of <c>default</c> and explained in the description.
/// </summary>
/// <remarks>
/// Scopes: an option read for each call may also be changed by a step (through its <c>configureRequest</c> hook); the
/// ones that configure state shared between calls (the executable and its gate, the quota cool-down, the session
/// store, the temp folder, the context window kept per model) stop at the profile.
/// </remarks>
internal static class ClaudeCodeProviderSchema
{
    private const string ListNote = " A JSON array, or a comma separated string. A profile's list is added to the provider's, not replaced.";

    /// <summary>
    /// What a profile's <c>Model</c> can be: the aliases of the Claude Code program, each resolved by the installed program to
    /// the latest model of that family the user's login may use. A full model id is also accepted; it is typed by hand.
    /// </summary>
    public static IReadOnlyList<LlmModelInfo> Models { get; } =
    [
        new("haiku", "Claude Haiku (alias: latest)"),
        new("opus", "Claude Opus (alias: latest)"),
        new("sonnet", "Claude Sonnet (alias: latest)")
    ];

    public static JsonSchema Build()
    {
        IReadOnlyList<string> call = LlmProviderSchema.AllScopes;
        IReadOnlyList<string> shared = LlmProviderSchema.ProviderAndProfile;

        JsonSchema schema = LlmProviderSchema.Create(
                "Claude Code used as a program (claude -p): no endpoint and no API key, the login of the installed program is used. " +
                "Any Inference.Options key not listed here is ignored.",
                additionalOptions: false)
            .WithTitle("Claude Code (CLI)")
            .AddBaseUrl(
                "Path of the claude executable (not a URL). A bare name is looked up in PATH; scripts are refused.",
                required: false, defaultValue: DefaultCliPath)
            .AddInference(nameof(LlmInferenceSettings.RequestTimeoutSeconds), DefaultTimeoutSeconds,
                "Per-attempt limit, in seconds, of a call; 0 or less, or more than 86400: no limit.")
            .AddInference(nameof(LlmInferenceSettings.MaxTokens),
                description: $"Only with {PassMaxTokensKey}: passed to Claude Code as CLAUDE_CODE_MAX_OUTPUT_TOKENS.")
            .AddInference(nameof(LlmInferenceSettings.UseStreaming))
            .AddInference(nameof(LlmInferenceSettings.JsonSupport),
                description: "On: a step's result schema goes to the service, which writes it as an instruction at the end of the system prompt. Off: the framework writes it into the system prompt.");

        // The executable and the transport.
        schema.AddOption(CliPathKey, JsonObjectType.String,
            "Path of the claude executable; it wins over BaseUrl. Absent: BaseUrl, else 'claude' looked up in PATH.", shared);
        schema.AddOption(OutputModeKey, JsonObjectType.String,
            "Stream (stream-json: the service watches the call while it runs) or Json (only the final result). ToolMode InProcess and hooks always use Stream.",
            call, nameof(OutputMode.Stream), Enum.GetNames<OutputMode>());
        schema.AddOption(SystemPromptModeKey, JsonObjectType.String,
            "Where the step's system prompt goes: Replace (instead of Claude Code's own), Append (after it) or InPrompt (first block of the prompt).",
            call, nameof(SystemPromptMode.Replace), Enum.GetNames<SystemPromptMode>());
        schema.AddOption(WorkingDirectoryKey, JsonObjectType.String,
            "Working directory of the process. Absent: an empty folder under the temp directory, so no project CLAUDE.md is loaded.", call);
        schema.AddOption(TempDirectoryKey, JsonObjectType.String,
            "Folder of the temp files of the calls (system prompt, generated MCP config, attachments, session index). Absent: aitask-claude-code under the system temp folder.", shared);
        schema.AddOption(ExtraArgsKey, JsonObjectType.Array,
            "Raw extra arguments, appended last. The flags the provider writes itself and the ones that break isolation are refused." + ListNote, call);
        schema.AddOption(EnvKey, JsonObjectType.Object, "Extra environment variables of the process (name: value). Never credentials.", call)
            .AdditionalPropertiesSchema = new JsonSchema { Type = JsonObjectType.String };
        schema.AddOption(PassEnvKey, JsonObjectType.Array,
            "Names of environment variables of the host that are also passed to the process." + ListNote, call);
        schema.AddOption(PassMaxTokensKey, JsonObjectType.Boolean, "Pass the profile's MaxTokens as CLAUDE_CODE_MAX_OUTPUT_TOKENS.", call, false);
        schema.AddOption(TracePromptKey, JsonObjectType.Boolean, "Write the prompt to the Trace log (it can carry the source code under analysis).", call, false);

        // Tools.
        schema.AddOption(ToolModeKey, JsonObjectType.String,
            "How the framework tools of a step reach the model: Native (Claude Code runs its own tool loop; the framework tools are not callable), " +
            "Tags (text tags run by the framework's loop) or InProcess (native tools served from this process).",
            call, nameof(ToolMode.Native), Enum.GetNames<ToolMode>());
        schema.AddOption(FrameworkToolsKey, JsonObjectType.String,
            "What happens with a step's framework tools in ToolMode Native: Warn (ignored with a warning), Ignore or Reject (the call fails).",
            call, nameof(FrameworkToolsPolicy.Warn), Enum.GetNames<FrameworkToolsPolicy>());
        schema.AddOption(ToolsKey, JsonObjectType.Array,
            "Built-in tools Claude Code offers (--tools). Absent: Read, Grep, Glob (none in ToolMode InProcess). No tool at all is written \"\" or \"none\", " +
            "because an empty array does not survive the configuration." + ListNote, call);
        schema.AddOption(AllowedToolsKey, JsonObjectType.Array,
            "Extra permission rules to allow (--allowedTools). A whole command tool is refused, and with WritableDirs any file-writing rule." + ListNote, call);
        schema.AddOption(DisallowedToolsKey, JsonObjectType.Array,
            "Tools denied (--disallowedTools). From the default list, the command shell leaves with AllowedCommands, and Write and Edit with WritableDirs." + ListNote,
            call, DefaultDisallowedTools.ToArray());
        schema.AddOption(DenyReadPathsKey, JsonObjectType.Array,
            "Path patterns Claude Code must not read or search (permission-rule syntax; an absolute path starts with //)." + ListNote, call);
        schema.AddOption(AddDirsKey, JsonObjectType.Array,
            "Directories Claude Code may read besides its working directory (--add-dir)." + ListNote, call);
        schema.AddOption(WritableDirsKey, JsonObjectType.Array,
            "Absolute folders where Claude Code may create and edit files with Write and Edit. Needs PermissionMode dontAsk and Isolation Auto or Restricted. Ignored in ToolMode Tags." + ListNote, call);
        schema.AddOption(AllowedCommandsKey, JsonObjectType.Array,
            "Absolute paths of executables Claude Code may run, each through one narrow rule of the command shell. Ignored in ToolMode Tags." + ListNote, call);
        schema.AddOption(CommandShellKey, JsonObjectType.String,
            "The command tool AllowedCommands go through. Auto: PowerShell on Windows, Bash elsewhere.",
            call, nameof(CommandShellKind.Auto), Enum.GetNames<CommandShellKind>());
        JsonSchemaProperty servers = schema.AddOption(McpServersKey, JsonObjectType.Object,
            "MCP servers (stdio) Claude Code starts for the call, by name (letters, digits, '-' and '_'). Ignored in ToolMode Tags.", call);
        servers.AdditionalPropertiesSchema = McpServerSchema();
        schema.AddOption(McpConfigKey, JsonObjectType.String, "A ready MCP config file (--mcp-config); combined with McpServers. Ignored in ToolMode Tags.", call);
        schema.AddOption(InProcessServerNameKey, JsonObjectType.String,
            "ToolMode InProcess: name of the in-process MCP server (letters, digits, '-' and '_'; not a key of McpServers). The model sees its tools as mcp__<name>__<tool>.",
            call, DefaultInProcessServerName);
        schema.AddOption(InProcessIdleTimeoutSecondsKey, JsonObjectType.Number,
            "ToolMode InProcess: seconds a live turn waits for the framework to come back with tool results before its process is killed; 0 or less: the default.",
            call, DefaultInProcessIdleTimeoutSeconds);
        schema.AddOption(InProcessQualifyToolNamesKey, JsonObjectType.Boolean,
            "ToolMode InProcess: write the tool names of the step's system prompt with their mcp__<name>__ prefix.", call, true);
        schema.AddOption(InProcessMaxResultSizeCharsKey, JsonObjectType.Integer,
            "ToolMode InProcess: characters of a framework tool's result that Claude Code shows to the model; over about 50000 it saves the result to a file " +
            $"instead. 0 or less: Claude Code's own limit. Claude Code caps it at {MaxResultSizeCharsCeiling}.", call, 0);
        schema.AddOption(ToolNameHintsKey, JsonObjectType.Object,
            "Tool names the step's instructions use (key) and what they are called in this session (value); written as a table at the head of the system prompt.", call)
            .AdditionalPropertiesSchema = new JsonSchema { Type = JsonObjectType.String };
        schema.AddOption(VerifyHintKey, JsonObjectType.Boolean,
            "Tell the model that the excerpts in the request are leads it must confirm by opening the code with its tools.", call, false);
        schema.AddOption(TurnBudgetHintKey, JsonObjectType.Boolean,
            "Tell the model how many round trips it has (MaxTurns), so it writes the answer before the call is cut.", call, false);

        // Permissions and isolation.
        schema.AddOption(PermissionModeKey, JsonObjectType.String,
            "--permission-mode; dontAsk denies whatever no rule allows. bypassPermissions is never accepted; WritableDirs needs dontAsk.",
            call, "dontAsk", AllowedPermissionModes);
        schema.AddOption(PermissionPromptsKey, JsonObjectType.String,
            "--permission-prompts; 'none': nobody answers prompts, so anything that would prompt is denied. Empty: the flag is omitted.", call, "none");
        schema.AddOption(IsolationKey, JsonObjectType.String,
            "How much of the user's own Claude Code setup the call may load: Auto (Restricted when the call has file tools, MCP servers, commands or writable folders; Safe otherwise), " +
            "Safe (--safe-mode), Restricted (--restricted) or None (not recommended).",
            call, nameof(IsolationMode.Auto), Enum.GetNames<IsolationMode>());

        // Limits of a call.
        schema.AddOption(MaxTurnsKey, JsonObjectType.Integer,
            $"Cap of the tool loop inside one call, in model round trips. Absent, 0 or less: {DefaultMaxTurns} (no cap in ToolMode InProcess).", call);
        schema.AddOption(OnMaxTurnsKey, JsonObjectType.String,
            "What a stop for MaxTurns does: Fail, or ResumeForAnswer (one resumed run asks for the answer; only with OutputMode Stream and ToolMode Native).",
            call, nameof(MaxTurnsPolicy.Fail), Enum.GetNames<MaxTurnsPolicy>());
        schema.AddOption(MaxTurnsAnswerPromptKey, JsonObjectType.String, "The prompt of the resumed run of ResumeForAnswer.", call, DefaultMaxTurnsAnswerPrompt);
        schema.AddOption(MaxBudgetUsdKey, JsonObjectType.Number, "--max-budget-usd per call (list price). Absent, 0 or less: no cap.", call);
        schema.AddOption(EffortKey, JsonObjectType.String, "--effort (low, medium, high, xhigh, max). Absent: the program's default.", call);
        schema.MarkReasoning(EffortKey, EffortLevels, closed: true);
        schema.AddOption(PromptCacheKey, JsonObjectType.String,
            "Prompt cache of the call: Auto (Off for a call that is one model request, FiveMinutes otherwise), Default (the program's own), Off, FiveMinutes or OneHour. Also written 5m and 1h.",
            call, nameof(PromptCacheMode.Auto), [.. Enum.GetNames<PromptCacheMode>(), "5m", "1h"]);
        schema.AddOption(AttachmentsKey, JsonObjectType.String,
            "What happens with the attachments of a message: Files (saved as temp files Claude Code reads with its Read tool) or Reject (the call fails).",
            call, nameof(AttachmentsMode.Files), Enum.GetNames<AttachmentsMode>());
        schema.AddOption(MaxAttachmentBytesKey, JsonObjectType.Integer,
            "Largest attachment (decoded bytes) saved for Claude Code; a bigger one fails the call. 0 or less: the default.", call, DefaultMaxAttachmentBytes);
        schema.AddOption(QuotaStopUtilizationKey, JsonObjectType.Number,
            "Stop the call with a quota error when Claude Code reports a utilization of the subscription's window at or above this fraction; 0 disables the check.",
            call, DefaultQuotaStopUtilization);
        schema.AddOption(RetryMaxAttemptsKey, JsonObjectType.Integer, "Attempts per call, the first one included; only retriable failures are retried.", call, DefaultRetryMaxAttempts);
        schema.AddOption(RetryInitialDelaySecondsKey, JsonObjectType.Number, "Seconds of the first wait between attempts; it doubles each time.", call, 5d);
        schema.AddOption(RetryMaxDelaySecondsKey, JsonObjectType.Number, "Ceiling, in seconds, of the wait between attempts.", call, 60d);

        // State shared between calls.
        schema.AddOption(MaxConcurrentRequestsKey, JsonObjectType.Integer,
            "Processes running at once per executable. The gate is shared by every profile on the same executable, and the value of the first call that creates it wins.",
            shared, DefaultMaxConcurrentRequests);
        schema.AddOption(QuotaCooldownSecondsKey, JsonObjectType.Number,
            "After a quota failure, seconds during which calls fail at once without launching Claude Code; 0: no cool-down.", shared, (double)DefaultQuotaCooldownSeconds);
        schema.AddOption(ContextTokensKey, JsonObjectType.Integer,
            "Context window reported to the framework for the profile's model once a call has been made.", shared, DefaultContextTokens);
        schema.AddOption(SessionModeKey, JsonObjectType.String,
            "None (no session: every call carries the whole history) or Conversation (one Claude Code session per conversation, resumed with only the new messages).",
            shared, nameof(SessionMode.None), Enum.GetNames<SessionMode>());
        schema.AddOption(SessionRetentionHoursKey, JsonObjectType.Number,
            "Hours of disuse after which a session created by conversation is deleted; 0: never.", shared, DefaultSessionRetentionHours);
        schema.AddOption(KeepSessionsKey, JsonObjectType.Boolean,
            "Keep the session file a ResumeForAnswer call saves (off: deleted when the call ends). Does not apply with SessionMode Conversation.", shared, false);

        return schema;
    }

    private static JsonSchema McpServerSchema()
    {
        JsonSchema server = new() { Type = JsonObjectType.Object };
        server.Properties[nameof(ClaudeCodeMcpServer.Command)] = new JsonSchemaProperty { Type = JsonObjectType.String, Description = "Executable to launch." };
        server.Properties[nameof(ClaudeCodeMcpServer.Args)] = new JsonSchemaProperty
        {
            Type = JsonObjectType.Array,
            Item = new JsonSchema { Type = JsonObjectType.String },
            Description = "Arguments of the executable."
        };
        server.Properties[nameof(ClaudeCodeMcpServer.Env)] = new JsonSchemaProperty
        {
            Type = JsonObjectType.Object,
            AdditionalPropertiesSchema = new JsonSchema { Type = JsonObjectType.String },
            Description = "Extra environment of the server process. Never credentials."
        };
        server.RequiredProperties.Add(nameof(ClaudeCodeMcpServer.Command));
        return server;
    }
}
