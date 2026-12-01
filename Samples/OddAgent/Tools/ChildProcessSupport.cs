using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace OddAgent;

/// <summary>
/// The environment a child of <c>run_command</c> receives. It is built from an allow list, never inherited whole: the host's environment
/// holds the model's API key (<c>ODD_LLM_API_KEY</c>), the host's own settings (<c>ODD_HOST_*</c>) and whatever else the operator exported,
/// and the agent (or a prompt-injected repository) could read it with <c>dotnet</c>, <c>git</c> or a test project.
/// </summary>
/// <remarks>
/// Model: <c>ExecStep</c> of the framework (<c>MinimalWindows</c>/<c>MinimalUnix</c>), widened with what <c>dotnet</c> and <c>git</c> need to work
/// (profile folders, <c>DOTNET_*</c>, <c>NUGET_*</c>, proxies). Names that look like secrets (<c>KEY</c>, <c>TOKEN</c>, <c>SECRET</c>, <c>PASSWORD</c>,
/// <c>CREDENTIAL</c>, ...) never pass even under an allowed prefix (<c>NuGetPackageSourceCredentials_*</c> would), nor do <c>ODD_*</c>, the variable named by
/// <see cref="OddSettings.ApiKeyEnvVar"/> (<see cref="Block"/>) or a proxy URL that carries a password.
/// </remarks>
public static class ChildEnvironment
{
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows
        "PATH", "PATHEXT", "SystemRoot", "SystemDrive", "windir", "TEMP", "TMP", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA",
        "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432",
        "ALLUSERSPROFILE", "PUBLIC", "COMPUTERNAME", "USERNAME", "USERDOMAIN", "OS", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS",
        // Unix
        "HOME", "TMPDIR", "LANG", "LC_ALL", "USER", "LOGNAME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_DATA_HOME",
        // Proxies (dotnet restore and git need them behind a corporate proxy)
        "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY", "ALL_PROXY"
    };

    private static readonly string[] Prefixes = ["DOTNET_", "NUGET_", "MSBUILD", "GIT_CONFIG_", "LC_"];

    private static readonly Regex SecretName = new("KEY|TOKEN|SECRET|PASSW|CREDENTIAL|AUTH|PAT$|COOKIE|SESSION", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex UrlWithPassword = new(@"://[^/@\s]*:[^/@\s]+@", RegexOptions.CultureInvariant);

    private static readonly ConcurrentDictionary<string, byte> Blocked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Names that never reach a child, whatever the allow list says (the runtime registers the API key variable here).</summary>
    public static void Block(string? name)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            Blocked[name] = 0;
        }
    }

    /// <summary>True when <paramref name="name"/> may be passed to a child.</summary>
    public static bool IsAllowed(string name, string? value = null)
    {
        if (string.IsNullOrEmpty(name) || Blocked.ContainsKey(name) || name.StartsWith("ODD_", StringComparison.OrdinalIgnoreCase) || SecretName.IsMatch(name))
        {
            return false;
        }

        if (value is not null && UrlWithPassword.IsMatch(value))
        {
            return false;
        }

        return Names.Contains(name) || Prefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The allowed variables of <paramref name="source"/> (defaults to the process environment).</summary>
    public static Dictionary<string, string> Build(IDictionary<string, string?>? source = null)
    {
        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
        IEnumerable<KeyValuePair<string, string?>> variables = source
            ?? Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .Select(e => new KeyValuePair<string, string?>((string)e.Key, (string?)e.Value));
        foreach ((string name, string? value) in variables)
        {
            if (value is not null && IsAllowed(name, value))
            {
                result[name] = value;
            }
        }

        return result;
    }

    /// <summary>
    /// Variables the <c>ExecStep</c>s of the workflow ask for with <c>env:</c> (see <c>workflow.yaml</c>): what <c>dotnet</c>, <c>NuGet</c> and <c>git</c> need and
    /// the framework's minimal environment does not carry (profile folders: without <c>USERPROFILE</c>/<c>APPDATA</c> the NuGet restore dies with
    /// <c>Value cannot be null (path1)</c>). Each one still goes through <see cref="IsAllowed"/>: the very same rules as <c>run_command</c>.
    /// </summary>
    /// <remarks>
    /// Not here on purpose: <c>DOTNET_ROOT</c>, <c>NUGET_HTTP_CACHE_PATH</c>, <c>NUGET_PLUGIN_PATHS</c> and <c>LANG</c> (the minimal environment of <c>ExecStep</c> already carries <c>LANG</c> on Unix).
    /// An <c>env:</c> entry cannot be skipped, so an absent variable reaches the child EMPTY, and an empty value is not always the same as an unset one: measured on the real
    /// SDK 10.0.403, an empty <c>DOTNET_CLI_HOME</c> breaks the restore (<c>NU1301</c>), which is why that one gets its documented default (the profile folder, see <see cref="ForSteps"/>).
    /// An empty <c>NUGET_PACKAGES</c>, <c>HTTP_PROXY</c>, <c>HTTPS_PROXY</c> or <c>NO_PROXY</c> did not break it. Adding a variable here means checking that its empty value is harmless.
    /// </remarks>
    public static readonly IReadOnlyList<string> StepVariables =
    [
        "USERPROFILE", "HOME", "APPDATA", "LOCALAPPDATA", "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432",
        "DOTNET_CLI_HOME", "NUGET_PACKAGES", "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY"
    ];

    /// <summary>The name of <paramref name="variable"/> as a key of the step dictionary (a template path cannot hold <c>(x86)</c>): <c>ProgramFiles(x86)</c> becomes <c>ProgramFilesX86</c>.</summary>
    public static string StepKey(string variable) => variable.Replace("(x86)", "X86", StringComparison.Ordinal);

    /// <summary>
    /// The dictionary the host puts in the run's context (<see cref="OddContextKeys.ChildEnv"/>) for the <c>env:</c> of the <c>ExecStep</c>s: one entry per
    /// <see cref="StepVariables"/>, keyed by <see cref="StepKey"/>. Only values that <see cref="IsAllowed"/> accepts are carried (never <c>ODD_*</c>, never
    /// a name that looks like a secret, never the API key variable, never a URL with a password); a variable that is absent or not allowed is an empty
    /// string, so the template always renders. <c>HOME</c> and <c>USERPROFILE</c> stand in for each other when only one exists (what git does), and <c>DOTNET_CLI_HOME</c> defaults to the profile folder.
    /// </summary>
    public static Newtonsoft.Json.Linq.JObject ForSteps(IDictionary<string, string?>? source = null)
    {
        Dictionary<string, string> allowed = Build(source);
        string Get(string name) => allowed.TryGetValue(name, out string? value) ? value : "";
        Newtonsoft.Json.Linq.JObject result = [];
        foreach (string name in StepVariables)
        {
            string value = Get(name);
            if (value.Length == 0 && name.Equals("DOTNET_CLI_HOME", StringComparison.OrdinalIgnoreCase))
            {
                // The documented default of DOTNET_CLI_HOME is the profile folder: the same as unset, whereas an empty value breaks the restore.
                value = Get("USERPROFILE").Length > 0 ? Get("USERPROFILE") : Get("HOME");
            }
            else if (value.Length == 0 && name.Equals("HOME", StringComparison.OrdinalIgnoreCase))
            {
                value = Get("USERPROFILE");
            }
            else if (value.Length == 0 && name.Equals("USERPROFILE", StringComparison.OrdinalIgnoreCase))
            {
                value = Get("HOME");
            }

            result[StepKey(name)] = value;
        }

        return result;
    }

    /// <summary>Replaces the environment of <paramref name="info"/> with the allowed variables.</summary>
    public static void Apply(ProcessStartInfo info)
    {
        info.Environment.Clear();
        foreach ((string name, string value) in Build())
        {
            info.Environment[name] = value;
        }
    }
}

/// <summary>
/// A Windows job object with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>: whatever the command left alive (a build server, a detached grandchild)
/// dies when the job is closed, which <c>run_command</c> does when it returns. On other systems it kills the process tree instead.
/// </summary>
/// <remarks>The process is assigned just after it starts: a grandchild spawned in that window is not covered (milliseconds; documented residual risk).</remarks>
internal sealed class ChildProcessJob : IDisposable
{
    private IntPtr _handle;

    private ChildProcessJob(IntPtr handle) => _handle = handle;

    /// <summary>True when a job object is really in use (Windows).</summary>
    public bool IsJob => _handle != IntPtr.Zero;

    /// <summary>Creates the job (Windows) or a no-op holder (other systems).</summary>
    public static ChildProcessJob Create()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new ChildProcessJob(IntPtr.Zero);
        }

        IntPtr job = NativeMethods.CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            return new ChildProcessJob(IntPtr.Zero);
        }

        NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION info = new();
        info.BasicLimitInformation.LimitFlags = NativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        int size = Marshal.SizeOf<NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            if (!NativeMethods.SetInformationJobObject(job, NativeMethods.JobObjectExtendedLimitInformation, buffer, (uint)size))
            {
                NativeMethods.CloseHandle(job);
                return new ChildProcessJob(IntPtr.Zero);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return new ChildProcessJob(job);
    }

    /// <summary>Puts <paramref name="process"/> in the job. False when it could not (it then still dies with <see cref="KillTree"/>).</summary>
    public bool Assign(Process process)
    {
        if (_handle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            return NativeMethods.AssignProcessToJobObject(_handle, process.Handle);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Kills the whole tree of <paramref name="process"/> (what the timeout does).</summary>
    public static void KillTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Already gone.
        }
    }

    /// <summary>Closes the job: every process still in it is killed.</summary>
    public void Dispose()
    {
        IntPtr handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(handle);
        }
    }

    private static class NativeMethods
    {
        public const int JobObjectExtendedLimitInformation = 9;
        public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr handle);
    }
}
