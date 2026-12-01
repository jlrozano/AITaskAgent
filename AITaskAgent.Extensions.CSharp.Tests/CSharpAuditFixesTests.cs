namespace AITaskAgent.CSharp.Tests;

/// <summary>Medio/Bajo rows of the 2026-11-15 audit for the C# unit compiler.</summary>
public sealed class CSharpAuditFixesTests
{
    [Fact]
    public async Task A_caller_that_cancels_does_not_cancel_the_shared_build_of_another_caller()
    {
        // Unique sources: the in-memory cache is static, so another test must not have built this hash.
        (_, CSharpStepSource source) = UnitHarness.Step("shared", $"return call.Ok(\"{Guid.NewGuid():N}\");");
        CSharpUnitSources sources = CSharpUnitSources.Of([source]);
        CSharpUnitCompiler compiler = new();
        using CancellationTokenSource first = new();

        Task<UnitCompilation> cancelled = compiler.CompileAsync(sources, first.Token);
        Task<UnitCompilation> other = compiler.CompileAsync(sources, CancellationToken.None);
        first.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        UnitCompilation compilation = await other;
        Assert.True(compilation.Success, string.Join("\n", compilation.Diagnostics.Select(d => d.Message)));
        compilation.Unit!.Dispose();
    }

    [Fact]
    public async Task A_reference_that_does_not_exist_is_a_diagnostic_not_an_exception()
    {
        (_, CSharpStepSource source) = UnitHarness.Step("refs", "return call.Ok(1);");
        CSharpUnitSources sources = CSharpUnitSources.Of([source]);
        string missing = Path.Combine(Path.GetTempPath(), "no-such-" + Guid.NewGuid().ToString("N") + ".dll");
        CSharpUnitCompiler compiler = new(new CSharpCompileOptions { AdditionalReferences = [missing] });

        UnitCompilation compilation = await compiler.CompileAsync(sources);
        IReadOnlyList<CSharpDiagnostic> checkedOnly = await compiler.CheckAsync(sources);
        CSharpCompletionList completion = await compiler.CompleteAsync(sources, new CSharpCompletionRequest("call.", 5, "refs"));

        Assert.False(compilation.Success);
        CSharpDiagnostic error = Assert.Single(compilation.Diagnostics);
        Assert.Equal("WFCS010", error.Id);
        Assert.True(error.IsError);
        Assert.Contains(missing, error.Message, StringComparison.Ordinal);
        Assert.Equal("WFCS010", Assert.Single(checkedOnly).Id);
        Assert.Contains(completion.Items, i => i.Label == "Ok");
    }

    [Fact]
    public async Task The_classes_of_the_same_schemas_are_generated_once()
    {
        Dictionary<string, string> schemas = new()
        {
            ["order"] = $$"""{ "type": "object", "properties": { "id{{Guid.NewGuid():N}}": { "type": "string" } } }""",
        };

        (IReadOnlyList<SchemaClass> first, _) = await SchemaClasses.GenerateAsync(schemas);
        (IReadOnlyList<SchemaClass> second, _) = await SchemaClasses.GenerateAsync(new Dictionary<string, string>(schemas));

        Assert.Single(first);
        Assert.Same(first, second);
    }
}
