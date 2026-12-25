using AITaskAgent.ClaudeCode;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>Collects what the service logs, so a test can look for a warning (and for what must never be there).</summary>
internal sealed class ListLogger : ILogger
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Entries)
            Entries.Add((logLevel, formatter(state, exception)));
    }

    public string All
    {
        get
        {
            lock (Entries)
                return string.Join("\n", Entries.Select(e => $"[{e.Level}] {e.Message}"));
        }
    }
}

/// <summary>One temp folder, a log file the fake <c>claude</c> appends to, and a service wired to it.</summary>
internal sealed class Harness : IDisposable
{
    public static string FakeExe => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "claude-fake.exe" : "claude-fake");

    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "cc-tests-" + Guid.NewGuid().ToString("N")[..10]);

    public string LogFile => Path.Combine(Dir, "fake.log");

    public ListLogger Logger { get; } = new();

    public ClaudeCodeLlmService Service { get; }

    /// <summary>Host environment the service sees: the real one plus a key that must never reach the process.</summary>
    public Func<string, string?> HostEnvironment { get; set; } =
        name => name == "ANTHROPIC_API_KEY" ? "sk-ant-must-never-be-passed" : Environment.GetEnvironmentVariable(name);

    public Harness(Func<DateTimeOffset>? now = null)
    {
        Directory.CreateDirectory(Dir);
        Service = new ClaudeCodeLlmService(Logger, new ClaudeCodeGateRegistry(now), name => HostEnvironment(name));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The options every test needs: where the fake logs, a private temp folder, no waiting between retries, and the .NET root for the apphost.</summary>
    public JObject Options(object? extra = null)
    {
        var options = JObject.FromObject(new
        {
            Env = new Dictionary<string, string> { ["FAKE_CLAUDE_LOG"] = LogFile },
            PassEnv = new[] { "DOTNET_ROOT", "DOTNET_ROOT(x86)", "DOTNET_HOST_PATH" },
            TempDirectory = Path.Combine(Dir, "tmp"),
            RetryInitialDelaySeconds = 0.01,
            RetryMaxDelaySeconds = 0.02
        });
        if (extra != null)
            options.Merge(JObject.FromObject(extra), new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
        return options;
    }

    public LlmRequest Request(string prompt, object? extra = null, Action<ConversationContext>? conversation = null, string? system = null, string baseUrl = "")
    {
        var context = new ConversationContext();
        if (conversation != null)
            conversation(context);
        else
            context.AddUserMessage(prompt);
        return new LlmRequest
        {
            Conversation = context,
            Model = "sonnet",
            SystemPrompt = system,
            BaseUrl = baseUrl.Length > 0 ? baseUrl : FakeExe,
            Options = Options(extra)
        };
    }

    /// <summary>One record per call of the fake, in the order they finished.</summary>
    public List<JObject> Calls()
    {
        if (!File.Exists(LogFile))
            return [];
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return [.. File.ReadAllLines(LogFile).Where(l => l.Length > 0).Select(ParseRecord)];
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(30);
            }
        }
    }

    /// <summary>
    /// Dates stay as the fake wrote them (round-trip "O" text): the default parser turns them into <see cref="DateTime"/> and
    /// <c>Value&lt;string&gt;()</c> then prints them in the current culture, which <c>DateTimeOffset.Parse</c> may not read back.
    /// </summary>
    private static JObject ParseRecord(string line)
    {
        using var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(line)) { DateParseHandling = Newtonsoft.Json.DateParseHandling.None };
        return JObject.Load(reader);
    }

    public static List<string> Args(JObject call) => [.. call["args"]!.Select(a => a.Value<string>()!)];

    public static string? After(List<string> args, string flag) =>
        args.IndexOf(flag) is var i and >= 0 && i + 1 < args.Count ? args[i + 1] : null;

    /// <summary>The values of a variadic flag (<c>--add-dir a b</c>): everything after it up to the next flag.</summary>
    public static List<string> AfterAll(List<string> args, string flag) =>
        args.IndexOf(flag) is var i and >= 0 ? [.. args.Skip(i + 1).TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal))] : [];

    public static LlmProviderException ProviderError(LlmResult result)
    {
        Assert.False(result.IsSuccess);
        return Assert.IsType<LlmProviderException>(result.Error);
    }

    public static string Kind(LlmResult result) => ProviderError(result).Data["ClaudeCodeErrorKind"]!.ToString()!;

    /// <summary>
    /// Plays the framework's tool loop by hand (<c>ToolMode: InProcess</c>): invokes, and while the answer carries tool calls adds them and their results
    /// (<paramref name="answer"/>) to the conversation and invokes again. Returns every part, the last one being the final answer or a failure.
    /// </summary>
    public async Task<List<LlmResult>> RunTurnAsync(LlmRequest request, Func<ToolCall, string> answer, int maxRounds = 10)
    {
        var parts = new List<LlmResult>();
        for (var round = 0; round < maxRounds; round++)
        {
            var result = await Service.InvokeAsync(request);
            parts.Add(result);
            if (!result.IsSuccess || result.Candidates[0].ToolCalls is not { Count: > 0 } calls)
                return parts;
            request.Conversation.AddAssistantMessageWithToolCalls(calls, result.Content);
            foreach (var call in calls)
                request.Conversation.AddToolMessage(call.Id, answer(call));
        }

        throw new InvalidOperationException($"No final answer after {maxRounds} rounds.");
    }

    /// <summary>Every fake process this harness started (their ids are in a file next to the log) is gone, waiting a little for each.</summary>
    public void AssertNoFakeAlive(int waitMs = 5000)
    {
        var pidFile = LogFile + ".pids";
        Assert.True(File.Exists(pidFile));
        foreach (var pid in File.ReadAllLines(pidFile).Where(l => l.Length > 0).Select(int.Parse))
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                Assert.True(process.WaitForExit(waitMs), $"fake claude {pid} is still running");
            }
            catch (ArgumentException)
            {
                // gone
            }
        }
    }

    /// <summary>Processes the fake started so far (exited or not).</summary>
    /// <remarks>A fake that is starting appends its pid while this reads: the read is retried instead of failing on the sharing violation.</remarks>
    public int FakeStarts()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return File.Exists(LogFile + ".pids") ? File.ReadAllLines(LogFile + ".pids").Count(l => l.Length > 0) : 0;
            }
            catch (IOException) when (attempt < 50)
            {
                Thread.Sleep(20);
            }
        }
    }

    /// <summary>Waits until <paramref name="condition"/> holds, up to <paramref name="timeout"/>; returns whether it held.</summary>
    public static async Task<bool> EventuallyAsync(Func<bool> condition, TimeSpan timeout)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > timeout)
                return false;
            await Task.Delay(50);
        }

        return true;
    }
}
