using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AITaskAgent.FileTools.CodeItems;

/// <summary>
/// The built-in locator of <c>view_code_item</c>: parses the file as C# with Roslyn and takes, for each part of the node
/// path, the first type, method, property or field with that name. It answers for every file, as the tool always did,
/// so it goes last. Overloads are told apart: a method name with several declarations returns all of them (the tool
/// lists them), and a parameter list picks one, e.g. <c>Order.Total(int,string)</c> (parameter types as written in the
/// source, compared without spaces).
/// </summary>
public sealed class CSharpCodeItemLocator : ICodeItemLocator
{
    /// <summary>Shared instance of the Roslyn-based locator.</summary>
    public static CSharpCodeItemLocator Instance { get; } = new();

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<CodeItemLookup>?> LocateAsync(CodeItemRequest request, CancellationToken cancellationToken)
    {
        var root = CSharpSyntaxTree.ParseText(request.SourceText, cancellationToken: cancellationToken).GetRoot(cancellationToken);
        List<string>? available = null;

        var lookups = new List<CodeItemLookup>(request.NodePaths.Count);
        foreach (var nodePath in request.NodePaths)
        {
            var nodes = FindNodes(root, nodePath, out var pathWithoutParameters);
            if (nodes.Count == 0)
            {
                lookups.Add(CodeItemLookup.NotFound(available ??= DiscoverAvailableNodes(root)));
                continue;
            }

            if (nodes.Count == 1)
            {
                lookups.Add(CodeItemLookup.Found(ToMatch(nodes[0], nodePath: null, withCode: true)));
                continue;
            }

            // Overloads: listed by the node path that picks each one, without code.
            lookups.Add(new CodeItemLookup(
                [.. nodes.Select(n => ToMatch(n, pathWithoutParameters + ParameterKey((BaseMethodDeclarationSyntax)n), withCode: false))],
                []));
        }

        return ValueTask.FromResult<IReadOnlyList<CodeItemLookup>?>(lookups);
    }

    private static CodeItemMatch ToMatch(SyntaxNode node, string? nodePath, bool withCode)
    {
        var lineSpan = node.GetLocation().GetLineSpan();
        return new CodeItemMatch
        {
            StartLine = lineSpan.StartLinePosition.Line + 1,
            EndLine = lineSpan.EndLinePosition.Line + 1,
            NodePath = nodePath,
            Detail = node is MethodDeclarationSyntax m
                ? $"{m.ReturnType.ToString().Trim()} {m.Identifier.Text}{m.TypeParameterList}{SingleSpaced(m.ParameterList.ToString())}"
                : null,
            Code = withCode ? node.ToFullString().Trim() : null
        };
    }

    /// <summary>
    /// The declarations <paramref name="nodePath"/> names: none, one, or several method overloads. A trailing
    /// <c>(type,type)</c> keeps only the overload with those parameter types.
    /// </summary>
    private static List<SyntaxNode> FindNodes(SyntaxNode root, string nodePath, out string pathWithoutParameters)
    {
        // The parameter list may hold dots (System.String), so it is cut off before splitting the path.
        string? parameters = null;
        pathWithoutParameters = nodePath.Trim();
        var paren = pathWithoutParameters.IndexOf('(');
        if (paren >= 0 && pathWithoutParameters.EndsWith(')'))
        {
            parameters = Canonical(pathWithoutParameters[(paren + 1)..^1]);
            pathWithoutParameters = pathWithoutParameters[..paren].TrimEnd();
        }

        var parts = pathWithoutParameters.Split('.');
        SyntaxNode current = root;

        foreach (var part in parts)
        {
            // Try to find a type declaration (class, struct, interface, record)
            var typeDecl = current.DescendantNodes()
                .OfType<TypeDeclarationSyntax>()
                .FirstOrDefault(t => t.Identifier.Text == part);

            if (typeDecl != null)
            {
                current = typeDecl;
                continue;
            }

            // Methods: every overload, the type's own members first (a nested type's method of the same name is not an
            // overload); only when the type has none, any method below it, as before.
            var methods = (current is TypeDeclarationSyntax type
                    ? type.Members.OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.Text == part).ToList()
                    : [])
                is { Count: > 0 } own
                    ? own
                    : current.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m => m.Identifier.Text == part).ToList();

            if (methods.Count > 0)
            {
                if (parameters != null)
                    return [.. methods.Where(m => ParameterTypes(m) == parameters)];
                if (current is not TypeDeclarationSyntax && methods.Count > 1)
                {
                    // Searching the whole file by a bare name: methods of different types are not overloads of each
                    // other; the first one wins, as before.
                    return [methods[0]];
                }

                return [.. methods];
            }

            // Try to find a property
            var property = current.DescendantNodes()
                .OfType<PropertyDeclarationSyntax>()
                .FirstOrDefault(p => p.Identifier.Text == part);

            if (property != null)
            {
                return [property];
            }

            // Try to find a field
            var field = current.DescendantNodes()
                .OfType<FieldDeclarationSyntax>()
                .FirstOrDefault(f => f.Declaration.Variables.Any(v => v.Identifier.Text == part));

            if (field != null)
            {
                return [field];
            }

            // Not found
            return [];
        }

        return [current];
    }

    /// <summary>
    /// The parameter types of <paramref name="method"/> as written, without modifiers (<c>ref</c>, <c>this</c>…), in the
    /// <see cref="Canonical"/> form: <c>int,List&lt;string&gt;</c>.
    /// </summary>
    private static string ParameterTypes(BaseMethodDeclarationSyntax method) =>
        Canonical(string.Join(",", method.ParameterList.Parameters.Select(p => p.Type?.ToString() ?? "")));

    /// <summary>The <c>(…)</c> suffix that picks <paramref name="method"/> among its overloads.</summary>
    private static string ParameterKey(BaseMethodDeclarationSyntax method) => $"({ParameterTypes(method)})";

    /// <summary>
    /// <paramref name="text"/> with single spaces and none next to punctuation, so <c>int, Dictionary&lt;string, int&gt;</c>
    /// and <c>int,Dictionary&lt;string,int&gt;</c> compare equal.
    /// </summary>
    private static string Canonical(string text) =>
        System.Text.RegularExpressions.Regex.Replace(SingleSpaced(text), @" ?([,<>\[\]()?*]) ?", "$1");

    /// <summary><paramref name="text"/> with every run of whitespace as one space, trimmed.</summary>
    private static string SingleSpaced(string text) =>
        string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static List<string> DiscoverAvailableNodes(SyntaxNode root)
    {
        var nodes = new List<string>();

        // Find all type declarations
        foreach (var typeDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            nodes.Add(typeDecl.Identifier.Text);

            // Find members within this type
            foreach (var member in typeDecl.Members)
            {
                var memberName = member switch
                {
                    MethodDeclarationSyntax method => method.Identifier.Text,
                    PropertyDeclarationSyntax property => property.Identifier.Text,
                    FieldDeclarationSyntax field => field.Declaration.Variables.FirstOrDefault()?.Identifier.Text,
                    _ => null
                };

                if (memberName != null)
                {
                    nodes.Add($"{typeDecl.Identifier.Text}.{memberName}");
                }
            }
        }

        return nodes.Take(20).ToList(); // Limit to first 20 to avoid overwhelming output
    }
}
