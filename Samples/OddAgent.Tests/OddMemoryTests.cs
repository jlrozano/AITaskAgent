using AITaskAgent.Core.Models;
using Microsoft.Data.Sqlite;

namespace OddAgent.Tests;

/// <summary>The memory tools over md files and the derived SQLite FTS5 index.</summary>
public sealed class OddMemoryTests
{
    private readonly MemorySaveTool _save = new();
    private readonly MemorySearchTool _search = new();
    private readonly MemoryContextTool _context = new();
    private readonly MemorySessionSummaryTool _summary = new();

    private static Task<string> Save(ToolSandbox sb, PipelineContext ctx, string path, string title, string content, string? type = null, string? topicKey = null)
        => ToolSandbox.Call(new MemorySaveTool(), ctx, new { path, title, content, type, topic_key = topicKey });

    [Fact]
    public async Task Save_writes_a_md_with_frontmatter_at_the_level_path_and_finds_it()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();

        string saved = await Save(sb, ctx, "demo/pagos/conciliacion/redondeo", "Redondeo de importes", "Se redondea half-even al céntimo.", "decision");

        Assert.StartsWith("Guardado: demo/pagos/conciliacion/redondeo", saved);
        string file = Path.Combine(sb.MemoryRoot, "demo", "pagos", "conciliacion", "redondeo.md");
        string text = File.ReadAllText(file);
        Assert.StartsWith("---\n", text);
        Assert.Contains("title: \"Redondeo de importes\"", text);
        Assert.Contains("type: decision", text);
        Assert.Contains("path: demo/pagos/conciliacion/redondeo", text);
        Assert.Contains("date: ", text);
        Assert.Contains("Se redondea half-even", text);

        string found = await ToolSandbox.Call(_search, ctx, new { query = "half-even céntimo" });
        Assert.Contains("demo/pagos/conciliacion/redondeo.md — Redondeo de importes [decision]", found);
        Assert.Contains("[half]", found);
        Assert.True(File.Exists(Path.Combine(sb.MemoryRoot, ".index.db")));
    }

    [Fact]
    public async Task Same_topic_key_updates_the_document_instead_of_duplicating()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();

        await Save(sb, ctx, "demo/pagos/a", "Primero", "contenido viejo zanahoria", topicKey: "tema-1");
        string second = await Save(sb, ctx, "demo/otra/zona", "Segundo", "contenido nuevo berenjena", topicKey: "tema-1");

        Assert.StartsWith("Actualizado: demo/pagos/a", second);
        Assert.Single(Directory.GetFiles(sb.MemoryRoot, "*.md", SearchOption.AllDirectories));
        Assert.Contains("Sin resultados", await ToolSandbox.Call(_search, ctx, new { query = "zanahoria" }));
        Assert.Contains("Segundo", await ToolSandbox.Call(_search, ctx, new { query = "berenjena" }));

        // Another project may reuse the same topic_key without touching the first.
        string other = await Save(sb, ctx, "otro/x/y", "Ajeno", "texto", topicKey: "tema-1");
        Assert.StartsWith("Guardado: otro/x/y", other);
    }

    [Fact]
    public async Task Updating_the_same_path_keeps_the_creation_date_and_replaces_the_content()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();
        await Save(sb, ctx, "p/area", "T", "uno");
        string created = File.ReadAllLines(Path.Combine(sb.MemoryRoot, "p", "area.md")).First(l => l.StartsWith("created:"));

        string again = await Save(sb, ctx, "p/area.md", "T2", "dos");

        Assert.StartsWith("Actualizado: p/area", again);
        string text = File.ReadAllText(Path.Combine(sb.MemoryRoot, "p", "area.md"));
        Assert.Contains(created, text);
        Assert.Contains("dos", text);
        Assert.DoesNotContain("uno", text.Split("---", 3)[2]);
    }

    [Theory]
    [InlineData("solo")]
    [InlineData("a/b/c/d/e")]
    [InlineData("../fuera/x")]
    [InlineData("a/../../fuera")]
    [InlineData("a/b/..")]
    [InlineData("/abs/olute")]
    [InlineData("C:/windows/x")]
    [InlineData("a\\b\\c")]
    [InlineData("a//b")]
    [InlineData("a/./b")]
    [InlineData("")]
    public async Task Bad_paths_and_escape_attempts_are_refused_and_nothing_is_written(string path)
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();

        string result = await Save(sb, ctx, path, "T", "x");

        Assert.StartsWith("Error:", result);
        Assert.False(File.Exists(Path.Combine(sb.Root, "fuera.md")));
        Assert.Empty(Directory.Exists(sb.Docs) ? Directory.GetFiles(sb.Docs, "*.md", SearchOption.AllDirectories) : []);
        Assert.Empty(Directory.GetFiles(sb.Root, "*.md", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Segments_are_sanitized_and_four_levels_are_the_maximum()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();

        Assert.StartsWith("Guardado: mi-proyecto/área-1/func-x/tarea", await Save(sb, ctx, "Mi Proyecto/Área 1/func x/tarea.md", "T", "x"));
        Assert.True(File.Exists(Path.Combine(sb.MemoryRoot, "mi-proyecto", "área-1", "func-x", "tarea.md")));
        Assert.StartsWith("Guardado: p/_con", await Save(sb, ctx, "p/con", "Reservado", "x"));
        Assert.True(File.Exists(Path.Combine(sb.MemoryRoot, "p", "_con.md")));
        Assert.StartsWith("Error:", await Save(sb, ctx, "a/b/c/d/e", "T", "x"));
    }

    [Fact]
    public async Task Title_type_and_size_are_validated_and_writes_per_turn_are_capped()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context(options: new OddToolOptions { MaxDocumentChars = 50, MaxMemoryWritesPerTurn = 2 });

        Assert.StartsWith("Error: title", await Save(sb, ctx, "p/a", "", "x"));
        Assert.StartsWith("Error: title", await Save(sb, ctx, "p/a", "dos\nlineas", "x"));
        Assert.StartsWith("Error: type", await Save(sb, ctx, "p/a", "T", "x", type: "Mal Tipo!"));
        Assert.StartsWith("Error: content is too long", await Save(sb, ctx, "p/a", "T", new string('x', 51)));

        Assert.StartsWith("Guardado", await Save(sb, ctx, "p/a", "T", "x"));
        Assert.StartsWith("Guardado", await Save(sb, ctx, "p/b", "T", "x"));
        Assert.Contains("tope de 2 escrituras", await Save(sb, ctx, "p/c", "T", "x"));
        Assert.False(File.Exists(Path.Combine(sb.MemoryRoot, "p", "c.md")));

        OddPermissions.BeginTurn(ctx);
        Assert.StartsWith("Guardado", await Save(sb, ctx, "p/c", "T", "x"));
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("\"unbalanced")]
    [InlineData("foo AND")]
    [InlineData("OR OR OR")]
    [InlineData("NOT")]
    [InlineData("foo NEAR bar")]
    [InlineData("title:foo")]
    [InlineData("body: ' OR 1=1 --")]
    [InlineData("a*b ^ c")]
    [InlineData("(((")]
    [InlineData("foo; DROP TABLE docs;--")]
    [InlineData("\"\" \"\" ''")]
    [InlineData("-foo +bar")]
    public async Task Hostile_queries_never_break_the_match_syntax_or_inject_anything(string query)
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();
        await Save(sb, ctx, "p/a", "Foo bar", "foo bar baz AND OR NOT NEAR title body");

        string result = await ToolSandbox.Call(_search, ctx, new { query });

        // Either hits or "no results" or "no words": never an SQLite/FTS error, and the index is intact.
        Assert.DoesNotContain("fts5", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("syntax", result, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SQL", result);
        Assert.Contains("Foo bar", await ToolSandbox.Call(_search, ctx, new { query = "baz" }));
    }

    [Fact]
    public async Task Operator_words_are_searched_as_plain_words()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();
        await Save(sb, ctx, "p/a", "Uno", "alfa beta");
        await Save(sb, ctx, "p/b", "Dos", "alfa gamma");

        // "alfa NOT beta" is not an exclusion: every word counts (AND first, OR as fallback).
        string result = await ToolSandbox.Call(_search, ctx, new { query = "alfa NOT beta" });
        Assert.Contains("p/a.md", result);
        Assert.Equal("Error: query has no searchable words.", await ToolSandbox.Call(_search, ctx, new { query = "\"'()*:^" }));
    }

    [Fact]
    public async Task Filters_by_level_and_type_and_limit_apply()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();
        await Save(sb, ctx, "demo/pagos/x", "Uno", "tarjeta limite", "decision");
        await Save(sb, ctx, "demo/pagos/y", "Dos", "tarjeta limite", "bugfix");
        await Save(sb, ctx, "demo/cobros/z", "Tres", "tarjeta limite", "decision");
        await Save(sb, ctx, "otro/pagos/w", "Cuatro", "tarjeta limite", "decision");

        string byLevel = await ToolSandbox.Call(_search, ctx, new { query = "tarjeta", level = "demo/pagos" });
        Assert.Contains("demo/pagos/x.md", byLevel);
        Assert.Contains("demo/pagos/y.md", byLevel);
        Assert.DoesNotContain("cobros", byLevel);
        Assert.DoesNotContain("otro/", byLevel);

        string byType = await ToolSandbox.Call(_search, ctx, new { query = "tarjeta", type = "bugfix" });
        Assert.Contains("demo/pagos/y.md", byType);
        Assert.DoesNotContain("demo/pagos/x.md", byType);

        string limited = await ToolSandbox.Call(_search, ctx, new { query = "tarjeta", limit = 2 });
        Assert.Equal(2, limited.Split('\n').Count(l => l.Length > 0 && char.IsDigit(l[0])));
        Assert.StartsWith("Error:", await ToolSandbox.Call(_search, ctx, new { query = "tarjeta", level = "../x" }));
    }

    [Fact]
    public async Task Deleting_the_index_rebuilds_it_on_its_own_and_rebuild_regenerates_it_from_the_md()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();
        await Save(sb, ctx, "p/a", "Persistente", "contenido unico manzana");
        string db = Path.Combine(sb.MemoryRoot, ".index.db");
        Assert.True(File.Exists(db));

        File.Delete(db);
        Assert.Contains("Persistente", await ToolSandbox.Call(_search, ctx, new { query = "manzana" }));
        Assert.True(File.Exists(db));

        // A corrupt index is thrown away and rebuilt too.
        File.WriteAllText(db, "this is not an sqlite database, not even close");
        Assert.Contains("Persistente", await ToolSandbox.Call(_search, ctx, new { query = "manzana" }));

        MemoryStore.For(sb.MemoryRoot).Rebuild();
        Assert.Contains("Persistente", await ToolSandbox.Call(_search, ctx, new { query = "manzana" }));
    }

    [Fact]
    public async Task A_md_edited_added_or_deleted_outside_is_picked_up()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();
        await Save(sb, ctx, "p/a", "Original", "palabra-vieja pera");
        string file = Path.Combine(sb.MemoryRoot, "p", "a.md");

        // Edit by hand (different size, so the change is seen even with a coarse clock).
        File.WriteAllText(file, File.ReadAllText(file).Replace("palabra-vieja pera", "palabranueva sandia con mas texto"));
        Assert.Contains("p/a.md", await ToolSandbox.Call(_search, ctx, new { query = "sandia" }));
        Assert.Contains("Sin resultados", await ToolSandbox.Call(_search, ctx, new { query = "pera" }));

        // A document written by hand without frontmatter.
        Directory.CreateDirectory(Path.Combine(sb.MemoryRoot, "p", "sub"));
        File.WriteAllText(Path.Combine(sb.MemoryRoot, "p", "sub", "manual.md"), "# Notas a mano\n\nmembrillo\n");
        string found = await ToolSandbox.Call(_search, ctx, new { query = "membrillo" });
        Assert.Contains("p/sub/manual.md — Notas a mano", found);

        File.Delete(file);
        Assert.Contains("Sin resultados", await ToolSandbox.Call(_search, ctx, new { query = "sandia" }));
    }

    [Fact]
    public async Task Context_shows_the_level_tree_and_recent_documents_within_the_size_cap()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();
        Assert.Contains("vacía", await ToolSandbox.Call(_context, ctx, new { }));

        await Save(sb, ctx, "demo/pagos/conciliacion/redondeo", "Redondeo", "texto", "decision");
        await Save(sb, ctx, "demo/pagos/limites", "Límites", "texto");
        await Save(sb, ctx, "otro/notas", "Notas", "texto");

        string result = await ToolSandbox.Call(_context, ctx, new { });
        Assert.Contains("## Índice (3 documentos)", result);
        Assert.Contains("demo/\n  pagos/\n    conciliacion/\n      redondeo — Redondeo [decision]", result.Replace("\r\n", "\n"));
        Assert.Contains("## Recientes", result);
        Assert.Contains("otro/notas — Notas", result);

        string onlyDemo = await ToolSandbox.Call(_context, ctx, new { project = "demo", recent = 1 });
        Assert.DoesNotContain("otro", onlyDemo);

        // With many documents the answer respects the cap.
        PipelineContext big = sb.Context(options: new OddToolOptions { MaxContextChars = 800, MaxMemoryWritesPerTurn = 1000 });
        for (int i = 0; i < 60; i++)
        {
            await Save(sb, big, $"masivo/area/func/doc{i:00}", $"Documento numero {i} con un titulo bastante largo", "cuerpo del documento " + new string('z', 100));
        }

        string capped = await ToolSandbox.Call(_context, big, new { recent = 30 });
        Assert.True(capped.Length < 1300, $"context was {capped.Length} chars");
        Assert.Contains("memory_search", capped);
    }

    [Fact]
    public async Task Session_summary_is_saved_at_project_level_and_updated_for_the_same_conversation()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();

        string first = await ToolSandbox.Call(_summary, ctx, new { project = "Demo", conversationId = "conv-123", summary = "Se hizo A." });
        string second = await ToolSandbox.Call(_summary, ctx, new { project = "demo", conversationId = "conv-123", summary = "Se hizo A y B." });
        string other = await ToolSandbox.Call(_summary, ctx, new { project = "demo", conversationId = "conv-999", summary = "Otra." });

        Assert.StartsWith("Guardado: demo/session-conv-123", first);
        Assert.StartsWith("Actualizado: demo/session-conv-123", second);
        Assert.StartsWith("Guardado: demo/session-conv-999", other);
        string file = Path.Combine(sb.MemoryRoot, "demo", "session-conv-123.md");
        Assert.Contains("Se hizo A y B.", File.ReadAllText(file));
        Assert.Contains("type: session_summary", File.ReadAllText(file));
        Assert.Contains("demo/session-conv-123.md", await ToolSandbox.Call(_search, ctx, new { query = "Se hizo", type = "session_summary" }));
        Assert.StartsWith("Error:", await ToolSandbox.Call(_summary, ctx, new { project = "demo", conversationId = "  ", summary = "x" }));
    }

    [Fact]
    public async Task Writes_are_atomic_no_temporary_files_remain_and_the_index_file_is_not_a_document()
    {
        using ToolSandbox sb = new();
        PipelineContext ctx = sb.Context();
        for (int i = 0; i < 5; i++)
        {
            await Save(sb, ctx, "p/a", "T" + i, "contenido " + i);
        }

        Assert.Empty(Directory.GetFiles(sb.MemoryRoot, "*.tmp-*", SearchOption.AllDirectories));
        Assert.Single(Directory.GetFiles(sb.MemoryRoot, "*.md", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Memory_without_docs_root_is_a_clear_error_and_memory_root_overrides_the_default()
    {
        using ToolSandbox sb = new();

        Assert.StartsWith("Error: la memoria no está configurada", await ToolSandbox.Call(_search, new PipelineContext(), new { query = "x" }));

        string custom = Path.Combine(sb.Root, "custom-memory");
        PipelineContext ctx = sb.Context(options: new OddToolOptions { MemoryRoot = custom });
        await Save(sb, ctx, "p/a", "T", "x");
        Assert.True(File.Exists(Path.Combine(custom, "p", "a.md")));
        Assert.False(Directory.Exists(sb.MemoryRoot));
    }

    [Fact]
    public void Fts5_is_available_in_the_sqlite_bundle_and_a_real_match_works()
    {
        using SqliteConnection conn = new("Data Source=:memory:");
        conn.Open();
        using SqliteCommand create = conn.CreateCommand();
        create.CommandText = "CREATE VIRTUAL TABLE t USING fts5(a); INSERT INTO t(a) VALUES ('hola mundo'); ";
        create.ExecuteNonQuery();
        using SqliteCommand q = conn.CreateCommand();
        q.CommandText = "SELECT count(*) FROM t WHERE t MATCH '\"mundo\"'";

        Assert.Equal(1L, q.ExecuteScalar());
    }
}
