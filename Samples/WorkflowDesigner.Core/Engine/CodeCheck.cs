using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AITaskAgent.CSharp;
using AITaskAgent.Script.Hosting;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesigner.Core.Engine;

/// <summary>One problem found by <see cref="CodeCompletion.CheckCSharpAsync"/> or <see cref="CodeCompletion.CheckJavaScriptAsync"/>.</summary>
/// <param name="Severity"><c>error</c> or <c>warning</c>.</param>
/// <param name="Message">The message (the compiler's or the worker's first line).</param>
/// <param name="Line">1-based line in the checked text; null when the problem is not in it (another file of the unit, a library it loads with).</param>
/// <param name="Column">1-based column, when known.</param>
/// <param name="File">Where it is when it is not the checked text (<c>schema:&lt;name&gt;</c>, <c>scripts/&lt;other&gt;.js</c>); null for the checked text.</param>
/// <param name="Code">The compiler id (<c>CS0103</c>, <c>WFCS001</c>) or <c>script_syntax</c>, <c>js_function</c>, <c>js_load</c>.</param>
public sealed record CodeCheckDiagnostic(
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("line")] int? Line = null,
    [property: JsonPropertyName("column")] int? Column = null,
    [property: JsonPropertyName("file")] string? File = null,
    [property: JsonPropertyName("code")] string? Code = null);

/// <summary>
/// What checking a text of the code editor gave (<c>POST /api/packages/{id}/code/check</c>, architecture §14.7): <see cref="Ok"/> when there is no
/// error (warnings do not count), the problems, and for a JavaScript library the functions it exports.
/// </summary>
public sealed record CodeCheckResult(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("diagnostics")] IReadOnlyList<CodeCheckDiagnostic> Diagnostics)
{
    /// <summary>JavaScript only: the functions the library exports, sorted (null for C#, or when the library did not load).</summary>
    [JsonPropertyName("exports")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Exports { get; init; }

    /// <summary>The result of a list of problems.</summary>
    public static CodeCheckResult Of(IReadOnlyList<CodeCheckDiagnostic> diagnostics, IReadOnlyList<string>? exports = null)
        => new(diagnostics.All(d => d.Severity != "error"), diagnostics) { Exports = exports };
}

public sealed partial class CodeCompletion
{
    /// <summary>
    /// Checks <paramref name="shared"/> as the package's <c>csharp/shared.cs</c> without saving it: the package's unit (its schemas and locked
    /// NuGet packages) is compiled with this text in place of the saved one, by Roslyn, in memory; nothing is written, loaded or run. Step bodies
    /// are not part of it. Problems in the shared file carry its line and column; the rest carry their file.
    /// </summary>
    public async Task<CodeCheckResult> CheckCSharpAsync(IPackageFolder package, string shared, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(shared);
        IReadOnlyList<CSharpDiagnostic> found = await _units.CheckSharedAsync(package, shared, cancellationToken);
        return CodeCheckResult.Of([.. found.Select(d =>
        {
            bool here = d.File == CSharpUnitSources.SharedPath;
            return new CodeCheckDiagnostic(d.IsError ? "error" : "warning", $"{d.Id}: {d.Message}", here ? d.Line : null, here ? d.Column : null, here ? null : d.File, d.Id);
        })]);
    }

    /// <summary>
    /// Checks <paramref name="text"/> as the package's library <paramref name="library"/> without saving it, as a run would compile it: joined with
    /// the other libraries of the run's catalog in one bundle and compiled in a script worker (never in this process); the worker then lists what the
    /// library exports by loading it in a throwaway context with the run's limits. With <paramref name="function"/>, a library that does not export
    /// it is an error.
    /// </summary>
    public Task<CodeCheckResult> CheckJavaScriptAsync(IPackageFolder package, string library, string text, string? function, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrEmpty(library);
        ArgumentNullException.ThrowIfNull(text);
        return PackageScripts.CheckLibraryAsync(_options, package, library, text, function, cancellationToken);
    }

    /// <summary>
    /// Checks <paramref name="code"/> as the body of the <c>CSharpStep</c> <paramref name="stepId"/> without saving it (<c>POST
    /// /api/packages/{id}/code/check-step</c>): the method a run generates for the step, compiled by Roslyn in memory over the package's unit (its
    /// saved <c>csharp/shared.cs</c>, schemas and locked NuGet packages); nothing is written, loaded or run. Problems of the body carry the line and
    /// column inside <paramref name="code"/>; the rest (the shared file, a schema) carry their file and, in the message, their line.
    /// </summary>
    public async Task<CodeCheckResult> CheckCSharpStepAsync(IPackageFolder package, string stepId, string code, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrEmpty(stepId);
        ArgumentNullException.ThrowIfNull(code);
        IReadOnlyList<CSharpDiagnostic> found = await _units.CheckStepAsync(package, stepId, code, cancellationToken);
        return CodeCheckResult.Of([.. found.Select(d =>
        {
            bool here = d.StepId == stepId;
            string where = !here && d.File != null && d.Line is { } line ? $" (línea {line})" : string.Empty;
            return new CodeCheckDiagnostic(
                d.IsError ? "error" : "warning", $"{d.Id}: {d.Message}{where}", here ? d.CodeLine : null, here && d.CodeLine != null ? d.Column : null, here ? null : d.File, d.Id);
        })]);
    }

    /// <summary>
    /// Checks <paramref name="script"/> as the code of the <c>ScriptStep</c> <paramref name="stepId"/> without saving it (<c>POST
    /// /api/packages/{id}/code/check-step</c>), as a run would compile it: the step's function in one bundle with the libraries of the run's
    /// catalog, compiled in a script worker (never in this process) and not run. With <paramref name="uses"/> (the step's <c>uses</c>; and
    /// <paramref name="allow"/>, its <c>allow</c>) the static hints of the validation are added: unknown names, a <c>require</c> or a
    /// <c>host.x.y(</c> that is not declared.
    /// </summary>
    public Task<CodeCheckResult> CheckJavaScriptStepAsync(
        IPackageFolder package, string stepId, string script, IReadOnlyList<string>? uses = null, IReadOnlyList<string>? allow = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrEmpty(stepId);
        ArgumentNullException.ThrowIfNull(script);
        return PackageScripts.CheckStepAsync(_options, package, stepId, script, uses, allow, cancellationToken);
    }

    /// <summary>The 1-based line and column of the first <c>:line:column</c> in a worker's message.</summary>
    internal static (int? Line, int? Column) PositionIn(string message)
    {
        Match match = Position().Match(message);
        return match.Success
            ? (int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture))
            : (null, null);
    }

    [GeneratedRegex(@":(\d+):(\d+)")]
    private static partial Regex Position();
}
