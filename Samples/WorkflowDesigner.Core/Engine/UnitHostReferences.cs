using AITaskAgent.LLM.Steps;
using System.Reflection;

namespace WorkflowDesigner.Core.Engine;

/// <summary>
/// The host assemblies the designer adds to the references of a package's C# unit, besides the framework's allowlist
/// (<c>UnitReferences</c> in AITaskAgent.Extensions.CSharp), so that a hook for any slot of the designer's catalog compiles: today
/// <c>AITaskAgent.Extensions.Llm</c> (the arguments of <see cref="LlmStepHooks"/>). A closed list, like the allowlist, never "whatever
/// the process has loaded": ASP.NET, <c>System.Diagnostics.Process</c>, <c>System.Net.*</c>... stay out of the unit.
/// </summary>
/// <remarks>
/// The files are the host's own assemblies. The unit's load context does not load them again: the designer gives it
/// <c>SharedAssemblySet.HostWins</c> as <c>CSharpCompileOptions.IsSharedAssembly</c>, so a reference to a shared assembly resolves to the
/// default context whatever the file is called, and the unit's types are the host's (a hook taking <c>ToolLimitArgs</c> binds to its slot).
/// </remarks>
internal static class UnitHostReferences
{
    // One type per assembly offered to the unit. Add here, and only here, an assembly whose types a hook slot shows.
    private static readonly Assembly[] Offered = [.. new[] { typeof(LlmStepHooks) }.Select(t => t.Assembly).Distinct()];

    /// <summary>Simple names of the offered assemblies (what <see cref="HookStubs"/> counts as reachable from the unit).</summary>
    public static IReadOnlySet<string> AssemblyNames { get; } =
        new HashSet<string>(Offered.Where(a => a.Location.Length > 0).Select(a => a.GetName().Name!), StringComparer.Ordinal);

    /// <summary>
    /// The files to pass as <c>CSharpCompileOptions.AdditionalReferences</c>. An assembly without a file (single-file host) is skipped.
    /// </summary>
    public static IReadOnlyList<string> Files()
        => [.. Offered.Select(a => a.Location).Where(l => l.Length > 0 && File.Exists(l))];
}
