using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Hooks;

namespace AITaskAgent.CSharp;

/// <summary>The method a unit compiled for a <c>CSharpStep</c>.</summary>
public delegate Task<IStepResult> CSharpStepMethod(StepCall call);

/// <summary>
/// The compiled code of a package as the <c>CSharpStep</c>s see it: one method per step id. Registered in the engine's
/// services by the host that compiled it (see <see cref="CSharpServiceCollectionExtensions.AddCSharpUnit"/>).
/// </summary>
public interface ICSharpUnit
{
    /// <summary>The method of step <paramref name="stepId"/>.</summary>
    bool TryGetStep(string stepId, out CSharpStepMethod method);
}

/// <summary>A hook, validator or result validator a unit declares.</summary>
/// <param name="Name"><c>Class.Method</c>, or the <c>Name</c> of its <c>[Hook]</c> when it sets one.</param>
/// <param name="Kind">What it is.</param>
/// <param name="Delegate">The method as a delegate.</param>
/// <param name="Description">The attribute's description.</param>
public sealed record UnitHook(string Name, HookKind Kind, Delegate Delegate, string? Description);

/// <summary>A class of the unit marked <see cref="ResponseTypeAttribute"/>.</summary>
/// <param name="Name">Schema name.</param>
/// <param name="Type">The class.</param>
/// <param name="Schema">Its schema, or null when it cannot be described.</param>
public sealed record UnitResponseType(string Name, Type Type, NJsonSchema.JsonSchema? Schema);

/// <summary>The kind of unit code a <see cref="ICSharpExecutionPolicy"/> is asked about.</summary>
public enum CSharpExecutionKind
{
    /// <summary>The method of a <c>CSharpStep</c>, asked when the step executes.</summary>
    Step,

    /// <summary>A <c>[Hook]</c> method bound to a slot of <c>hooks:</c>, asked when the pipeline is built.</summary>
    Hook,

    /// <summary>A <c>[Validator]</c> method named in <c>validators:</c>, asked when the pipeline is built.</summary>
    Validator,

    /// <summary>A <c>[ResultValidator]</c> method named in <c>resultValidators:</c>, asked when the pipeline is built.</summary>
    ResultValidator,
}

/// <summary>Code of a C# unit that is about to be handed out to run, as a <see cref="ICSharpExecutionPolicy"/> sees it.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="Name">The step's name (its YAML <c>id</c>) for <see cref="CSharpExecutionKind.Step"/>; otherwise the registry name of the
/// member (<c>Class.Method</c>, or the <c>Name</c> of its <c>[Hook]</c>).</param>
/// <param name="Package">The package name the unit was registered with (<see cref="CSharpServiceCollectionExtensions.AddCSharpUnit"/>); null
/// when the <see cref="ICSharpUnit"/> was registered some other way.</param>
public sealed record CSharpExecution(CSharpExecutionKind Kind, string Name, string? Package);

/// <summary>
/// Decides whether a run may execute the code of a C# unit. Without one the code runs (framework use); the designer registers one after the
/// host's own services (as it does for <c>ExecStep</c>). It is resolved from the provider when it is asked, so the order of registration
/// does not matter.
/// </summary>
/// <remarks>
/// Every kind of unit code asks it before it can run: <c>CSharpStep</c> when the step executes (a denial is the step's error), and the
/// unit's hooks, validators and result validators when the YAML binds them (a denial makes the pipeline fail to build with the reason; hooks
/// of other sources are not affected, and listing the registry does not ask).
/// </remarks>
public interface ICSharpExecutionPolicy
{
    /// <summary>Null to allow <paramref name="request"/>; otherwise why it is denied.</summary>
    string? Deny(CSharpExecution request);
}
