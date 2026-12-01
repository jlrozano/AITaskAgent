using System.Text;
using System.Text.Json;

// Fake `dotnet` / `git`: the tool name is the name of this executable (dotnet.exe, git.exe).
// script.json: { "rules": [ { "tool": "dotnet", "match": "~Tarea1 ", "responses": [ { "exit": 1, "stdout": "...", "stderr": "" } ] } ] }
// The first rule whose tool equals and whose "match" is contained in the space-joined arguments answers; its n-th call gets the n-th
// response (the last one repeats). No rule: exit 0 with no output, logged as unmatched.
string dir = AppContext.BaseDirectory;
string tool = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "fake");
string joined = string.Join(' ', Environment.GetCommandLineArgs().Skip(1));

// Test hook: "__print_env__" prints the environment this process received (one ENV:name=value line each), without touching the script or the log.
if (joined == "__print_env__")
{
    foreach (System.Collections.DictionaryEntry variable in Environment.GetEnvironmentVariables())
    {
        Console.Out.WriteLine($"ENV:{variable.Key}={variable.Value}");
    }

    return 0;
}

using FileStream gate = Lock(Path.Combine(dir, "lock"));

JsonElement script = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "script.json"))).RootElement;
int ruleIndex = -1;
int call = 0;
JsonElement response = default;
int index = 0;
foreach (JsonElement rule in script.GetProperty("rules").EnumerateArray())
{
    if (rule.GetProperty("tool").GetString() == tool && joined.Contains(rule.GetProperty("match").GetString() ?? "", StringComparison.Ordinal))
    {
        ruleIndex = index;
        string counter = Path.Combine(dir, $"count-{index}.txt");
        call = (File.Exists(counter) ? int.Parse(File.ReadAllText(counter)) : 0) + 1;
        File.WriteAllText(counter, call.ToString());
        JsonElement responses = rule.GetProperty("responses");
        response = responses[Math.Min(call, responses.GetArrayLength()) - 1];
        break;
    }

    index++;
}

File.AppendAllText(Path.Combine(dir, "calls.log"), JsonSerializer.Serialize(new
{
    tool,
    args = joined,
    cwd = Environment.CurrentDirectory,
    rule = ruleIndex,
    call
}) + "\n");
gate.Dispose();

int exit = ruleIndex < 0 ? 0 : response.GetProperty("exit").GetInt32();
string stdout = ruleIndex < 0 ? "" : response.GetProperty("stdout").GetString() ?? "";
string stderr = ruleIndex < 0 ? "" : response.GetProperty("stderr").GetString() ?? "";

UTF8Encoding utf8 = new(false);
using (StreamWriter o = new(Console.OpenStandardOutput(), utf8)) { o.Write(stdout); }
using (StreamWriter e = new(Console.OpenStandardError(), utf8)) { e.Write(stderr); }
return exit;

static FileStream Lock(string path)
{
    for (int i = 0; ; i++)
    {
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException) when (i < 400)
        {
            Thread.Sleep(25);
        }
    }
}
