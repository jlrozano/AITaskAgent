using WorkflowDesigner.Core.Catalog;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// The structured shape of a hook slot (return type, parameters), from which the designer writes a method for the slot. Since 2026-10-23 an
/// around slot is written in its "after" form (no <c>next</c>); the around form is still listed among the signatures the engine binds.
/// </summary>
public sealed class HookSlotShapeTests
{
    private static readonly StepCatalog Catalog = StepCatalog.Create(new WorkflowDesignerOptions { Workspace = Path.GetTempPath() });

    private static HookSlotDto Slot(string step, string name)
        => Assert.Single(Assert.Single(Catalog.Catalog.Steps, s => s.Tag == step).HookSlots!, h => h.Name == name);

    [Fact]
    public void A_notification_slot_returns_a_task_and_takes_its_arguments()
    {
        HookSlotDto slot = Slot("GroupStep", "onFinalize");

        Assert.Equal("Task", slot.ReturnType);
        HookParameterDto parameter = Assert.Single(slot.Parameters!);
        Assert.Equal(("FinalizeArgs", "args"), (parameter.Type, parameter.Name));
        Assert.True(slot.UnitCompatible);
        Assert.Equal(["Func<FinalizeArgs, Task>"], slot.Signatures);
    }

    [Fact]
    public void An_around_slot_is_written_without_next_and_returns_a_task()
    {
        HookSlotDto slot = Slot("GroupStep", "postProcess");

        Assert.Equal("Task", slot.ReturnType);
        Assert.Equal(["PostProcessArgs args"], slot.Parameters!.Select(p => $"{p.Type} {p.Name}"));
        Assert.Equal("Func<PostProcessArgs, Task>", slot.Signature);
        Assert.Equal(["Func<PostProcessArgs, Task>", "HookAround<PostProcessArgs, IStepResult>"], slot.Signatures);
    }

    [Fact]
    public void The_llm_around_slots_take_their_arguments_qualified_and_list_the_around_form_too()
    {
        HookSlotDto parse = Slot("LlmStep", "parseResponse");

        Assert.Equal("Task", parse.ReturnType);
        Assert.Equal("global::AITaskAgent.LLM.Steps.ParseResponseArgs", Assert.Single(parse.Parameters!).Type);
        Assert.Equal(["Func<ParseResponseArgs, Task>", "HookAround<ParseResponseArgs, (IStepResult, string)>"], parse.Signatures);
        Assert.Equal("Task", Slot("LlmStep", "buildUserMessage").ReturnType);
        Assert.True(parse.UnitCompatible);
    }

    [Fact]
    public void A_type_outside_the_units_imports_is_qualified_and_reachable_through_the_host_references()
    {
        HookSlotDto slot = Slot("LlmStep", "onToolLimit");

        Assert.Equal("Task<global::AITaskAgent.LLM.Steps.ToolLimitDecision>", slot.ReturnType);
        Assert.Equal("global::AITaskAgent.LLM.Steps.ToolLimitArgs", Assert.Single(slot.Parameters!).Type);
        // AITaskAgent.Extensions.Llm is not in the framework's allowlist; the designer adds it (UnitHostReferences).
        Assert.True(slot.UnitCompatible);
    }
}
