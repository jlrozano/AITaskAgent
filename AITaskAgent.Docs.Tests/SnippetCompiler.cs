using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AITaskAgent.Docs.Tests;

/// <summary>
/// A piece of C# to compile, with the document position its first line maps to and, for <c>in</c>, the headers the code is
/// wrapped in, outermost first (<c>class MyTool : LlmTool</c>, then <c>string Describe()</c> for statements of a method body).
/// </summary>
internal sealed record SourcePart(string Code, string File, int Line, IReadOnlyList<string>? Wrappers = null);

/// <summary>
/// Compiles documentation snippets with Roslyn against the libraries this project references.
/// </summary>
/// <remarks>
/// A snippet made of statements and type declarations compiles as a normal file (top-level statements first, then the types,
/// whatever their order in the document). A snippet with loose members (a method, a field or a property outside a type) compiles
/// as a script submission, where such members are legal. Diagnostics carry the document positions through <c>#line</c>.
/// Every error fails, and so does the use of an obsolete member: a document must not teach it.
/// </remarks>
internal sealed class SnippetCompiler
{
    /// <summary>
    /// What a new project brings: the implicit usings of the SDK and of the Web SDK, and the namespaces of the libraries. A snippet
    /// that writes a using of a namespace that does not exist still fails.
    /// </summary>
    private static readonly string[] SdkUsings =
    [
        "System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http", "System.Threading",
        "System.Threading.Tasks", "Microsoft.Extensions.Configuration", "Microsoft.Extensions.DependencyInjection",
        "Microsoft.Extensions.Hosting", "Microsoft.Extensions.Logging", "Microsoft.AspNetCore.Builder", "Microsoft.AspNetCore.Http",
    ];

    /// <summary>Warnings that fail a snippet: obsolete members (CS0612, CS0618) and the framework's own obsolete facade (AITASK001).</summary>
    private static readonly HashSet<string> FailingWarnings = ["CS0612", "CS0618", "AITASK001"];

    private static readonly Lazy<SnippetCompiler> LazyShared = new(() => new SnippetCompiler());

    private readonly ImmutableArray<MetadataReference> _references;
    private readonly CSharpParseOptions _regular = new(LanguageVersion.Preview, DocumentationMode.None, SourceCodeKind.Regular);
    private readonly CSharpParseOptions _script = new(LanguageVersion.Preview, DocumentationMode.None, SourceCodeKind.Script);

    private SnippetCompiler()
    {
        var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        _references = [.. tpa.Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))];
        GlobalUsings = [.. SdkUsings, .. LibraryNamespaces(tpa)];
    }

    public static SnippetCompiler Shared => LazyShared.Value;

    public ImmutableArray<string> GlobalUsings { get; }

    public ImmutableArray<MetadataReference> References => _references;

    /// <summary>Compiles the parts as one unit and returns the diagnostics that fail it, formatted with their document position.</summary>
    public IReadOnlyList<string> Compile(IReadOnlyList<SourcePart> parts)
    {
        var usings = new StringBuilder();
        var statements = new StringBuilder();
        var members = new StringBuilder();
        var types = new StringBuilder();
        var all = new StringBuilder();
        var script = false;

        foreach (var part in parts)
        {
            var code = part.Code;
            if (part.Wrappers is { Count: > 0 } wrappers)
            {
                // The block's usings stay outside the wrappers: they are blanked in place (newlines kept, so positions hold) and
                // emitted with the other usings.
                var raw = (CompilationUnitSyntax)CSharpSyntaxTree.ParseText(code, _regular).GetRoot();
                foreach (var u in raw.Usings)
                {
                    Append(usings, u, part);
                }
                if (raw.Usings.Count > 0)
                {
                    var end = raw.Usings[^1].FullSpan.End;
                    code = new string([.. code[..end].Select(c => c == '\n' ? '\n' : ' ')]) + code[end..];
                }
                // The headers and their braces are on the same generated lines as the code's first and last line, so positions hold.
                code = string.Concat(wrappers.Select(w => $"{w} {{ ")) + code + "\n" + new string('}', wrappers.Count);
            }
            // Classified on a regular parse: a script parse would read a top-level 'using var x = ...;' as a using directive.
            var tree = CSharpSyntaxTree.ParseText(code, _regular);
            var root = (CompilationUnitSyntax)tree.GetRoot();

            foreach (var u in root.Usings)
            {
                Append(usings, u, part);
            }
            foreach (var member in root.Members)
            {
                if (member is FileScopedNamespaceDeclarationSyntax fileScoped)
                {
                    // Several parts may each declare their file-scoped namespace: one file cannot, so each becomes a block namespace.
                    AppendBlockNamespace(types, fileScoped, part);
                    AppendBlockNamespace(all, fileScoped, part);
                    continue;
                }
                var target = member switch
                {
                    // A method written without modifiers parses as a local function; it is a loose member of the example all the same.
                    GlobalStatementSyntax { Statement: LocalFunctionStatementSyntax } => members,
                    GlobalStatementSyntax => statements,
                    BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or BaseNamespaceDeclarationSyntax => types,
                    _ => members,
                };
                if (target == members)
                {
                    script = true;
                }
                Append(target, member, part);
                Append(all, member, part);
            }
            foreach (var attributes in root.AttributeLists)
            {
                Append(types, attributes, part);
            }
        }

        Compilation compilation;
        if (script)
        {
            var source = usings.ToString() + all;
            var tree = CSharpSyntaxTree.ParseText(source, _script);
            compilation = CSharpCompilation.CreateScriptCompilation(
                "Snippet", tree, _references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, usings: GlobalUsings,
                    nullableContextOptions: NullableContextOptions.Enable));
        }
        else
        {
            var source = usings.ToString() + statements + types;
            var global = string.Join('\n', GlobalUsings.Select(u => $"global using {u};"));
            compilation = CSharpCompilation.Create(
                "Snippet",
                [CSharpSyntaxTree.ParseText(global, _regular), CSharpSyntaxTree.ParseText(source, _regular)],
                _references,
                new CSharpCompilationOptions(
                    statements.Length > 0 ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary,
                    nullableContextOptions: NullableContextOptions.Enable,
                    allowUnsafe: true));
        }

        return [.. compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error
                || (d.Severity == DiagnosticSeverity.Warning && FailingWarnings.Contains(d.Id)))
            .Select(Format)];
    }

    private static void AppendBlockNamespace(StringBuilder target, FileScopedNamespaceDeclarationSyntax ns, SourcePart part)
    {
        target.Append("namespace ").Append(ns.Name).Append("\n{\n");
        foreach (var u in ns.Usings)
        {
            Append(target, u, part);
        }
        foreach (var m in ns.Members)
        {
            Append(target, m, part);
        }
        target.Append("}\n");
    }

    private static void Append(StringBuilder target, SyntaxNode node, SourcePart part)
    {
        var line = node.SyntaxTree.GetLineSpan(node.FullSpan).StartLinePosition.Line;
        target.Append("#line ").Append(part.Line + line).Append(" \"").Append(part.File).Append("\"\n");
        target.Append(node.ToFullString());
        target.Append('\n');
    }

    private static string Format(Diagnostic d)
    {
        var span = d.Location.GetMappedLineSpan();
        var where = span.HasMappedPath || span.Path.Length > 0
            ? $"{span.Path}:{span.StartLinePosition.Line + 1}:{span.StartLinePosition.Character + 1}"
            : "(generated)";
        return $"{where}: {d.Id}: {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}";
    }

    private static IEnumerable<string> LibraryNamespaces(string[] tpa)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in tpa)
        {
            var file = Path.GetFileNameWithoutExtension(path);
            if (!IsLibrary(file))
            {
                continue;
            }
            var assembly = System.Reflection.Assembly.LoadFrom(path);
            foreach (var type in assembly.GetExportedTypes())
            {
                if (type.Namespace != null)
                {
                    names.Add(type.Namespace);
                }
            }
        }
        return names;
    }

    /// <summary>The assemblies of the published libraries and of the designer's core (the projects this one references).</summary>
    public static bool IsLibrary(string assemblyName) =>
        (assemblyName.StartsWith("AITaskAgent.", StringComparison.Ordinal) && assemblyName != "AITaskAgent.Docs.Tests")
        || assemblyName is "FileTools" or "McpIntegration" or "OpenAILLmService" or "OllamaLlmService" or "GeminiLlmService"
            or "ClaudeCodeLlmService" or "CopilotCliLlmService" or "WorkflowDesigner.Core";
}
