using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Packages;

/// <summary>Identity of a process (<c>pid</c> and start time, so a reused pid is not mistaken for the old process).</summary>
internal static class ProcessOwner
{
    /// <summary>This process: <c>pid:startTicks</c>.</summary>
    public static string Current { get; } = Of(Process.GetCurrentProcess());

    /// <summary>The machine this process runs on.</summary>
    public static string Host { get; } = Environment.MachineName;

    public static string Of(Process process) => $"{process.Id}:{process.StartTime.ToUniversalTime().Ticks}";

    /// <summary>True when the process of <paramref name="owner"/> (<c>pid:startTicks</c>) is still running; an unreadable owner counts as gone.</summary>
    public static bool IsAlive(string? owner)
    {
        string[] parts = (owner ?? string.Empty).Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int pid))
        {
            return false;
        }

        try
        {
            using Process process = Process.GetProcessById(pid);
            return Of(process) == owner;
        }
        catch (ArgumentException)
        {
            return false; // No process with that id.
        }
        catch (InvalidOperationException)
        {
            return false; // It has exited.
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return true; // Its start time cannot be read: assume it is the one.
        }
    }
}

/// <summary>Who holds a package's lock file (RN-08).</summary>
public sealed record PackageLockInfo(
    [property: JsonPropertyName("owner")] string Owner,
    [property: JsonPropertyName("host")] string Host,
    [property: JsonPropertyName("instance")] string Instance)
{
    /// <summary>A short description for messages (<c>pid 123 on HOST</c>).</summary>
    public string Describe() => $"pid {Owner.Split(':')[0]} on {Host}";
}

/// <summary>
/// The lock of an open package (RN-08): a file <c>.&lt;name&gt;.zip.lock</c> next to the zip with the pid and start time
/// of the holding process, its host and the instance of the store that holds it. A lock of a process that no longer
/// exists is ignored and replaced; one of another host is respected (its liveness cannot be known).
/// </summary>
public sealed class PackageLock : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly string _path;
    private bool _released;

    private PackageLock(string path) => _path = path;

    /// <summary>Path of the lock file of the zip at <paramref name="zipPath"/>.</summary>
    public static string PathFor(string zipPath)
    {
        string full = Path.GetFullPath(zipPath);
        return Path.Combine(Path.GetDirectoryName(full)!, "." + Path.GetFileName(full) + ".lock");
    }

    /// <summary>The live holder of the lock, or null when there is no lock or its process is gone.</summary>
    public static PackageLockInfo? Inspect(string zipPath)
    {
        string path = PathFor(zipPath);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            PackageLockInfo? info = JsonSerializer.Deserialize<PackageLockInfo>(File.ReadAllText(path), Json);
            if (info == null)
            {
                return null;
            }

            bool alive = !string.Equals(info.Host, ProcessOwner.Host, StringComparison.OrdinalIgnoreCase) || ProcessOwner.IsAlive(info.Owner);
            return alive ? info : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null; // A broken lock file holds nothing.
        }
    }

    /// <summary>
    /// Takes the lock of the zip. Null when a live process (another store of this process included, told apart by
    /// <paramref name="instance"/>) holds it: <paramref name="holder"/> says who.
    /// </summary>
    public static PackageLock? TryAcquire(string zipPath, string instance, out PackageLockInfo? holder)
    {
        string path = PathFor(zipPath);
        holder = Inspect(zipPath);
        if (holder != null)
        {
            if (holder.Owner == ProcessOwner.Current && holder.Instance == instance)
            {
                return new PackageLock(path) { _released = false }; // Already ours (re-entrant).
            }

            return null;
        }

        PackageLockInfo mine = new(ProcessOwner.Current, ProcessOwner.Host, instance);
        try
        {
            WorkspaceStore.WriteAtomic(path, JsonSerializer.Serialize(mine, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A read-only folder: nothing to lock with. Better to open than to refuse.
        }

        return new PackageLock(path);
    }

    /// <summary>Releases the lock (deletes the file).</summary>
    public void Dispose()
    {
        if (_released)
        {
            return;
        }

        _released = true;
        try
        {
            File.Delete(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A stale lock of a live-looking process is harmless: the next one replaces it once the process is gone.
        }
    }
}
