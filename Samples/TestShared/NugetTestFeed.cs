using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace WorkflowDesigner.Testing;

/// <summary>
/// A NuGet source for tests: a folder of <c>.nupkg</c> files the tests build themselves (no network), with libraries compiled on the spot.
/// Linked into the three designer test projects (Core, Web, CLI) so they all build their packages the same way.
/// </summary>
internal sealed class NugetTestFeed(string folder)
{
    /// <summary>A tiny library: <c>Greeter.Hello(name)</c> returns <c>"Hello " + name</c>.</summary>
    public static byte[] GreeterDll { get; } = Library("TestLib", "public static class Greeter { public static string Hello(string name) => \"Hello \" + name; }");

    /// <summary>The folder (created on the first package).</summary>
    public string Folder { get; } = folder;

    /// <summary>Compiles <paramref name="code"/> into an assembly called <paramref name="assemblyName"/> (only the runtime's core assemblies are referenced).</summary>
    public static byte[] Library(string assemblyName, string code)
    {
        List<MetadataReference> references = [];
        foreach (string path in ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator))
        {
            if (Path.GetFileNameWithoutExtension(path) is "System.Private.CoreLib" or "System.Runtime")
            {
                references.Add(MetadataReference.CreateFromFile(path));
            }
        }

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName, [CSharpSyntaxTree.ParseText(code)], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using MemoryStream stream = new();
        Microsoft.CodeAnalysis.Emit.EmitResult result = compilation.Emit(stream);
        if (!result.Success)
        {
            throw new InvalidOperationException("The test library does not compile: " + string.Join("\n", result.Diagnostics));
        }

        return stream.ToArray();
    }

    /// <summary>Writes <c>id.version.nupkg</c> with <paramref name="files"/> (path in the package to bytes) and one dependency group per framework.</summary>
    public void Pack(string id, string version, Dictionary<string, byte[]>? files = null, params (string Framework, string Dependency, string Range)[] dependencies)
    {
        Directory.CreateDirectory(Folder);
        PackageBuilder builder = new() { Id = id, Version = NuGetVersion.Parse(version), Description = id };
        builder.Authors.Add("tests");
        foreach (IGrouping<string, (string Framework, string Dependency, string Range)> group in dependencies.GroupBy(d => d.Framework))
        {
            builder.DependencyGroups.Add(new PackageDependencyGroup(
                NuGetFramework.Parse(group.Key),
                group.Select(d => new PackageDependency(d.Dependency, VersionRange.Parse(d.Range)))));
        }

        foreach ((string path, byte[] bytes) in files ?? [])
        {
            builder.Files.Add(new BytesFile(bytes, path));
        }

        using FileStream stream = File.Create(Path.Combine(Folder, $"{id}.{version}.nupkg"));
        builder.Save(stream);
    }

    /// <summary>The usual package of the tests: <c>id</c> with the greeter library as <c>lib/net10.0/&lt;id&gt;.dll</c>.</summary>
    public void PackGreeter(string id, string version) => Pack(id, version, new() { [$"lib/net10.0/{id}.dll"] = GreeterDll });

    private sealed class BytesFile(byte[] bytes, string path) : IPackageFile
    {
        public string Path => path;

        public string? EffectivePath => path;

        public System.Runtime.Versioning.FrameworkName? TargetFramework => null;

        public NuGetFramework NuGetFramework => NuGetFramework.AnyFramework;

        public DateTimeOffset LastWriteTime => DateTimeOffset.UnixEpoch;

        public Stream GetStream() => new MemoryStream(bytes);
    }
}
