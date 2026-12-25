namespace AITaskAgent.Core.Attributes;

/// <summary>
/// Gives an <see cref="AITaskAgent.Core.Abstractions.IStepValidator"/> class a tag name (e.g. <c>!JsValidator</c>),
/// mirroring the <see cref="StepTagAttribute"/> pattern for validators.
/// No framework component reads it at present: the YAML pipeline factory does not discover validators by it.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public sealed class ValidatorTagAttribute(string tagName) : Attribute
{
    /// <summary>The YAML tag name used to identify this validator type.</summary>
    public string TagName { get; } = tagName;
}
