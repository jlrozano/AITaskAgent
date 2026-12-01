using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Base;
using Microsoft.Extensions.Logging;
using System.Text;
using System.Text.Json;

namespace OddAgent;

/// <summary>Shared plumbing of the memory tools: store of the context, argument access, error mapping.</summary>
internal static class MemoryToolSupport
{
    public static MemoryStore? StoreOf(PipelineContext context, OddToolOptions options)
    {
        string? root = options.MemoryRoot ?? (OddPermissions.StringOf(context, OddContextKeys.DocsRoot) is { Length: > 0 } docs ? Path.Combine(docs, "odd") : null);
        return root is null ? null : MemoryStore.For(root);
    }

    public static string? Text(JsonElement root, string name)
        => root.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static int Number(JsonElement root, string name, int fallback)
        => root.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : fallback;

    public static async Task<string> Run(string argumentsJson, PipelineContext context, Func<JsonElement, MemoryStore, OddToolOptions, string> work)
    {
        OddToolOptions options = OddToolContext.Options(context);
        if (StoreOf(context, options) is not { } store)
        {
            return "Error: la memoria no está configurada en este contexto (falta docsRoot).";
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return "Error: los argumentos deben ser un objeto JSON.";
            }

            return await Task.Run(() => work(doc.RootElement, store, options));
        }
        catch (JsonException e)
        {
            return $"Error: argumentos no válidos ({e.Message}).";
        }
        catch (MemoryInputException e)
        {
            return "Error: " + e.Message;
        }
    }

    /// <summary>Runs a save that already reserved a write of the turn; a refused save (bad input) gives the write back.</summary>
    public static string SaveCounted(PipelineContext context, Func<(MemoryDocument Document, bool Updated)> save)
    {
        try
        {
            (MemoryDocument doc, bool updated) = save();
            return Saved(doc, updated);
        }
        catch (MemoryInputException)
        {
            OddPermissions.TurnState(context).RefundWrite();
            throw;
        }
    }

    public static string Saved(MemoryDocument doc, bool updated)
        => $"{(updated ? "Actualizado" : "Guardado")}: {doc.Key} (\"{doc.Title}\", tipo {doc.Type}).";
}

/// <summary><c>memory_save</c>: writes or updates a md document of the memory (project/area/feature/task, 2 to 4 levels).</summary>
public sealed class MemorySaveTool : LlmTool
{
    /// <summary>Tool name for the workflow YAML.</summary>
    public const string ToolName = "memory_save";

    /// <inheritdoc/>
    public override string Name => ToolName;

    /// <inheritdoc/>
    public override string Description =>
        "Guarda en la memoria del proyecto un documento md: decisiones, hallazgos, causas de un bug, convenciones. 'path' son de 2 a 4 niveles separados por '/' " +
        "(proyecto/área/funcionalidad/tarea; el último es el documento y el primero el proyecto; p. ej. 'demo/pagos/conciliacion/redondeo'). Con el mismo 'topic_key' " +
        "se actualiza el documento existente del proyecto en vez de crear otro. Hay un tope de escrituras por turno: agrupa lo que guardes.";

    /// <inheritdoc/>
    protected override BinaryData ParametersSchema => BinaryData.FromString("""
    {
      "type": "object",
      "properties": {
        "path": { "type": "string", "description": "proyecto/área/funcionalidad/tarea, de 2 a 4 niveles, sin '..' ni rutas absolutas." },
        "title": { "type": "string", "description": "Título en una línea." },
        "content": { "type": "string", "description": "Contenido en markdown." },
        "type": { "type": "string", "description": "decision, bugfix, architecture, discovery, pattern, config, learning o note (por defecto note)." },
        "topic_key": { "type": "string", "description": "Clave estable del tema: repetirla actualiza el documento en lugar de duplicarlo." }
      },
      "required": ["path", "title", "content"]
    }
    """);

    /// <inheritdoc/>
    protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
        => MemoryToolSupport.Run(argumentsJson, context, (root, store, options) =>
        {
            MemoryPath path = MemoryPath.Parse(MemoryToolSupport.Text(root, "path"));
            if (!OddPermissions.TurnState(context).TryConsumeWrite(options.MaxMemoryWritesPerTurn))
            {
                return $"Error: se alcanzó el tope de {options.MaxMemoryWritesPerTurn} escrituras de memoria en este turno; no guardes más.";
            }

            return MemoryToolSupport.SaveCounted(context, () => store.Save(
                path, MemoryToolSupport.Text(root, "title") ?? "", MemoryToolSupport.Text(root, "type") ?? "note",
                MemoryToolSupport.Text(root, "topic_key"), MemoryToolSupport.Text(root, "content") ?? "", options.MaxDocumentChars));
        });
}

/// <summary><c>memory_search</c>: full-text search over the memory.</summary>
public sealed class MemorySearchTool : LlmTool
{
    /// <summary>Tool name for the workflow YAML.</summary>
    public const string ToolName = "memory_search";

    /// <inheritdoc/>
    public override string Name => ToolName;

    /// <inheritdoc/>
    public override bool IsReadOnly => true;

    /// <inheritdoc/>
    public override string Description =>
        "Busca en la memoria del proyecto por texto libre (solo cuentan las palabras: no hay sintaxis de búsqueda). Filtros opcionales: 'level' (prefijo de ruta, p. ej. 'demo/pagos') " +
        "y 'type'. Devuelve ruta, título y un extracto de cada documento; lee el completo con view_file si lo necesitas.";

    /// <inheritdoc/>
    protected override BinaryData ParametersSchema => BinaryData.FromString("""
    {
      "type": "object",
      "properties": {
        "query": { "type": "string", "description": "Texto a buscar." },
        "level": { "type": "string", "description": "Prefijo de ruta para acotar (proyecto, proyecto/área...)." },
        "type": { "type": "string", "description": "Tipo exacto de documento." },
        "limit": { "type": "integer", "description": "Máximo de resultados (1-50, por defecto 10)." }
      },
      "required": ["query"]
    }
    """);

    /// <inheritdoc/>
    protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
        => MemoryToolSupport.Run(argumentsJson, context, (root, store, options) =>
        {
            IReadOnlyList<MemoryHit> hits = store.Search(
                MemoryToolSupport.Text(root, "query") ?? "", MemoryToolSupport.Text(root, "level"), MemoryToolSupport.Text(root, "type"), MemoryToolSupport.Number(root, "limit", 10));
            if (hits.Count == 0)
            {
                return "Sin resultados.";
            }

            StringBuilder sb = new();
            for (int i = 0; i < hits.Count; i++)
            {
                MemoryHit h = hits[i];
                sb.Append(i + 1).Append(". ").Append(h.Key).Append(".md — ").Append(h.Title).Append(" [").Append(h.Type).Append("]\n   ").Append(h.Excerpt).Append('\n');
            }

            return sb.ToString().TrimEnd();
        });
}

/// <summary><c>memory_context</c>: the repository index by levels and the most recent documents, for the start of a session.</summary>
public sealed class MemoryContextTool : LlmTool
{
    /// <summary>Tool name for the workflow YAML.</summary>
    public const string ToolName = "memory_context";

    /// <inheritdoc/>
    public override string Name => ToolName;

    /// <inheritdoc/>
    public override bool IsReadOnly => true;

    /// <inheritdoc/>
    public override string Description =>
        "Devuelve el índice de la memoria por niveles (proyecto/área/funcionalidad/tarea con sus títulos) y los documentos más recientes, con tope de tamaño. " +
        "Úsala al empezar; después, memory_search para lo concreto. 'project' acota a un proyecto.";

    /// <inheritdoc/>
    protected override BinaryData ParametersSchema => BinaryData.FromString("""
    {
      "type": "object",
      "properties": {
        "project": { "type": "string", "description": "Acota el índice a este proyecto (primer nivel)." },
        "recent": { "type": "integer", "description": "Documentos recientes a listar (0-30, por defecto 8)." }
      }
    }
    """);

    /// <inheritdoc/>
    protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
        => MemoryToolSupport.Run(argumentsJson, context, (root, store, options) =>
        {
            int recent = Math.Clamp(MemoryToolSupport.Number(root, "recent", 8), 0, 30);
            (IReadOnlyList<MemoryEntry> all, IReadOnlyList<MemoryEntry> latest) = store.Entries(MemoryToolSupport.Text(root, "project"), recent);
            if (all.Count == 0)
            {
                return "La memoria está vacía.";
            }

            int budget = Math.Max(500, options.MaxContextChars);
            StringBuilder recentText = new();
            foreach (MemoryEntry e in latest)
            {
                recentText.Append("- ").Append(e.Key).Append(" — ").Append(e.Title).Append(" [").Append(e.Type).Append("] ").Append(e.Updated.ToString("yyyy-MM-dd")).Append(": ").Append(e.Excerpt).Append('\n');
            }

            string recentSection = Cut(recentText.ToString(), budget * 2 / 5, "(recientes recortados)");

            StringBuilder tree = new();
            HashSet<string> printedDirs = new(StringComparer.Ordinal);
            foreach (MemoryEntry e in all)
            {
                string[] parts = e.Key.Split('/');
                for (int depth = 0; depth < parts.Length - 1; depth++)
                {
                    string dir = string.Join('/', parts[..(depth + 1)]);
                    if (printedDirs.Add(dir))
                    {
                        tree.Append(' ', depth * 2).Append(parts[depth]).Append("/\n");
                    }
                }

                tree.Append(' ', (parts.Length - 1) * 2).Append(parts[^1]).Append(" — ").Append(e.Title).Append(" [").Append(e.Type).Append("]\n");
            }

            int treeBudget = Math.Max(300, budget - recentSection.Length - 80);
            string treeSection = Cut(tree.ToString(), treeBudget, $"({all.Count} documentos en total; usa memory_search)");
            string warning = store.SyncWarning is { } w ? $"\n## Aviso\nLa indexación omitió archivos: {w}.\n" : "";
            return $"## Índice ({all.Count} documentos)\n{treeSection}\n## Recientes\n{(recentSection.Length == 0 ? "(ninguno)\n" : recentSection)}{warning}".TrimEnd();
        });

    private static string Cut(string text, int max, string mark)
    {
        if (text.Length <= max)
        {
            return text;
        }

        int end = text.LastIndexOf('\n', Math.Max(0, max - 1));
        return text[..(end > 0 ? end : max)] + "\n... " + mark + "\n";
    }
}

/// <summary><c>memory_session_summary</c>: saves or updates the summary of a conversation at project level.</summary>
public sealed class MemorySessionSummaryTool : LlmTool
{
    /// <summary>Tool name for the workflow YAML.</summary>
    public const string ToolName = "memory_session_summary";

    /// <inheritdoc/>
    public override string Name => ToolName;

    /// <inheritdoc/>
    public override string Description =>
        "Guarda (o actualiza, si ya existe para esa conversación) el resumen de la sesión en el nivel proyecto: qué se hizo, qué se decidió, qué queda. " +
        "Llámala al cerrar el trabajo, una vez. Cuenta como escritura de memoria.";

    /// <inheritdoc/>
    protected override BinaryData ParametersSchema => BinaryData.FromString("""
    {
      "type": "object",
      "properties": {
        "project": { "type": "string", "description": "Proyecto (primer nivel de la memoria)." },
        "conversationId": { "type": "string", "description": "Id de la conversación." },
        "summary": { "type": "string", "description": "Resumen en markdown." },
        "title": { "type": "string", "description": "Título opcional." }
      },
      "required": ["project", "conversationId", "summary"]
    }
    """);

    /// <inheritdoc/>
    protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, ILogger logger, CancellationToken cancellationToken)
        => MemoryToolSupport.Run(argumentsJson, context, (root, store, options) =>
        {
            string project = MemoryPath.SanitizeSegment(MemoryToolSupport.Text(root, "project") ?? "");
            string conversation = (MemoryToolSupport.Text(root, "conversationId") ?? "").Trim();
            if (conversation.Length is 0 or > 100)
            {
                throw new MemoryInputException("conversationId is required (up to 100 characters).");
            }

            MemoryPath path = MemoryPath.Parse($"{project}/session-{MemoryPath.SanitizeSegment(conversation)}");
            if (!OddPermissions.TurnState(context).TryConsumeWrite(options.MaxMemoryWritesPerTurn))
            {
                return $"Error: se alcanzó el tope de {options.MaxMemoryWritesPerTurn} escrituras de memoria en este turno; no guardes más.";
            }

            return MemoryToolSupport.SaveCounted(context, () => store.Save(
                path, MemoryToolSupport.Text(root, "title") is { Length: > 0 } t ? t : $"Resumen de la sesión {conversation}", "session_summary",
                "session:" + conversation, MemoryToolSupport.Text(root, "summary") ?? "", options.MaxDocumentChars));
        });
}
