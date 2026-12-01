using AITaskAgent.Core.Hooks;
using AITaskAgent.CSharp;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Execution;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// The stub the designer writes for a hook slot, compiled for real in the package's C# unit: every compatible slot of the catalog, the LLM
/// slots through the host references the designer adds (<see cref="UnitHostReferences"/>), and the limits of that list.
/// </summary>
public sealed class HookStubCompileTests
{
    private static readonly Regex Qualified = new(@"global::((?:[A-Za-z_]\w*\.)+)([A-Za-z_]\w*)", RegexOptions.CultureInvariant);

    /// <summary>The method the client writes for a slot (<c>buildStub</c> in <c>src/domain/hookStub.ts</c>), opened by the slot's structure header.</summary>
    private static string Stub(HookSlotDto slot, string method)
    {
        string header = string.Concat(slot.Header!.Split('\n').Select(l => "    " + l + "\n"));
        string parameters = string.Join(", ", slot.Parameters!.Select(p => $"{p.Type} {p.Name}"));
        string body = slot.ReturnType == "Task" ? "return Task.CompletedTask;" : "throw new NotImplementedException();";
        return $"{header}    [Hook]\n    public static {slot.ReturnType} {method}({parameters})\n    {{\n        {body}\n    }}\n";
    }

    /// <summary>What the client does on insertion (<c>importNamespaces</c>): <c>using Ns;</c> on top and the simple name in the method.</summary>
    private static string WithUsings(string unit)
    {
        SortedSet<string> namespaces = new(StringComparer.Ordinal);
        string body = Qualified.Replace(unit, m =>
        {
            namespaces.Add(m.Groups[1].Value.TrimEnd('.'));
            return m.Groups[2].Value;
        });
        return string.Concat(namespaces.Select(n => $"using {n};\n")) + "\n" + body;
    }

    /// <summary>Every slot of the catalog with the delegate type its stub is written in (the after form of an around slot), and the method name its stub gets.</summary>
    private static List<(string Step, HookSlotDto Slot, Type Delegate, string Method)> Slots(TestWorkspace ws)
    {
        List<(string, HookSlotDto, Type, string)> slots = [];
        foreach (StepTypeDto step in ws.Catalog.Catalog.Steps.Where(s => s.HookSlots is { Count: > 0 }))
        {
            Type type = ws.Catalog.Find(step.Tag)!.Type;
            Dictionary<string, Type> delegates = HookSlots.For(type).ToDictionary(h => h.Name, h => h.AfterType ?? h.DelegateType, StringComparer.OrdinalIgnoreCase);
            foreach (HookSlotDto slot in step.HookSlots!)
            {
                slots.Add((step.Tag, slot, delegates[slot.Name], $"{Regex.Replace(step.Tag, @"\W", "_")}_{slot.Name}"));
            }
        }

        return slots;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_stub_of_every_compatible_slot_compiles_in_the_unit_and_binds_to_its_slot(bool usings)
    {
        await using TestWorkspace ws = new();
        List<(string Step, HookSlotDto Slot, Type Delegate, string Method)> slots = Slots(ws);
        List<(string Step, HookSlotDto Slot, Type Delegate, string Method)> compatible = [.. slots.Where(s => s.Slot.UnitCompatible == true && s.Slot.ReturnType != null)];

        // Every slot of the built-in steps, the LLM ones included, can be written in the unit.
        Assert.Empty(slots.Where(s => s.Slot.UnitCompatible != true).Select(s => $"{s.Step}.{s.Slot.Name}"));
        Assert.Contains(compatible, s => s.Step == "LlmStep" && s.Slot.Name == "onToolLimit");
        Assert.All(compatible, s => Assert.NotNull(s.Slot.Header));

        StringBuilder unit = new("public static class Hooks\n{\n");
        foreach ((_, HookSlotDto slot, _, string method) in compatible)
        {
            unit.Append(Stub(slot, method));
        }

        unit.Append("}\n");
        string shared = usings ? WithUsings(unit.ToString()) : unit.ToString();
        ws.Store.SaveSharedCSharp(shared);

        using PackageUnit compiled = await new PackageUnits(ws.Options).CompileSharedAsync(ws.Main);

        Assert.True(compiled.Ok, string.Join("\n", compiled.Errors.Select(e => $"{e.Line}: {e.Message}")) + "\n" + shared);
        HookRegistry registry = new();
        foreach (UnitHook hook in compiled.Unit!.Hooks)
        {
            registry.Add(hook.Name, hook.Kind, hook.Delegate);
        }

        Assert.All(compatible, s => Assert.True(
            registry.TryGet("Hooks." + s.Method, HookKind.Hook, s.Delegate, out _), $"{s.Step}.{s.Slot.Name} does not bind to {s.Delegate}"));
    }

    [Fact]
    public async Task A_unit_hook_of_an_llm_slot_binds_and_runs_with_the_hosts_types()
    {
        await using TestWorkspace ws = new(respond: _ => "fine");
        ws.UseScriptedEnvironment();
        ws.Store.SaveSharedCSharp("""
            using AITaskAgent.LLM.Steps;

            public static class Hooks
            {
                [Hook]
                public static async Task<string?> Ask_BuildUserMessage(BuildMessageArgs args, Func<Task<string?>> next)
                    => "[" + args.Step.Name + "] " + await next();

                [Hook]
                public static Task<ToolLimitDecision> Ask_OnToolLimit(ToolLimitArgs args)
                    => Task.FromResult(ToolLimitDecision.FinalAnswer("limit " + args.MaxToolIterations));
            }
            """);

        // Bound by the registry to the host's delegate type, and called: the unit's ToolLimitArgs is the host's.
        using (PackageUnit compiled = await new PackageUnits(ws.Options).CompileSharedAsync(ws.Main))
        {
            Assert.True(compiled.Ok, string.Join("\n", compiled.Errors.Select(e => e.Message)));
            UnitHook hook = Assert.Single(compiled.Unit!.Hooks, h => h.Name == "Hooks.Ask_OnToolLimit");
            Assert.Equal(typeof(AITaskAgent.LLM.Steps.ToolLimitArgs), hook.Delegate.Method.GetParameters()[0].ParameterType);
            Func<AITaskAgent.LLM.Steps.ToolLimitArgs, Task<AITaskAgent.LLM.Steps.ToolLimitDecision>> onToolLimit =
                Assert.IsType<Func<AITaskAgent.LLM.Steps.ToolLimitArgs, Task<AITaskAgent.LLM.Steps.ToolLimitDecision>>>(hook.Delegate);
            AITaskAgent.LLM.Steps.ToolLimitDecision decision = await onToolLimit(new(null!, null!, AITaskAgent.LLM.Steps.ToolLimitReason.IterationLimit, "m", 4));
            Assert.Equal("limit 4", decision.FinalAnswerPrompt);
        }

        // And in a run: the LLM step builds its user message through the hook of the unit.
        WorkflowDocument document = new()
        {
            Name = "hooked-llm",
            Steps =
            [
                new StepNode
                {
                    Id = "Ask",
                    Type = "LlmStep",
                    Hooks = new() { ["buildUserMessage"] = "Hooks.Ask_BuildUserMessage", ["onToolLimit"] = "Hooks.Ask_OnToolLimit" },
                    Properties = new JsonObject { ["userPrompt"] = "Say hi", ["useConversationHistory"] = false }
                }
            ]
        };

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = document, ExecTrusted = true });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(info.Status == RunStatuses.Completed, info.Error);
        Assert.Equal("[Ask] Say hi", Assert.Single(ws.Llm.Requests).User);
    }

    [Theory]
    [InlineData("using System.Diagnostics;\npublic static class P { public static void Go() => Process.Start(\"cmd\"); }", "Process")]
    [InlineData("public static class P { public static object Go() => new System.Net.Http.HttpClient(); }", "Http")]
    [InlineData("public static class P { public static void Go() => System.Console.WriteLine(1); }", "Console")]
    public async Task The_host_references_do_not_open_the_rest_of_the_runtime(string shared, string missing)
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveSharedCSharp(shared);

        using PackageUnit compiled = await new PackageUnits(ws.Options).CompileSharedAsync(ws.Main);

        Assert.False(compiled.Ok);
        Assert.Contains(compiled.Errors, e => e.File == "csharp/shared.cs" && e.Message.Contains(missing, StringComparison.Ordinal));
        Assert.Equal(["AITaskAgent.Extensions.Llm"], UnitHostReferences.AssemblyNames);
    }

    [Fact]
    public void The_host_references_are_the_hosts_own_files()
    {
        // No copy under another name: the unit's load context defers shared assemblies to the host (see UnitHostReferences).
        string file = Assert.Single(UnitHostReferences.Files());
        Assert.Equal(typeof(AITaskAgent.LLM.Steps.LlmStepHooks).Assembly.Location, file);
    }
}
