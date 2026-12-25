using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AITaskAgent.Docs.Tests;

/// <summary>
/// Checks an API summary (a block of declarations without bodies) against the real types of the libraries, by name: each type exists
/// with that kind, arity and base types, and each member exists on it (or on a base type or interface) with that name and, for methods,
/// constructors, indexers, properties and fields, the same parameter count and the same type names (namespaces and nullability of
/// reference types aside).
/// </summary>
internal sealed class SignatureChecker
{
    private static readonly Lazy<SignatureChecker> LazyShared = new(() => new SignatureChecker());

    private readonly Dictionary<string, List<INamedTypeSymbol>> _types = new(StringComparer.Ordinal);

    private SignatureChecker()
    {
        var compilation = CSharpCompilation.Create("Signatures", [], SnippetCompiler.Shared.References);
        foreach (var reference in compilation.References)
        {
            if (compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol assembly && SnippetCompiler.IsLibrary(assembly.Name))
            {
                Index(assembly.GlobalNamespace);
            }
        }
    }

    public static SignatureChecker Shared => LazyShared.Value;

    /// <summary>Returns the mismatches, with document positions; <paramref name="looseMembersOf"/> is the type of members written alone.</summary>
    public IReadOnlyList<string> Check(string code, string file, int line, string? looseMembersOf)
    {
        // An elided body or argument list ('{ ... }', '(...)') reads as an empty one: what is elided is not checked.
        code = code.Replace("...", "/*...*/", StringComparison.Ordinal);
        // Members written alone (with their modifiers) parse as members of a script, not as top-level statements.
        var tree = CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(LanguageVersion.Preview,
            kind: looseMembersOf == null ? SourceCodeKind.Regular : SourceCodeKind.Script));
        var errors = new List<string>();
        string Where(SyntaxNode node) => $"{file}:{line + tree.GetLineSpan(node.Span).StartLinePosition.Line}";

        // A summary may show a type header without its body (CS1514, CS1513), a constant without its value (CS0145) and a
        // constructor outside its type (CS1520, read as a method without return type).
        foreach (var d in tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error && d.Id is not ("CS1513" or "CS1514" or "CS0145" or "CS1520")))
        {
            errors.Add($"{file}:{line + d.Location.GetLineSpan().StartLinePosition.Line}: {d.Id}: {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}");
        }

        var loose = new List<SyntaxNode>();
        foreach (var member in Flatten(((CompilationUnitSyntax)tree.GetRoot()).Members))
        {
            switch (member)
            {
                case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax:
                    CheckType((MemberDeclarationSyntax)member, Candidates((MemberDeclarationSyntax)member), errors, Where);
                    break;
                case GlobalStatementSyntax { Statement: LocalFunctionStatementSyntax f }:
                    loose.Add(f);
                    break;
                case GlobalStatementSyntax g:
                    errors.Add($"{Where(g)}: a statement in an API summary");
                    break;
                default:
                    loose.Add(member);
                    break;
            }
        }

        if (loose.Count > 0)
        {
            if (looseMembersOf == null)
            {
                errors.Add($"{Where(loose[0])}: members outside a type: say whose with 'signatures TypeName'");
            }
            else if (_types.Where(t => t.Key.StartsWith(looseMembersOf + "`", StringComparison.Ordinal)).SelectMany(t => t.Value).ToList()
                     is not { Count: > 0 } owners)
            {
                errors.Add($"{file}: 'signatures {looseMembersOf}': no public type of that name in the libraries");
            }
            else
            {
                CheckMembers(loose, owners, errors, Where);
            }
        }
        return errors;
    }

    private static IEnumerable<MemberDeclarationSyntax> Flatten(IEnumerable<MemberDeclarationSyntax> members) =>
        members.SelectMany(m => m is BaseNamespaceDeclarationSyntax ns ? Flatten(ns.Members) : [m]);

    private List<INamedTypeSymbol> Candidates(MemberDeclarationSyntax type)
    {
        var (name, arity) = NameAndArity(type);
        return _types.TryGetValue($"{name}`{arity}", out var list) ? list : [];
    }

    private void CheckType(MemberDeclarationSyntax type, IReadOnlyList<INamedTypeSymbol> candidates, List<string> errors,
        Func<SyntaxNode, string> where)
    {
        var (name, arity) = NameAndArity(type);
        if (candidates.Count == 0)
        {
            errors.Add($"{where(type)}: no public type '{name}'{(arity > 0 ? $" with {arity} type parameters" : "")} in the libraries");
            return;
        }

        List<string>? best = null;
        foreach (var candidate in candidates)
        {
            var found = new List<string>();
            if (!SameKind(type, candidate))
            {
                found.Add($"{where(type)}: '{name}' is {Kind(candidate)} in the code");
            }
            if (type is BaseTypeDeclarationSyntax { BaseList: { } bases })
            {
                var real = Ancestors(candidate).Concat(candidate.AllInterfaces).ToList();
                foreach (var b in bases.Types.Where(b => !real.Any(r => SameType(b.Type, r))))
                {
                    found.Add($"{where(b)}: '{name}' does not derive from or implement '{b.Type}' in the code");
                }
            }
            switch (type)
            {
                case DelegateDeclarationSyntax del:
                    var invoke = candidate.DelegateInvokeMethod;
                    if (invoke == null || !SameParameters(del.ParameterList.Parameters, invoke.Parameters) || !SameType(del.ReturnType, invoke.ReturnType))
                    {
                        found.Add($"{where(del)}: delegate '{name}' has another signature in the code: {candidate.ToDisplayString()}");
                    }
                    break;
                case EnumDeclarationSyntax e:
                    foreach (var m in e.Members.Where(m => candidate.GetMembers(m.Identifier.Text).IsEmpty))
                    {
                        found.Add($"{where(m)}: '{name}' has no member '{m.Identifier.Text}' in the code");
                    }
                    break;
                case TypeDeclarationSyntax t:
                    var members = new List<SyntaxNode>(t.Members);
                    if (t.ParameterList is { } primary)
                    {
                        if (!candidate.InstanceConstructors.Any(c => SameParameters(primary.Parameters, c.Parameters)))
                        {
                            found.Add($"{where(primary)}: '{name}' has no constructor with these parameters in the code");
                        }
                        if (t is RecordDeclarationSyntax)
                        {
                            foreach (var p in primary.Parameters.Where(p => !Members(candidate, p.Identifier.Text).OfType<IPropertySymbol>().Any()))
                            {
                                found.Add($"{where(p)}: '{name}' has no property '{p.Identifier.Text}' in the code");
                            }
                        }
                    }
                    CheckMembers(members, [candidate], found, where);
                    break;
            }
            if (found.Count == 0)
            {
                return;
            }
            if (best == null || found.Count < best.Count)
            {
                best = found;
            }
        }
        errors.AddRange(best!);
    }

    private void CheckMembers(IEnumerable<SyntaxNode> members, IReadOnlyList<INamedTypeSymbol> owners, List<string> errors,
        Func<SyntaxNode, string> where)
    {
        foreach (var member in members)
        {
            string? problem = null;
            foreach (var owner in owners)
            {
                problem = Problem(member, owner);
                if (problem == null)
                {
                    break;
                }
            }
            if (problem != null)
            {
                errors.Add($"{where(member)}: {problem}");
            }
        }
    }

    /// <summary>Why the member does not match the type, or null when it does (or is not a kind of member this check reads).</summary>
    private string? Problem(SyntaxNode member, INamedTypeSymbol owner)
    {
        var typeName = owner.Name;
        switch (member)
        {
            case MethodDeclarationSyntax { ReturnType.IsMissing: true } c when c.Identifier.Text == owner.Name:
                return owner.InstanceConstructors.Any(k => Visible(k) && SameParameters(c.ParameterList.Parameters, k.Parameters))
                    ? null
                    : $"'{typeName}' has no constructor ({c.ParameterList.Parameters}) in the code; it has: {List(owner.InstanceConstructors.Where(Visible))}";
            case MethodDeclarationSyntax m when m.ExplicitInterfaceSpecifier == null:
                return Method(owner, m.Identifier.Text, m.TypeParameterList?.Parameters.Count ?? 0, m.ParameterList.Parameters, m.ReturnType);
            case LocalFunctionStatementSyntax f:
                return Method(owner, f.Identifier.Text, f.TypeParameterList?.Parameters.Count ?? 0, f.ParameterList.Parameters, f.ReturnType);
            case ConstructorDeclarationSyntax c:
                return owner.InstanceConstructors.Concat(owner.StaticConstructors).Any(k => Visible(k) && SameParameters(c.ParameterList.Parameters, k.Parameters))
                    ? null
                    : $"'{typeName}' has no constructor ({c.ParameterList.Parameters}) in the code; it has: {List(owner.InstanceConstructors.Where(Visible))}";
            case PropertyDeclarationSyntax p when p.ExplicitInterfaceSpecifier == null:
                return Value(owner, p.Identifier.Text, p.Type);
            case FieldDeclarationSyntax f:
                return f.Declaration.Variables.Select(v => Value(owner, v.Identifier.Text, f.Declaration.Type)).FirstOrDefault(x => x != null);
            case EventFieldDeclarationSyntax e:
                return e.Declaration.Variables.Select(v => Members(owner, v.Identifier.Text).OfType<IEventSymbol>().Any()
                    ? null : $"'{typeName}' has no event '{v.Identifier.Text}' in the code").FirstOrDefault(x => x != null);
            case EventDeclarationSyntax e:
                return Members(owner, e.Identifier.Text).OfType<IEventSymbol>().Any() ? null : $"'{typeName}' has no event '{e.Identifier.Text}' in the code";
            case IndexerDeclarationSyntax i:
                return Members(owner, "this[]").OfType<IPropertySymbol>().Any(p => SameParameters(i.ParameterList.Parameters, p.Parameters))
                    ? null : $"'{typeName}' has no indexer [{i.ParameterList.Parameters}] in the code";
            case BaseTypeDeclarationSyntax or DelegateDeclarationSyntax:
                var (name, arity) = NameAndArity((MemberDeclarationSyntax)member);
                var nested = owner.GetTypeMembers(name, arity).Where(Visible).ToList();
                if (nested.Count == 0)
                {
                    return $"'{typeName}' has no nested type '{name}' in the code";
                }
                var found = new List<string>();
                CheckType((MemberDeclarationSyntax)member, nested, found, _ => "");
                return found.Count == 0 ? null : string.Join("; ", found.Select(f => f.TrimStart(':', ' ')));
            default:
                return null;
        }
    }

    private static string? Method(INamedTypeSymbol owner, string name, int arity, SeparatedSyntaxList<ParameterSyntax> parameters, TypeSyntax returnType)
    {
        var overloads = Members(owner, name).OfType<IMethodSymbol>().ToList();
        if (overloads.Count == 0)
        {
            return $"'{owner.Name}' has no method '{name}' in the code";
        }
        return overloads.Any(m => m.Arity == arity && SameParameters(parameters, m.Parameters) && SameType(returnType, m.ReturnType))
            ? null
            : $"'{owner.Name}.{name}' has another signature in the code: {List(overloads)}";
    }

    private static string? Value(INamedTypeSymbol owner, string name, TypeSyntax type)
    {
        var symbol = Members(owner, name).FirstOrDefault(s => s is IPropertySymbol or IFieldSymbol);
        if (symbol == null)
        {
            return $"'{owner.Name}' has no property or field '{name}' in the code";
        }
        var real = symbol is IPropertySymbol p ? p.Type : ((IFieldSymbol)symbol).Type;
        return SameType(type, real) ? null : $"'{owner.Name}.{name}' is of type {real.ToDisplayString()} in the code";
    }

    private static IEnumerable<ISymbol> Members(INamedTypeSymbol type, string name) =>
        Ancestors(type).Concat(type.AllInterfaces).SelectMany(t => t.GetMembers(name)).Where(Visible);

    private static IEnumerable<INamedTypeSymbol> Ancestors(INamedTypeSymbol type)
    {
        for (var t = type; t != null; t = t.BaseType)
        {
            yield return t;
        }
    }

    private static bool Visible(ISymbol s) =>
        s.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal;

    private static bool SameParameters(SeparatedSyntaxList<ParameterSyntax> syntax, IReadOnlyList<IParameterSymbol> symbols) =>
        syntax.Count == symbols.Count && syntax.Zip(symbols).All(p => p.First.Type == null || SameType(p.First.Type, p.Second.Type));

    /// <summary>Same type by name, recursively through type arguments, arrays and tuples; namespaces and reference nullability aside.</summary>
    internal static bool SameType(TypeSyntax syntax, ITypeSymbol symbol)
    {
        // 'string?' and 'string' name the same type here: the annotation of a reference type is not part of the comparison.
        symbol = symbol.WithNullableAnnotation(NullableAnnotation.None);
        switch (syntax)
        {
            case NullableTypeSyntax n:
                return symbol is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nv
                    ? SameType(n.ElementType, nv.TypeArguments[0])
                    : SameType(n.ElementType, symbol);
            case ArrayTypeSyntax a:
                return symbol is IArrayTypeSymbol arr && arr.Rank == a.RankSpecifiers[0].Rank && SameType(a.ElementType, arr.ElementType);
            case PredefinedTypeSyntax p:
                return symbol.SpecialType != SpecialType.None && symbol.ToDisplayString() == p.Keyword.Text;
            case TupleTypeSyntax t:
                return symbol is INamedTypeSymbol { IsTupleType: true } tuple && tuple.TupleElements.Length == t.Elements.Count
                    && t.Elements.Zip(tuple.TupleElements).All(e => SameType(e.First.Type, e.Second.Type));
            case QualifiedNameSyntax q:
                return SameType(q.Right, symbol);
            case AliasQualifiedNameSyntax aq:
                return SameType(aq.Name, symbol);
            case RefTypeSyntax r:
                return SameType(r.Type, symbol);
            case GenericNameSyntax g:
                return symbol is INamedTypeSymbol gn && gn.Name == g.Identifier.Text && gn.TypeArguments.Length == g.TypeArgumentList.Arguments.Count
                    && g.TypeArgumentList.Arguments.Zip(gn.TypeArguments).All(x => x.First is OmittedTypeArgumentSyntax || SameType(x.First, x.Second));
            case IdentifierNameSyntax id:
                return symbol.Name == id.Identifier.Text && symbol is not INamedTypeSymbol { IsGenericType: true };
            default:
                return true;
        }
    }

    private static bool SameKind(MemberDeclarationSyntax syntax, INamedTypeSymbol symbol) => syntax switch
    {
        InterfaceDeclarationSyntax => symbol.TypeKind == TypeKind.Interface,
        EnumDeclarationSyntax => symbol.TypeKind == TypeKind.Enum,
        DelegateDeclarationSyntax => symbol.TypeKind == TypeKind.Delegate,
        RecordDeclarationSyntax r => symbol.IsRecord && (symbol.TypeKind == TypeKind.Struct) == r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword),
        StructDeclarationSyntax => symbol.TypeKind == TypeKind.Struct && !symbol.IsRecord,
        ClassDeclarationSyntax => symbol.TypeKind == TypeKind.Class && !symbol.IsRecord,
        _ => true,
    };

    private static string Kind(INamedTypeSymbol s) =>
        s.IsRecord ? (s.TypeKind == TypeKind.Struct ? "a record struct" : "a record")
        : s.TypeKind == TypeKind.Interface || s.TypeKind == TypeKind.Enum ? $"an {s.TypeKind.ToString().ToLowerInvariant()}"
        : $"a {s.TypeKind.ToString().ToLowerInvariant()}";

    private static (string Name, int Arity) NameAndArity(MemberDeclarationSyntax type) => type switch
    {
        TypeDeclarationSyntax t => (t.Identifier.Text, t.TypeParameterList?.Parameters.Count ?? 0),
        EnumDeclarationSyntax e => (e.Identifier.Text, 0),
        DelegateDeclarationSyntax d => (d.Identifier.Text, d.TypeParameterList?.Parameters.Count ?? 0),
        _ => ("", 0),
    };

    private static string List(IEnumerable<ISymbol> symbols) =>
        string.Join(" | ", symbols.Select(s => s.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)));

    private void Index(INamespaceSymbol ns)
    {
        foreach (var type in ns.GetTypeMembers())
        {
            IndexType(type);
        }
        foreach (var child in ns.GetNamespaceMembers())
        {
            Index(child);
        }
    }

    private void IndexType(INamedTypeSymbol type)
    {
        if (type.DeclaredAccessibility != Accessibility.Public)
        {
            return;
        }
        var key = $"{type.Name}`{type.Arity}";
        if (!_types.TryGetValue(key, out var list))
        {
            _types[key] = list = [];
        }
        list.Add(type);
        foreach (var nested in type.GetTypeMembers())
        {
            IndexType(nested);
        }
    }
}
