using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;

namespace WorkflowDesigner.Core.Catalog;

/// <summary>The C# a package carries as a reviewer has to see it: the code itself, its length and its hash.</summary>
/// <param name="StepId">The step's id; <c>null</c> for the shared declarations (<c>csharp/shared.cs</c>).</param>
/// <param name="Code">The code.</param>
/// <param name="LineCount">Number of lines.</param>
/// <param name="Sha256">SHA-256 (lower-case hex) of the code with <c>\n</c> line ends.</param>
public sealed record CSharpCodeSummary(string? StepId, string Code, int LineCount, string Sha256);

/// <summary>What a package's C# is, for trust and for the CLI's notices: each <c>CSharpStep</c>'s code and the shared file.</summary>
/// <param name="Steps">The steps' code, in document order.</param>
/// <param name="Shared">The shared declarations, when the package has them.</param>
public sealed record PackageCSharp(IReadOnlyList<CSharpCodeSummary> Steps, CSharpCodeSummary? Shared)
{
    /// <summary>True when there is nothing to review.</summary>
    public bool IsEmpty => Steps.Count == 0 && Shared == null;

    /// <summary>
    /// What goes into the trust hash, in a stable order (moving a step changes nothing): each step id with the hash of its code, and the
    /// hash of the shared file. Not the code itself (the hash stands for it).
    /// </summary>
    public IEnumerable<string> Canonical()
        => Steps.Select(s => $"step:{s.StepId}:{s.Sha256}").Order(StringComparer.Ordinal).Concat(Shared == null ? [] : [$"shared:{Shared.Sha256}"]);
}

/// <summary>
/// Finds the <see cref="AITaskAgent.CSharp.CSharpStep"/>s of a workflow (nested ones and those inserted from templates included: whatever
/// <see cref="WorkflowDocument.AllSteps"/> reaches) and summarizes them with the package's shared file. Shared by the trust of the web host,
/// the CLI's <c>package info</c> and the notices of <c>run</c>/<c>validate</c>.
/// </summary>
public static class CSharpCode
{
    /// <summary>The C# of <paramref name="document"/> and <paramref name="shared"/> (the text of <c>csharp/shared.cs</c>, or null).</summary>
    public static PackageCSharp Find(WorkflowDocument? document, StepCatalog catalog, string? shared)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        List<CSharpCodeSummary> steps = [];
        if (document != null)
        {
            foreach (StepNode step in document.AllSteps())
            {
                if (catalog.Find(step.Type) is { } info && StepCatalog.IsCSharpStep(info.Type))
                {
                    steps.Add(Summarize(step.Id, CodeOf(step) ?? string.Empty));
                }
            }
        }

        return new PackageCSharp(steps, string.IsNullOrWhiteSpace(shared) ? null : Summarize(null, shared));
    }

    /// <summary>The <c>code</c> property of a step, or null.</summary>
    public static string? CodeOf(StepNode step)
        => step.Properties["code"] is JsonValue value && value.TryGetValue(out string? code) ? code : null;

    internal static CSharpCodeSummary Summarize(string? stepId, string code)
    {
        string normalized = code.Replace("\r\n", "\n", StringComparison.Ordinal);
        int lines = normalized.Length == 0 ? 0 : normalized.TrimEnd('\n').Split('\n').Length;
        return new CSharpCodeSummary(stepId, normalized, lines, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))));
    }
}
