using Microsoft.Extensions.Configuration;
using System.Net;

namespace OddAgent.Host;

/// <summary>
/// What the host reads from <c>appsettings.json</c> (section <c>OddHost</c>) and from the environment variables <c>ODD_HOST_*</c>
/// (<c>ODD_HOST_RepoRoot</c>, <c>ODD_HOST_HostApiKey</c>...; <c>__</c> separates nested keys). Empty text means "not set".
/// </summary>
public sealed class OddHostOptions
{
    /// <summary>Name of the configuration section.</summary>
    public const string SectionName = "OddHost";

    /// <summary>Prefix of the environment variables.</summary>
    public const string EnvPrefix = "ODD_HOST_";

    /// <summary>The repository the agent works on. Required; fixed by the operator, never by a client.</summary>
    public string? RepoRoot { get; set; }

    /// <summary>The documents repository (<c>&lt;DocsRoot&gt;/odd</c> is the memory); defaults to <c>&lt;RepoRoot&gt;/docs</c>.</summary>
    public string? DocsRoot { get; set; }

    /// <summary><c>odd.settings.json</c> (provider, models per role, cost cap). Relative paths are resolved against the content root. The file must exist.</summary>
    public string? SettingsFile { get; set; } = "odd.settings.json";

    /// <summary>JSON file of the persistent allow list of command names; defaults to <c>odd.allowlist.json</c> next to the settings file. Starts as <c>dotnet</c> and <c>git</c>.</summary>
    public string? AllowListFile { get; set; }

    /// <summary>Folder where conversations and suspended contexts are saved (JSON) to survive a restart. Not set: everything lives in memory.</summary>
    public string? PersistenceDir { get; set; }

    /// <summary>When set, <c>/turn</c> and <c>/events</c> require it as <c>X-Api-Key</c> or <c>Authorization: Bearer</c>.</summary>
    public string? HostApiKey { get; set; }

    /// <summary>Conversations kept at once (a new one over the limit gets 503 until others expire).</summary>
    public int MaxConversations { get; set; } = 200;

    /// <summary>Minutes of inactivity after which a conversation (and its files) is dropped.</summary>
    public int ConversationTtlMinutes { get; set; } = 720;

    /// <summary>Events kept per conversation for <c>Last-Event-ID</c> replays (the oldest are dropped).</summary>
    public int MaxEventBuffer { get; set; } = 1000;

    /// <summary>Maximum characters of a <c>message</c>.</summary>
    public int MaxMessageChars { get; set; } = 20_000;

    /// <summary>Maximum characters of any free text in an SSE event (LLM output, tool output, errors); the rest is cut with an ellipsis.</summary>
    public int EventTextMaxChars { get; set; } = 500;

    /// <summary>Cost cap of a whole conversation in USD: 0 means the same as <c>maxCostUsd</c> of the settings (the per-turn cap), a negative value means none.</summary>
    public decimal MaxConversationCostUsd { get; set; }

    /// <summary>Maximum minutes a single turn may run before it is cancelled.</summary>
    public int TurnTimeoutMinutes { get; set; } = 30;

    /// <summary>Seconds of silence after which the SSE stream sends a keep-alive comment.</summary>
    public int KeepAliveSeconds { get; set; } = 15;

    /// <summary>
    /// <c>Host</c> header values the host answers to (DNS-rebinding guard); <c>host</c> or <c>host:port</c>, <c>*</c> for any. Not set: <c>localhost</c>,
    /// <c>127.0.0.1</c> and <c>[::1]</c> (on the ports the host listens on) when it listens on loopback only, and any host when it listens beyond
    /// loopback (which already requires <see cref="HostApiKey"/>).
    /// </summary>
    public string[]? AllowedHosts { get; set; }

    /// <summary>Turns running at once in the whole host (one repository: two <c>dotnet test</c> on the same tree would step on each other). Default 1.</summary>
    public int MaxConcurrentTurns { get; set; } = 1;

    /// <summary>Seconds a turn waits for a free slot before it gets 429 <c>host_busy</c>.</summary>
    public int TurnQueueSeconds { get; set; } = 120;

    /// <summary>Cost cap of the whole host per UTC day in USD; 0 means none. Persisted in <see cref="PersistenceDir"/> when set.</summary>
    public decimal MaxGlobalCostUsd { get; set; }

    /// <summary>Largest request body in bytes (413 above it). Default 256 KB.</summary>
    public long MaxRequestBodyBytes { get; set; } = 262_144;
}

/// <summary>The options after validation, with every path absolute.</summary>
public sealed record ResolvedHostOptions
{
    /// <summary>The repository the agent works on (absolute).</summary>
    public required string RepoRoot { get; init; }

    /// <summary>The documents repository (absolute).</summary>
    public required string DocsRoot { get; init; }

    /// <summary>The settings file (absolute, exists).</summary>
    public required string SettingsFile { get; init; }

    /// <summary>The allow list file (absolute; may not exist yet).</summary>
    public required string AllowListFile { get; init; }

    /// <summary>Folder of the persisted state; null keeps everything in memory.</summary>
    public string? PersistenceDir { get; init; }

    /// <summary>The key clients must present; null means no authentication.</summary>
    public string? HostApiKey { get; init; }

    /// <summary>Maximum conversations.</summary>
    public int MaxConversations { get; init; }

    /// <summary>Inactivity after which a conversation expires.</summary>
    public TimeSpan ConversationTtl { get; init; }

    /// <summary>Events kept per conversation.</summary>
    public int MaxEventBuffer { get; init; }

    /// <summary>Maximum characters of a message.</summary>
    public int MaxMessageChars { get; init; }

    /// <summary>Maximum characters of free text in an event.</summary>
    public int EventTextMaxChars { get; init; }

    /// <summary>Raw cap of the conversation in USD (0 = same as the turn cap, negative = none); see <see cref="OddHostOptions.MaxConversationCostUsd"/>.</summary>
    public decimal MaxConversationCostUsd { get; init; }

    /// <summary>Maximum duration of a turn.</summary>
    public TimeSpan TurnTimeout { get; init; }

    /// <summary>Silence after which the SSE stream sends a keep-alive.</summary>
    public TimeSpan KeepAlive { get; init; }

    /// <summary>Accepted <c>Host</c> header values (see <see cref="OddHostOptions.AllowedHosts"/>); <c>*</c> accepts any.</summary>
    public IReadOnlyList<string> AllowedHosts { get; init; } = ["localhost", "127.0.0.1", "[::1]"];

    /// <summary>Ports the host listens on; the default loopback names are only accepted on them (empty: any port).</summary>
    public IReadOnlyList<int> ListeningPorts { get; init; } = [];

    /// <summary>Turns at once.</summary>
    public int MaxConcurrentTurns { get; init; } = 1;

    /// <summary>Wait for a free turn slot.</summary>
    public TimeSpan TurnQueue { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>Daily cost cap of the host in USD; 0 none.</summary>
    public decimal MaxGlobalCostUsd { get; init; }

    /// <summary>Largest request body in bytes.</summary>
    public long MaxRequestBodyBytes { get; init; } = 262_144;
}

/// <summary>Validation of the host's configuration, with messages meant for whoever edits it.</summary>
public static class HostConfig
{
    /// <summary>Shortest <c>HostApiKey</c> accepted.</summary>
    public const int MinApiKeyLength = 16;

    private static int PortOf(string url)
    {
        string text = url.Contains("://", StringComparison.Ordinal) ? url : "http://" + url;
        try
        {
            return new Uri(text.Replace("://*", "://wildcard", StringComparison.Ordinal).Replace("://+", "://wildcard", StringComparison.Ordinal)).Port;
        }
        catch (UriFormatException)
        {
            return 0;
        }
    }

    /// <summary>
    /// True when a request's <c>Host</c> header (<paramref name="host"/>, <paramref name="port"/> null when absent) is one the host answers to.
    /// The default loopback names must also be on a port the host listens on (any port when none is known).
    /// </summary>
    public static bool IsHostAllowed(string? host, int? port, ResolvedHostOptions options)
    {
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        foreach (string entry in options.AllowedHosts)
        {
            if (entry == "*")
            {
                return true;
            }

            HostString allowed = new(entry);
            if (!string.Equals(allowed.Host, host, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (allowed.Port is { } entryPort)
            {
                if (entryPort == port)
                {
                    return true;
                }
            }
            else if (port is null || options.ListeningPorts.Count == 0 || options.ListeningPorts.Contains(port.Value))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Validates <paramref name="options"/> and the addresses the host listens on. Every problem is reported at once.
    /// The settings file's content (models, Verifier different from Coder) is validated by <see cref="OddSettings"/> / <see cref="OddRuntime.Create"/>.
    /// </summary>
    /// <exception cref="OddConfigurationException">Something is wrong; the message lists each problem.</exception>
    public static ResolvedHostOptions Resolve(OddHostOptions options, IConfiguration configuration, string contentRoot)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configuration);
        List<string> problems = [];

        string? repoRoot = Blank(options.RepoRoot);
        if (repoRoot is null)
        {
            problems.Add("OddHost:RepoRoot is required (the repository the agent works on; set it in appsettings.json or in ODD_HOST_RepoRoot).");
        }
        else if (!Directory.Exists(repoRoot))
        {
            problems.Add($"OddHost:RepoRoot '{repoRoot}' is not an existing folder.");
        }

        string settingsFile = Absolute(Blank(options.SettingsFile) ?? "odd.settings.json", contentRoot);
        if (!File.Exists(settingsFile))
        {
            problems.Add($"The settings file '{settingsFile}' does not exist (OddHost:SettingsFile). Copy odd.settings.example.json and fill in the provider and the models.");
        }

        string? docsRoot = Blank(options.DocsRoot);
        if (docsRoot is not null && !Directory.Exists(Path.GetFullPath(docsRoot)))
        {
            problems.Add($"OddHost:DocsRoot '{docsRoot}' is not an existing folder.");
        }

        string? persistence = Blank(options.PersistenceDir);
        string? apiKey = Blank(options.HostApiKey);
        Positive(options.MaxConversations, nameof(options.MaxConversations), problems);
        Positive(options.ConversationTtlMinutes, nameof(options.ConversationTtlMinutes), problems);
        Positive(options.MaxEventBuffer, nameof(options.MaxEventBuffer), problems);
        Positive(options.MaxMessageChars, nameof(options.MaxMessageChars), problems);
        Positive(options.EventTextMaxChars, nameof(options.EventTextMaxChars), problems);
        Positive(options.TurnTimeoutMinutes, nameof(options.TurnTimeoutMinutes), problems);
        Positive(options.KeepAliveSeconds, nameof(options.KeepAliveSeconds), problems);
        Positive(options.MaxConcurrentTurns, nameof(options.MaxConcurrentTurns), problems);
        Positive(options.TurnQueueSeconds, nameof(options.TurnQueueSeconds), problems);
        if (options.MaxRequestBodyBytes <= 0)
        {
            problems.Add($"OddHost:{nameof(options.MaxRequestBodyBytes)} must be greater than 0 (it is {options.MaxRequestBodyBytes}).");
        }

        if (options.MaxGlobalCostUsd < 0)
        {
            problems.Add("OddHost:MaxGlobalCostUsd cannot be negative (0 means none).");
        }

        if (apiKey is not null && apiKey.Length < MinApiKeyLength)
        {
            problems.Add($"OddHost:HostApiKey is too short ({apiKey.Length} characters): use at least {MinApiKeyLength} random characters.");
        }

        // Listening beyond loopback hands a command runner to the network: only with a key.
        if (apiKey is null)
        {
            foreach (string url in ListeningUrls(configuration))
            {
                if (!IsLoopbackUrl(url))
                {
                    problems.Add($"The host would listen on '{url}', which is not loopback, and OddHost:HostApiKey is not set. This host can run commands in the repository: bind to 127.0.0.1/localhost or set HostApiKey.");
                }
            }
        }

        // Whatever lives where the agent writes (the repository, the documents repository) can be rewritten by the agent: its own configuration, the allow list
        // and the saved conversations must not. Real paths are compared (links followed), so a junction cannot smuggle a file in.
        if (repoRoot is not null && Directory.Exists(repoRoot))
        {
            List<(string Name, string Path)> agentWritable = [("RepoRoot", repoRoot), ("DocsRoot", docsRoot ?? Path.Combine(repoRoot, "docs"))];
            string allowFile = Blank(options.AllowListFile) is { } a ? Absolute(a, contentRoot) : Path.Combine(Path.GetDirectoryName(settingsFile)!, "odd.allowlist.json");
            foreach ((string name, string file) in new[] { ("SettingsFile", settingsFile), ("AllowListFile", allowFile), ("PersistenceDir", persistence is null ? "" : Absolute(persistence, contentRoot)) })
            {
                if (file.Length == 0)
                {
                    continue;
                }

                foreach ((string zone, string zonePath) in agentWritable)
                {
                    if (PathReal.IsUnder(file, zonePath))
                    {
                        problems.Add($"OddHost:{name} '{file}' is inside {zone} '{zonePath}', where the agent can write: it could rewrite its own configuration. Move it outside.");
                    }
                }
            }
        }

        IReadOnlyList<int> ports = [.. ListeningUrls(configuration).Select(PortOf).Where(p => p > 0).Distinct()];
        bool loopbackOnly = ListeningUrls(configuration).All(IsLoopbackUrl);
        string[] allowedHosts = options.AllowedHosts is { Length: > 0 } configured
            ? [.. configured.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim())]
            : loopbackOnly ? ["localhost", "127.0.0.1", "[::1]"] : ["*"];

        if (problems.Count > 0)
        {
            throw new OddConfigurationException("The host configuration is not valid:" + Environment.NewLine + " - " + string.Join(Environment.NewLine + " - ", problems));
        }

        string repo = Path.GetFullPath(repoRoot!);
        return new ResolvedHostOptions
        {
            RepoRoot = repo,
            DocsRoot = docsRoot is null ? Path.Combine(repo, "docs") : Path.GetFullPath(docsRoot),
            SettingsFile = settingsFile,
            AllowListFile = Blank(options.AllowListFile) is { } allow
                ? Absolute(allow, contentRoot)
                : Path.Combine(Path.GetDirectoryName(settingsFile)!, "odd.allowlist.json"),
            PersistenceDir = persistence is null ? null : Absolute(persistence, contentRoot),
            HostApiKey = apiKey,
            MaxConversations = options.MaxConversations,
            ConversationTtl = TimeSpan.FromMinutes(options.ConversationTtlMinutes),
            MaxEventBuffer = options.MaxEventBuffer,
            MaxMessageChars = options.MaxMessageChars,
            EventTextMaxChars = options.EventTextMaxChars,
            MaxConversationCostUsd = options.MaxConversationCostUsd,
            TurnTimeout = TimeSpan.FromMinutes(options.TurnTimeoutMinutes),
            KeepAlive = TimeSpan.FromSeconds(options.KeepAliveSeconds),
            AllowedHosts = allowedHosts,
            ListeningPorts = ports,
            MaxConcurrentTurns = options.MaxConcurrentTurns,
            TurnQueue = TimeSpan.FromSeconds(options.TurnQueueSeconds),
            MaxGlobalCostUsd = options.MaxGlobalCostUsd,
            MaxRequestBodyBytes = options.MaxRequestBodyBytes
        };
    }

    /// <summary>The <c>ODD_HOST_*</c> variables as configuration keys of the <c>OddHost</c> section (<c>ODD_HOST_RepoRoot</c> becomes <c>OddHost:RepoRoot</c>).</summary>
    public static Dictionary<string, string?> EnvironmentOverrides(IDictionary<string, string?>? source = null)
    {
        Dictionary<string, string?> result = [];
        IDictionary<string, string?> variables = source
            ?? Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string?)e.Value);
        foreach ((string name, string? value) in variables)
        {
            if (name.StartsWith(OddHostOptions.EnvPrefix, StringComparison.OrdinalIgnoreCase) && name.Length > OddHostOptions.EnvPrefix.Length)
            {
                result[OddHostOptions.SectionName + ":" + name[OddHostOptions.EnvPrefix.Length..].Replace("__", ":", StringComparison.Ordinal)] = value;
            }
        }

        return result;
    }

    /// <summary>The URLs the host is configured to listen on (<c>urls</c>, the ports settings and the Kestrel endpoints).</summary>
    public static IReadOnlyList<string> ListeningUrls(IConfiguration configuration)
    {
        List<string> urls = [];
        foreach (string key in new[] { "urls", "ASPNETCORE_URLS", "http_ports", "https_ports" })
        {
            if (Blank(configuration[key]) is { } value)
            {
                urls.AddRange(value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(v => key.EndsWith("_ports", StringComparison.Ordinal) ? "http://*:" + v : v));
            }
        }

        foreach (IConfigurationSection endpoint in configuration.GetSection("Kestrel:Endpoints").GetChildren())
        {
            if (Blank(endpoint["Url"]) is { } url)
            {
                urls.Add(url);
            }
        }

        return urls;
    }

    /// <summary>True when the host part of <paramref name="url"/> is localhost or a loopback address (wildcards such as <c>*</c>, <c>+</c> and <c>0.0.0.0</c> are not).</summary>
    public static bool IsLoopbackUrl(string url)
    {
        string text = url.Contains("://", StringComparison.Ordinal) ? url : "http://" + url;
        string host;
        try
        {
            host = new Uri(text.Replace("://*", "://wildcard", StringComparison.Ordinal).Replace("://+", "://wildcard", StringComparison.Ordinal)).Host;
        }
        catch (UriFormatException)
        {
            return false;
        }

        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host.Trim('[', ']'), out IPAddress? address) && IPAddress.IsLoopback(address));
    }

    private static void Positive(int value, string name, List<string> problems)
    {
        if (value <= 0)
        {
            problems.Add($"OddHost:{name} must be greater than 0 (it is {value}).");
        }
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string Absolute(string path, string root) => Path.GetFullPath(path, root);
}
