using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode;

/// <summary>
/// What a finished (or abandoned) process left. <c>HooksProblem</c> is set when the hooks of the call could not be registered (the
/// <c>initialize</c> failed): the process was stopped before the prompt.
/// </summary>
internal sealed record ProcessOutcome(int ExitCode, string StandardOutput, string StandardError, bool TimedOut, TimeSpan Elapsed, bool Aborted = false, string? HooksProblem = null);

/// <summary>The process could not even start.</summary>
internal sealed class ProcessStartFailedException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// Runs one <see cref="ClaudeCodeCommand"/>: pipes the prompt to stdin (UTF-8 without BOM), reads stdout and stderr to
/// the end, and on timeout or cancellation kills the whole process tree it started. Nothing but the command it is given
/// is launched.
/// </summary>
internal static class ClaudeCodeProcessRunner
{
    /// <summary>Largest stdout kept (a JSON result is far smaller; this only stops a runaway process from filling memory).</summary>
    internal const int MaxOutputChars = 64 * 1024 * 1024;

    /// <param name="command">What to launch.</param>
    /// <param name="timeout">Per-attempt limit; null = none.</param>
    /// <param name="cancellationToken">Caller cancellation (not a timeout).</param>
    /// <param name="onLine">Called with each stdout line while the process runs; returning true stops the process (the outcome is <c>Aborted</c>).</param>
    public static async Task<ProcessOutcome> RunAsync(
        ClaudeCodeCommand command, TimeSpan? timeout, CancellationToken cancellationToken, Func<string, bool>? onLine = null)
    {
        using var process = Start(command);
        var stopwatch = Stopwatch.StartNew();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout is { } limit)
            deadline.CancelAfter(limit);

        var aborted = false;
        var output = ReadLinesAsync(process.StandardOutput, MaxOutputChars, onLine == null ? null : line =>
        {
            if (aborted || !onLine(line))
                return;
            aborted = true;
            Kill(process);
        });
        var error = ReadToEndAsync(process.StandardError, 256 * 1024, CancellationToken.None);

        try
        {
            try
            {
                await process.StandardInput.WriteAsync(command.StandardInput.AsMemory(), deadline.Token);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // the process closed stdin before reading it all (it failed early): its exit code and stderr explain why
            }

            await process.WaitForExitAsync(deadline.Token);
            var stdout = await output;
            return new ProcessOutcome(process.ExitCode, stdout, await error, TimedOut: false, stopwatch.Elapsed, aborted);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            Kill(process);
            var timedOut = !cancellationToken.IsCancellationRequested;
            if (!timedOut)
                throw;
            return new ProcessOutcome(-1, await Safe(output), await Safe(error), TimedOut: true, stopwatch.Elapsed);
        }
    }

    /// <summary>
    /// How long a process may take to exit once stdin is closed after its result (measured with 2.1.325: 0.5 to 1 s); after that it is killed and
    /// the result it printed stands.
    /// </summary>
    internal static TimeSpan ExitGrace { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// After a <c>result</c> line, how long to wait for <c>session_state_changed: idle</c> before closing stdin anyway (a CLI that does not print the
    /// state). Another <c>result</c> in the meantime starts the wait again.
    /// </summary>
    internal static TimeSpan ResultIdleGrace { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>How long a pending tool execution may take to finish once it is cancelled before the run stops waiting for it (it is logged).</summary>
    internal static TimeSpan ToolDrainTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How long the CLI may take to answer the <c>initialize</c> that registers the hooks (the Agent SDK waits 60 s by default).</summary>
    internal static TimeSpan InitializeTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Request id of the <c>initialize</c> this runner sends when the call has hooks.</summary>
    internal const string InitializeRequestId = "aitask_init_1";

    /// <summary>
    /// The interactive transport for a call that ends in one go (hooks without <see cref="ToolMode.InProcess"/>): starts a
    /// <see cref="ClaudeCodeInteractiveProcess"/>, waits for it to exit and returns what it left. A timeout or a cancellation kill the process tree
    /// and cancel the callbacks still pending (see <see cref="ClaudeCodeInteractiveProcess"/>).
    /// </summary>
    public static async Task<ProcessOutcome> RunInteractiveAsync(
        ClaudeCodeCommand command, TimeSpan? timeout, CancellationToken cancellationToken, Func<string, bool>? onLine,
        ClaudeCodeHookDispatcher? hooks = null, ILogger? logger = null)
    {
        var stopwatch = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout is { } limit)
            deadline.CancelAfter(limit);

        ClaudeCodeInteractiveProcess? process = null;
        try
        {
            var (started, refused) = await ClaudeCodeInteractiveProcess.StartAsync(command, onLine, server: null, hooks, logger, deadline.Token);
            if (refused != null)
                return refused;
            process = started!;
            await process.Exited.WaitAsync(deadline.Token);
            return await process.FinishAsync();
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (cancellationToken.IsCancellationRequested)
                throw;
            return process == null
                ? new ProcessOutcome(-1, "", "", TimedOut: true, stopwatch.Elapsed)
                : await process.TimedOutAsync();
        }
        finally
        {
            if (process != null)
                await process.ShutdownAsync();
        }
    }

    /// <summary>Waits for a task up to a limit, swallowing its failure; true when it ended.</summary>
    internal static async Task<bool> Drain(Task task, TimeSpan limit)
    {
        try
        {
            await task.WaitAsync(limit);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (Exception)
        {
            return true; // ended, badly: what matters here is that it is not running
        }
    }

    /// <summary>The process's stdin, written one line at a time and closed once.</summary>
    internal sealed class StdinChannel(StreamWriter writer)
    {
        private readonly SemaphoreSlim _lock = new(1, 1);
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _isClosed;

        public Task Closed => _closed.Task;

        /// <summary>Writes a line (LF). False when stdin is closed or the process is gone.</summary>
        public async Task<bool> WriteLineAsync(string line)
        {
            await _lock.WaitAsync();
            try
            {
                if (_isClosed)
                    return false;
                await writer.WriteAsync(line + "\n");
                await writer.FlushAsync();
                return true;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                return false;
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task CloseAsync()
        {
            await _lock.WaitAsync();
            try
            {
                if (_isClosed)
                    return;
                _isClosed = true;
                try
                {
                    writer.Close();
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
                {
                    // the process is gone already
                }
            }
            finally
            {
                _lock.Release();
                _closed.TrySetResult();
            }
        }
    }

    internal static Process Start(ClaudeCodeCommand command)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = command.FileName,
            WorkingDirectory = command.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var argument in command.Arguments)
            startInfo.ArgumentList.Add(argument);

        // Not inherited: only the minimal environment the command built.
        startInfo.Environment.Clear();
        foreach (var (name, value) in command.Environment)
            startInfo.Environment[name] = value;

        var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            process.Dispose();
            throw new ProcessStartFailedException($"Could not start '{command.FileName}': {ex.Message}", ex);
        }

        return process;
    }

    internal static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // already gone
        }
    }

    internal static async Task<string> Safe(Task<string> read)
    {
        try
        {
            return await read.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException)
        {
            return "";
        }
    }

    internal static async Task<string> ReadToEndAsync(StreamReader reader, int maxChars, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            if (text.Length < maxChars)
                text.Append(buffer, 0, Math.Min(read, maxChars - text.Length));
        }

        return text.ToString();
    }

    /// <summary>Reads stdout line by line (so a monitor can act while the process runs), keeping the text up to <paramref name="maxChars"/>.</summary>
    private static async Task<string> ReadLinesAsync(StreamReader reader, int maxChars, Action<string>? onLine)
    {
        if (onLine == null)
            return await ReadToEndAsync(reader, maxChars, CancellationToken.None);

        var text = new StringBuilder();
        while (await reader.ReadLineAsync() is { } line)
        {
            if (text.Length < maxChars)
                text.Append(line, 0, Math.Min(line.Length, maxChars - text.Length)).AppendLine();
            onLine(line);
        }

        return text.ToString();
    }
}
