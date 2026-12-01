using AITaskAgent.CSharp;

namespace WorkflowDesigner.Core.Engine;

/// <summary>
/// The designer's <see cref="ICSharpExecutionPolicy"/>, registered in every run's engine collection after the host's own services (defense
/// in depth: the web host also answers 403 before the run starts). The package's C# runs in this process, so every kind of it (the
/// <c>CSharpStep</c>s when they execute, the unit's hooks and validators when the pipeline binds them) is denied unless the run was started
/// with <c>RunRequest.ExecTrusted</c> (the host checked that the package is trusted, also when it resumes a suspended run; the CLI sets it
/// because whoever launches decides).
/// </summary>
internal sealed class DesignerCSharpPolicy(bool trusted) : ICSharpExecutionPolicy
{
    public string? Deny(CSharpExecution request)
        => trusted ? null : "the package is not trusted to run C# code in this run.";
}
