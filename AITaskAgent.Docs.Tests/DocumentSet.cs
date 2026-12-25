namespace AITaskAgent.Docs.Tests;

/// <summary>
/// The public documentation under check: the root README, the published guides under <c>docs/</c> and the PACKAGE.md and README.md
/// of every library (a top-level folder with a PACKAGE.md). Paths are relative to the repository root, with forward slashes.
/// </summary>
internal static class DocumentSet
{
    /// <summary>Folders of <c>docs/</c> whose documents are public.</summary>
    private static readonly string[] PublicDocFolders =
        ["getting-started", "guides", "extensibility", "api-reference", "examples", "designer"];

    private static readonly Lazy<string> LazyRoot = new(FindRoot);
    private static readonly Lazy<IReadOnlyList<string>> LazyFiles = new(ListFiles);
    private static readonly Lazy<IReadOnlyList<MarkdownDocument>> LazyDocuments =
        new(() => [.. Files.Select(f => MarkdownDocument.Parse(f, File.ReadAllText(Path.Combine(Root, f))))]);

    /// <summary>
    /// Repository root: the first folder above the test assembly that holds AITaskAgent.slnx, else the checkout the assembly was
    /// built from.
    /// </summary>
    public static string Root => LazyRoot.Value;

    public static IReadOnlyList<string> Files => LazyFiles.Value;

    public static IReadOnlyList<MarkdownDocument> Documents => LazyDocuments.Value;

    public static MarkdownDocument Get(string file) => Documents.Single(d => d.File == file);

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AITaskAgent.slnx")))
            {
                return dir.FullName;
            }
        }
        var built = typeof(DocumentSet).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .Cast<System.Reflection.AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "RepositoryRoot")?.Value;
        if (built != null && File.Exists(Path.Combine(built, "AITaskAgent.slnx")))
        {
            return built;
        }
        throw new InvalidOperationException($"AITaskAgent.slnx not found above {AppContext.BaseDirectory} nor at {built}");
    }

    private static IReadOnlyList<string> ListFiles()
    {
        var files = new List<string> { "README.md" };
        foreach (var folder in PublicDocFolders)
        {
            files.AddRange(Directory.GetFiles(Path.Combine(Root, "docs", folder), "*.md")
                .Order(StringComparer.Ordinal)
                .Select(Relative));
        }
        foreach (var dir in Directory.GetDirectories(Root).Order(StringComparer.Ordinal))
        {
            if (!File.Exists(Path.Combine(dir, "PACKAGE.md")))
            {
                continue;
            }
            files.Add(Relative(Path.Combine(dir, "PACKAGE.md")));
            if (File.Exists(Path.Combine(dir, "README.md")))
            {
                files.Add(Relative(Path.Combine(dir, "README.md")));
            }
        }
        return files;
    }

    public static string Relative(string path) => Path.GetRelativePath(Root, path).Replace('\\', '/');
}
