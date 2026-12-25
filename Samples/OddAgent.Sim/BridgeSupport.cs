using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text;

namespace OddAgent.Sim;

/// <summary>The files of a bridge folder.</summary>
public sealed class BridgePaths
{
    /// <summary>Creates the description of a bridge folder (nothing is created on disk).</summary>
    public BridgePaths(string root)
    {
        Root = Path.GetFullPath(root);
        Requests = Path.Combine(Root, "requests");
        Responses = Path.Combine(Root, "responses");
        Turns = Path.Combine(Root, "turns");
        Trace = Path.Combine(Root, "trace.jsonl");
        Status = Path.Combine(Root, "status.json");
        Abort = Path.Combine(Root, "ABORT");
    }

    /// <summary>The bridge folder.</summary>
    public string Root { get; }

    /// <summary>Where the simulator writes what the model would receive.</summary>
    public string Requests { get; }

    /// <summary>Where the agent that plays the model writes its answers.</summary>
    public string Responses { get; }

    /// <summary>Summary of every conversation turn.</summary>
    public string Turns { get; }

    /// <summary>One JSON line per event.</summary>
    public string Trace { get; }

    /// <summary>The file the agent polls to know whether a request is waiting.</summary>
    public string Status { get; }

    /// <summary>When this file exists the waiting model call fails at once (the agent's way to stop the simulation).</summary>
    public string Abort { get; }

    /// <summary>The request id for an ordinal (<c>req-0007</c>).</summary>
    public static string RequestId(int number) => "req-" + number.ToString("0000", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The response id for an ordinal (<c>res-0007</c>).</summary>
    public static string ResponseId(int number) => "res-" + number.ToString("0000", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Creates the folders of the bridge.</summary>
    public void Create()
    {
        Directory.CreateDirectory(Requests);
        Directory.CreateDirectory(Responses);
        Directory.CreateDirectory(Turns);
    }
}

/// <summary>Writes a file so a reader never sees it half written: a temporary file in the same folder, then a rename over the target.</summary>
public static class AtomicFile
{
    /// <summary>Writes <paramref name="text"/> (UTF-8 without BOM) to <paramref name="path"/> atomically.</summary>
    public static void Write(string path, string text)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(false));
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    return;
                }
                catch (IOException) when (attempt < 40)
                {
                    // A reader holds the target for a moment (Windows does not rename over an open file).
                    Thread.Sleep(25);
                }
                catch (UnauthorizedAccessException) when (attempt < 40)
                {
                    Thread.Sleep(25);
                }
            }
        }
        finally
        {
            // Giving up (a reader held the target for the whole second) must not leave the temporary file behind.
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }
}

/// <summary>The append-only <c>trace.jsonl</c>: one JSON object per line with a timestamp and a type.</summary>
public sealed class TraceLog(string path)
{
    private readonly object _gate = new();

    /// <summary>Appends an event. <paramref name="fields"/> are written after <c>ts</c> and <c>type</c>.</summary>
    public void Add(string type, params (string Name, object? Value)[] fields)
    {
        JObject line = new() { ["ts"] = DateTimeOffset.Now.ToString("O", System.Globalization.CultureInfo.InvariantCulture), ["type"] = type };
        foreach ((string name, object? value) in fields)
        {
            line[name] = value is null ? JValue.CreateNull() : value is JToken token ? token : JToken.FromObject(value);
        }

        lock (_gate)
        {
            File.AppendAllText(path, line.ToString(Formatting.None) + Environment.NewLine, new UTF8Encoding(false));
        }
    }

    /// <summary>The text cut to <paramref name="max"/> characters with a marker of what was dropped.</summary>
    public static string Clip(string? text, int max = 1500)
    {
        if (text is null)
        {
            return "";
        }

        return text.Length <= max ? text : text[..max] + $"... [+{text.Length - max} caracteres]";
    }
}

/// <summary>
/// The <c>status.json</c> the agent polls: <c>state</c> is <c>waiting</c> (a model call has a request and waits for its response),
/// <c>running</c> (the engine works), <c>finished</c> or <c>failed</c>. Every transition rewrites the file atomically.
/// </summary>
public sealed class BridgeStatus(BridgePaths paths)
{
    private readonly object _gate = new();
    private readonly List<string> _pending = [];
    private string _state = "running";
    private int _turn;
    private int _totalTurns;
    private int _requests;
    private string? _lastError;
    private string? _stepPath;
    private JToken? _result;

    /// <summary>The state written last.</summary>
    public string State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    /// <summary>Sets the conversation's size and rewrites the file.</summary>
    public void Begin(int totalTurns)
    {
        lock (_gate)
        {
            _totalTurns = totalTurns;
            Write();
        }
    }

    /// <summary>The engine is working on turn <paramref name="turn"/> (or between requests).</summary>
    public void Running(int? turn = null)
    {
        lock (_gate)
        {
            _state = _pending.Count > 0 ? "waiting" : "running";
            _turn = turn ?? _turn;
            Write();
        }
    }

    /// <summary>A request is out and waits for its response.</summary>
    public void Waiting(string requestId, int requestsWritten, string? stepPath)
    {
        lock (_gate)
        {
            if (!_pending.Contains(requestId))
            {
                _pending.Add(requestId);
            }

            _state = "waiting";
            _requests = requestsWritten;
            _stepPath = stepPath;
            _lastError = null;
            Write();
        }
    }

    /// <summary>The response of <paramref name="requestId"/> was taken (accepted by the bridge).</summary>
    public void Answered(string requestId)
    {
        lock (_gate)
        {
            _pending.Remove(requestId);
            _state = _pending.Count > 0 ? "waiting" : "running";
            _lastError = null;
            Write();
        }
    }

    /// <summary>The response of the waiting request was rejected: it stays waiting, with the reason in <c>lastError</c> and in <c>req-NNNN.error.md</c>.</summary>
    public void Rejected(string requestId, string error)
    {
        lock (_gate)
        {
            _state = "waiting";
            _lastError = $"{requestId}: {error}";
            Write();
        }
    }

    /// <summary>The conversation ended.</summary>
    public void Finish(bool failed, JToken result, string? error)
    {
        lock (_gate)
        {
            _pending.Clear();
            _state = failed ? "failed" : "finished";
            _result = result;
            _lastError = error;
            Write();
        }
    }

    private void Write()
    {
        JObject status = new()
        {
            ["state"] = _state,
            ["currentRequest"] = _pending.Count > 0 ? _pending[0] : null,
            ["pending"] = new JArray(_pending),
            ["currentStep"] = _pending.Count > 0 ? _stepPath : null,
            ["turn"] = _turn,
            ["totalTurns"] = _totalTurns,
            ["requestsWritten"] = _requests,
            ["lastError"] = _lastError,
            ["updatedAt"] = DateTimeOffset.Now.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["result"] = _result
        };
        AtomicFile.Write(paths.Status, status.ToString(Formatting.Indented));
    }
}
