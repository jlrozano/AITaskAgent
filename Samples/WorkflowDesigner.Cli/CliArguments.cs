namespace WorkflowDesigner.Cli;

/// <summary>Exit codes of the CLI. Documented in the README.</summary>
internal static class ExitCodes
{
    /// <summary>Success (valid workflow, run completed).</summary>
    public const int Success = 0;

    /// <summary>The workflow did not validate (<c>validate</c> and <c>run</c>).</summary>
    public const int ValidationFailed = 1;

    /// <summary>Bad usage, unreadable file or unknown workspace.</summary>
    public const int Usage = 2;

    /// <summary>The run started and failed.</summary>
    public const int RunFailed = 3;

    /// <summary>The run was cancelled (Ctrl+C).</summary>
    public const int Cancelled = 4;

    /// <summary>The run was cancelled because <c>--timeout</c> elapsed.</summary>
    public const int TimedOut = 5;

    /// <summary>The run suspended: a step waits for a response (<c>resume</c>).</summary>
    public const int Suspended = 6;

    /// <summary>
    /// <c>plugin install</c> without <c>--trust</c>: the plugin was resolved and is shown, nothing was loaded or recorded, and the user has to
    /// repeat the command with <c>--trust</c> to approve exactly that content.
    /// </summary>
    public const int ApprovalRequired = 7;

    /// <summary>Unexpected internal error.</summary>
    public const int Internal = 70;
}

/// <summary>A command line the CLI cannot act on; the message is shown to the user.</summary>
internal sealed class UsageException(string message) : Exception(message);

/// <summary>An option a command accepts.</summary>
/// <param name="Name">Without the leading dashes.</param>
/// <param name="TakesValue">False for switches such as <c>--json</c>.</param>
/// <param name="Alias">One-letter alias used as <c>-o value</c> (null = none).</param>
/// <param name="Repeatable">True when the option may be given several times (<c>--param a=1 --param b=2</c>); see <see cref="CliArguments.GetAll"/>.</param>
internal sealed record OptionSpec(string Name, bool TakesValue, char? Alias = null, bool Repeatable = false);

/// <summary>
/// Arguments of one command: positionals and options (<c>--name value</c> or <c>--name=value</c>). A value-taking
/// option without a value, an unknown option and a repeated option are errors: a flag silently ignored could start a
/// run the user did not mean.
/// </summary>
internal sealed class CliArguments
{
    private readonly Dictionary<string, string?> _options = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _repeated = new(StringComparer.Ordinal);

    public List<string> Positionals { get; } = [];

    public bool HelpRequested { get; private set; }

    public bool Has(string name) => _options.ContainsKey(name);

    public string? Get(string name) => _options.TryGetValue(name, out var value) ? value : null;

    /// <summary>Every value of a repeatable option, in the order given (empty when it was not given).</summary>
    public IReadOnlyList<string> GetAll(string name) => _repeated.TryGetValue(name, out var values) ? values : [];

    /// <summary>Parses <paramref name="args"/> (without the command name) against <paramref name="allowed"/>.</summary>
    public static CliArguments Parse(IReadOnlyList<string> args, IReadOnlyList<OptionSpec> allowed)
    {
        var parsed = new CliArguments();
        var optionsEnded = false;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];

            if (optionsEnded || arg == "-" || !arg.StartsWith('-'))
            {
                parsed.Positionals.Add(arg);
                continue;
            }

            if (arg == "--")
            {
                optionsEnded = true;
                continue;
            }

            if (arg is "-h" or "--help")
            {
                parsed.HelpRequested = true;
                continue;
            }

            OptionSpec? spec;
            string? inlineValue = null;
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                // -o <value>: a one-letter alias.
                spec = arg.Length == 2 ? allowed.FirstOrDefault(o => o.Alias == arg[1]) : null;
                if (spec == null)
                {
                    throw new UsageException($"Unknown option '{arg}'.");
                }
            }
            else
            {
                var body = arg[2..];
                var equals = body.IndexOf('=');
                if (equals >= 0)
                {
                    inlineValue = body[(equals + 1)..];
                    body = body[..equals];
                }

                spec = allowed.FirstOrDefault(o => o.Name == body)
                       ?? throw new UsageException($"Unknown option '--{body}'.");
            }

            if (parsed._options.ContainsKey(spec.Name) && !spec.Repeatable)
            {
                throw new UsageException($"Option '--{spec.Name}' was given more than once.");
            }

            if (!spec.TakesValue)
            {
                if (inlineValue != null)
                {
                    throw new UsageException($"Option '--{spec.Name}' does not take a value.");
                }

                parsed._options[spec.Name] = null;
                continue;
            }

            if (inlineValue == null)
            {
                if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    throw new UsageException($"Option '--{spec.Name}' needs a value.");
                }

                inlineValue = args[++i];
            }

            parsed._options[spec.Name] = inlineValue;
            if (spec.Repeatable)
            {
                if (!parsed._repeated.TryGetValue(spec.Name, out var values))
                {
                    parsed._repeated[spec.Name] = values = [];
                }

                values.Add(inlineValue);
            }
        }

        return parsed;
    }
}
