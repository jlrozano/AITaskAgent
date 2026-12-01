namespace OddAgent;

/// <summary>
/// What counts as an executable name for the allow list and for <c>run_command</c>: a bare name (no path, no spaces, no shell
/// metacharacters), never one of the shell interpreters that would undo the "no shell" rule.
/// </summary>
public static class CommandNames
{
    /// <summary>
    /// Names refused even when they are in the allow list (defense in depth, so an edited JSON file cannot reintroduce a shell): shell
    /// interpreters, script hosts and runtimes that run text as code, installers/LOLBins and network or remote-access clients. It is a
    /// defensive deny list, NOT a guarantee: <c>dotnet</c> and <c>git</c> stay allowed by the user's explicit decision (<c>dotnet</c> runs any
    /// project's code and MSBuild tasks, <c>git</c> runs hooks and aliases), so this list only removes the obvious ways around the "no shell" rule.
    /// Compared without extension and without regard to case.
    /// </summary>
    public static IReadOnlyCollection<string> Blocked { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // Shells and shell-like hosts
        "cmd", "powershell", "pwsh", "powershell_ise", "bash", "sh", "zsh", "fish", "csh", "tcsh", "ksh", "dash", "ash", "busybox",
        "wsl", "wslhost", "bashw", "git-bash", "mintty", "env", "xargs", "start", "conhost", "wscript", "cscript", "mshta", "rundll32", "forfiles",
        "runas", "sudo", "su", "explorer", "hh",
        // Interpreters and runtimes that execute text as code (msbuild: inline tasks; csi/dotnet-script: C# scripts)
        "python", "python3", "py", "pythonw", "node", "nodejs", "deno", "bun", "npx", "npm", "perl", "ruby", "php", "lua", "msbuild", "csi", "dotnet-script",
        // Installers, scheduling, registry, services, accounts and permissions
        "regsvr32", "msiexec", "certutil", "bitsadmin", "schtasks", "wmic", "winget", "reg", "sc", "net", "net1", "at", "takeown", "icacls", "attrib", "mklink", "junction",
        // Network and remote access
        "ssh", "scp", "sftp", "ftp", "telnet", "curl", "wget"
    };

    /// <summary>The only names that are not "high risk" in a permission request: the ones of the default allow list.</summary>
    public static bool IsLowRisk(string name)
        => name.Equals("dotnet", StringComparison.OrdinalIgnoreCase) || name.Equals("git", StringComparison.OrdinalIgnoreCase);

    /// <summary><c>low</c> for <c>dotnet</c> and <c>git</c>, <c>high</c> for any other name (shown to the user next to the permission request).</summary>
    public static string RiskOf(string name) => IsLowRisk(name) ? "low" : "high";

    private static readonly string[] KnownExtensions = [".exe", ".cmd", ".bat", ".com", ".ps1", ".vbs", ".js", ".sh"];


    /// <summary>True for a bare executable name: non-empty, ASCII letters, digits and . _ + - only (no path separators, drive colon, whitespace, quotes or shell characters), no trailing dot, not "." / "..".</summary>
    public static bool IsBare(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100 || name != name.Trim() || name is "." or "..")
        {
            return false;
        }

        // ASCII letters, digits and . _ + - only (no look-alike or invisible Unicode), and no trailing dot (Windows drops it: "dotnet." is "dotnet").
        foreach (char c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '+' or '-'))
            {
                return false;
            }
        }

        if (name[^1] == '.')
        {
            return false;
        }

        return name[0] != '-';
    }

    /// <summary>True when <paramref name="name"/> is a shell interpreter (with or without extension) that is never allowed.</summary>
    public static bool IsBlocked(string name)
    {
        string bare = name;
        foreach (string extension in KnownExtensions)
        {
            if (bare.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                bare = bare[..^extension.Length];
                break;
            }
        }

        // Versioned names of the same program (python3.12, node22, ruby3.3): the digits and dots at the end do not make it another program.
        return Blocked.Contains(bare) || (bare.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9', '.') is { Length: > 0 } stem && Blocked.Contains(stem));
    }

    /// <summary>Why <paramref name="name"/> cannot be allowed or run, or null when it can.</summary>
    public static string? Problem(string? name)
    {
        if (!IsBare(name))
        {
            return "an executable name is a bare name: no path, spaces, quotes or shell characters";
        }

        return IsBlocked(name!) ? $"'{name}' is a shell interpreter and is never allowed" : null;
    }
}
