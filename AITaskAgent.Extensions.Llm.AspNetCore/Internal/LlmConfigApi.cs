using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using HttpResults = Microsoft.AspNetCore.Http.Results;

namespace AITaskAgent.LLM.AspNetCore;

/// <summary>
/// The handlers of llm-config-protocol/2. Every body is JSON (UTF-8); errors are <c>{ error, errors? }</c>. The environment
/// is read and written with the current keys (<c>Profiles</c>, <c>DefaultProfile</c>, <c>ProfileDefaults</c>): a stored
/// file with the former ones (<c>Roles</c>...) is shown migrated and saved migrated (<see cref="LlmEnvironmentMigrator"/>),
/// and a body with the former ones is migrated before it is validated or saved.
/// </summary>
internal static partial class LlmConfigApi
{
    public const string Protocol = "llm-config-protocol/2";
    private const int MaxTemplateBytes = 1_048_576;

    /// <summary>Reserved top-level key of the GET /environment body; it is dropped from every body received.</summary>
    private const string EtagKey = "etag";

    private static readonly JsonSerializerOptions Output = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly SemaphoreSlim SaveGate = new(1, 1);

    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/", (HttpContext ctx) => Ok(new JsonObject
        {
            ["protocol"] = Protocol,
            ["features"] = new JsonObject { ["templates"] = ctx.RequestServices.GetService<ILlmTemplateStore>() != null }
        }));
        group.MapGet("/service-types", ServiceTypes);
        group.MapGet("/environment", GetEnvironment);
        group.MapPut("/environment", PutEnvironment);
        group.MapPost("/environment/validate", ValidateEnvironment);
        group.MapPost("/providers/models", ListModels);
        group.MapGet("/templates", ListTemplates);
        group.MapGet("/templates/{name}", GetTemplate);
        group.MapPut("/templates/{name}", PutTemplate);
        group.MapDelete("/templates/{name}", DeleteTemplate);
    }

    // ---- service types

    private static IResult ServiceTypes(HttpContext ctx)
    {
        LlmServiceCatalog catalog = CatalogOf(ctx);
        JsonArray list = [];
        foreach (ILlmService service in catalog.Services)
        {
            LlmProviderDescription description = LlmServiceCatalog.DescribeOf(service);
            JsonObject item = new()
            {
                ["name"] = service.Name,
                ["listsModels"] = description.CanListModels,
                ["allowsCustomModel"] = description.AllowsCustomModel,
                ["schema"] = JsonNode.Parse(description.Schema.ToJson())
            };

            // Optional (added in llm-config-protocol/1 without breaking it): the schema's title and description, so a
            // client can name the service without reading the schema.
            PutText(item, "title", description.Schema.Title);
            PutText(item, "description", description.Schema.Description);
            list.Add(item);
        }

        return Ok(list);
    }

    private static void PutText(JsonObject item, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            item[key] = value.Trim();
        }
    }

    // ---- environment

    private static async Task<IResult> GetEnvironment(HttpContext ctx, CancellationToken ct)
    {
        ILlmEnvironmentStore store = ctx.RequestServices.GetRequiredService<ILlmEnvironmentStore>();
        JsonObject? stored = await store.ReadAsync(ct);
        JsonObject view = (JsonObject?)stored?.DeepClone() ?? Empty();
        LlmEnvironmentMigrator.Migrate(view);
        LlmSecrets.MaskAll(view, CatalogOf(ctx));
        string etag = ETagOf(stored);
        ctx.Response.Headers.ETag = etag;
        view[EtagKey] = etag; // also in the body, for hosts whose CORS setup does not expose the ETag header
        return Ok(view);
    }

    private static async Task<IResult> ValidateEnvironment(HttpContext ctx, CancellationToken ct)
    {
        if (await ReadBody(ctx, ct) is not { } env)
        {
            return Error(400, "The body must be a JSON object (the environment).");
        }

        DropEtag(env);
        List<string> migrationNotes = [.. LlmEnvironmentMigrator.Migrate(env).Notes];
        LlmServiceCatalog catalog = CatalogOf(ctx);
        ILlmEnvironmentStore store = ctx.RequestServices.GetRequiredService<ILlmEnvironmentStore>();
        List<string> errors = [];
        LlmSecrets.Restore(env, await store.ReadAsync(ct), catalog, errors);
        (List<string> found, List<string> warnings) = Validate(ctx, env);
        warnings.InsertRange(0, migrationNotes);
        errors.AddRange(found);
        return Ok(new JsonObject { ["errors"] = Strings(errors), ["warnings"] = Strings(warnings) });
    }

    private static async Task<IResult> PutEnvironment(HttpContext ctx, CancellationToken ct)
    {
        if (await ReadBody(ctx, ct) is not { } env)
        {
            return Error(400, "The body must be a JSON object (the environment).");
        }

        DropEtag(env);
        // Saved with the current keys whatever the client sent (a client of the former protocol sends Roles).
        List<string> migrationNotes = [.. LlmEnvironmentMigrator.Migrate(env).Notes];
        LlmServiceCatalog catalog = CatalogOf(ctx);
        ILlmEnvironmentStore store = ctx.RequestServices.GetRequiredService<ILlmEnvironmentStore>();

        await SaveGate.WaitAsync(ct);
        try
        {
            JsonObject? stored = await store.ReadAsync(ct);
            string current = ETagOf(stored);
            if (ctx.Request.Headers.IfMatch.Count > 0 && !Matches(ctx.Request.Headers.IfMatch.ToString(), current))
            {
                ctx.Response.Headers.ETag = current;
                return Error(409, "The configuration changed since it was read. Read it again before saving.");
            }

            List<string> errors = [];
            LlmSecrets.Restore(env, stored, catalog, errors);
            (List<string> found, List<string> warnings) = Validate(ctx, env);
            warnings.InsertRange(0, migrationNotes);
            errors.AddRange(found);
            if (errors.Count > 0)
            {
                return Error(400, "The configuration is not valid.", errors);
            }

            await store.WriteAsync(env, ct);

            JsonObject view = (JsonObject)env.DeepClone();
            LlmSecrets.MaskAll(view, catalog);
            string saved = ETagOf(await store.ReadAsync(ct));
            ctx.Response.Headers.ETag = saved;
            return Ok(new JsonObject { ["environment"] = view, ["warnings"] = Strings(warnings), ["etag"] = saved });
        }
        finally
        {
            SaveGate.Release();
        }
    }

    /// <summary>
    /// The framework's validation (<see cref="ILlmEnvironmentValidator"/>, the startup's rules) of an environment received as
    /// JSON: read as the configuration it would be in the host's file, with <c>${VARIABLE}</c> references left literal (a
    /// request is not a way to read the process environment; a reference counts as a value present).
    /// </summary>
    private static (List<string> Errors, List<string> Warnings) Validate(HttpContext ctx, JsonObject env)
    {
        ILlmEnvironmentValidator validator = ctx.RequestServices.GetService<ILlmEnvironmentValidator>()
            ?? new LlmEnvironmentValidator(ctx.RequestServices.GetServices<ILlmService>());
        Dictionary<string, string?> values = new(StringComparer.OrdinalIgnoreCase);
        Flatten(env, null, values);
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        LlmEnvironmentValidationResult result = validator.Validate(configuration, new LlmEnvironmentValidationOptions { ExpandEnvironmentVariables = false });
        return ([.. result.Errors.Select(p => p.Message)], [.. result.Warnings.Select(p => p.Message)]);
    }

    /// <summary>
    /// The keys and values a JSON configuration file would give (<c>Providers:Main:BaseUrl</c>, an array item under its index).
    /// Not <c>AddJsonStream</c>: a store of the host may hold two spellings of a key ("ApiKey" and "apiKey"), which the JSON
    /// provider refuses; here, as when configuration sources are layered, the last one wins.
    /// </summary>
    private static void Flatten(JsonNode? node, string? prefix, Dictionary<string, string?> values)
    {
        string Key(string child) => prefix == null ? child : prefix + ConfigurationPath.KeyDelimiter + child;
        switch (node)
        {
            case JsonObject obj:
                foreach ((string key, JsonNode? child) in obj)
                {
                    Flatten(child, Key(key), values);
                }

                break;
            case JsonArray array:
                for (int i = 0; i < array.Count; i++)
                {
                    Flatten(array[i], Key(i.ToString(System.Globalization.CultureInfo.InvariantCulture)), values);
                }

                break;
            case JsonValue value when prefix != null:
                values[prefix] = value.GetValueKind() switch
                {
                    JsonValueKind.String => value.GetValue<string>(),
                    JsonValueKind.True => bool.TrueString,
                    JsonValueKind.False => bool.FalseString,
                    _ => value.ToJsonString()
                };
                break;
            case null when prefix != null:
                values[prefix] = null;
                break;
        }
    }

    // ---- models

    private static async Task<IResult> ListModels(HttpContext ctx, CancellationToken ct)
    {
        if (await ReadBody(ctx, ct, requireObject: true) is not { } body
            || JsonUtil.GetString(body, "name") is not { Length: > 0 } name
            || JsonUtil.GetObject(body, "provider") is not { } provider)
        {
            return ModelError(LlmModelListException.BadConfig, "The body must be { name: string, provider: object }.");
        }

        LlmServiceCatalog catalog = CatalogOf(ctx);
        string type = JsonUtil.GetString(provider, "ServiceType") is { Length: > 0 } t ? t : name;
        ILlmService? service = catalog.Find(type, out string? problem, out _);
        if (service == null)
        {
            return ModelError(LlmModelListException.BadConfig, $"Provider '{name}': {problem}.");
        }

        LlmConfigOptions options = ctx.RequestServices.GetService<LlmConfigOptions>() ?? new LlmConfigOptions();
        JsonObject? stored = await ctx.RequestServices.GetRequiredService<ILlmEnvironmentStore>().ReadAsync(ct);
        JsonObject? saved = JsonUtil.GetObject(JsonUtil.GetObject(stored, "Providers"), name);
        string? baseUrl = JsonUtil.GetString(provider, "BaseUrl");
        string? apiKey = JsonUtil.GetString(provider, "ApiKey");
        string? apiVersion = JsonUtil.GetString(provider, "ApiVersion");
        bool keyIsStored = false;
        if (apiKey == LlmSecrets.Mask)
        {
            if (saved != null)
            {
                // The stored key goes only to the endpoint it was stored for: a changed URL or service would send it elsewhere.
                string? savedType = catalog.Find(JsonUtil.GetString(saved, "ServiceType") is { Length: > 0 } st ? st : name, out _, out _)?.Name;
                string? savedBase = JsonUtil.GetString(saved, "BaseUrl");
                if (!string.Equals(savedType, service.Name, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(Normalize(Expand(baseUrl, savedBase, options)), Normalize(Expand(savedBase, trusted: true, options)), StringComparison.Ordinal))
                {
                    return ModelError(LlmModelListException.NoKey, "You changed the URL or the service type: enter the key again.");
                }

                apiKey = JsonUtil.GetString(saved, "ApiKey");
                keyIsStored = true;
            }
            else
            {
                apiKey = null;
            }

            if (apiKey == LlmSecrets.Mask)
            {
                apiKey = null;
            }
        }

        string? storedKey = JsonUtil.GetString(saved, "ApiKey");
        JObject bag = [];
        if (JsonUtil.GetObject(provider, "Inference") is { } inference)
        {
            foreach ((string key, JsonNode? value) in inference.Where(p => !p.Key.Equals("Options", StringComparison.OrdinalIgnoreCase)))
            {
                bag[key] = value == null ? JValue.CreateNull() : JToken.Parse(value.ToJsonString());
            }

            if (JsonUtil.GetObject(inference, "Options") is { } extra)
            {
                foreach ((string key, JsonNode? value) in extra)
                {
                    bag[key] = value == null ? JValue.CreateNull() : JToken.Parse(value.ToJsonString());
                }
            }
        }

        LlmModelListRequest request = new()
        {
            ProviderName = name,
            BaseUrl = Expand(baseUrl, JsonUtil.GetString(saved, "BaseUrl"), options),
            ApiKey = keyIsStored ? Expand(apiKey, trusted: true, options) : Expand(apiKey, storedKey, options),
            ApiVersion = Expand(apiVersion, JsonUtil.GetString(saved, "ApiVersion"), options),
            Options = bag,
            Handler = options.ModelListHandler,
            Timeout = options.ModelListTimeout
        };

        try
        {
            LlmModelList list = await service.ListModelsAsync(request, ct);
            JsonArray models = [];
            foreach (LlmModelInfo m in list.Models)
            {
                JsonObject item = new() { ["name"] = m.Name };
                Put(item, "displayName", m.DisplayName);
                Put(item, "contextWindow", m.ContextWindow);
                Put(item, "inputPricePerMillion", m.InputPricePerMillion);
                Put(item, "outputPricePerMillion", m.OutputPricePerMillion);
                Put(item, "cachedInputPricePerMillion", m.CachedInputPricePerMillion);
                models.Add(item);
            }

            return Ok(new JsonObject { ["source"] = list.Source, ["models"] = models });
        }
        catch (LlmModelListException ex)
        {
            return ModelError(ex.Code, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The message of an unexpected exception may carry a URL or a key: say only what is safe.
            return ModelError(LlmModelListException.Failed, "The models could not be listed.");
        }
    }

    private static void Put<T>(JsonObject item, string key, T? value)
    {
        if (value != null)
        {
            item[key] = JsonValue.Create(value);
        }
    }

    // ---- templates

    private static async Task<IResult> ListTemplates(HttpContext ctx, CancellationToken ct)
    {
        if (Store(ctx) is not { } store)
        {
            return NoTemplates();
        }

        JsonArray list = [];
        foreach (LlmTemplateInfo t in await store.ListAsync(ct))
        {
            list.Add(new JsonObject { ["name"] = t.Name, ["size"] = t.Size });
        }

        return Ok(list);
    }

    private static async Task<IResult> GetTemplate(HttpContext ctx, string name, CancellationToken ct)
    {
        if (Store(ctx) is not { } store)
        {
            return NoTemplates();
        }

        if (!FolderLlmTemplateStore.IsValidName(name))
        {
            return InvalidName();
        }

        return await store.ReadAsync(name, ct) is { } text
            ? Ok(new JsonObject { ["name"] = name, ["text"] = text })
            : Error(404, $"Template '{name}' does not exist.");
    }

    private static async Task<IResult> PutTemplate(HttpContext ctx, string name, CancellationToken ct)
    {
        if (Store(ctx) is not { } store)
        {
            return NoTemplates();
        }

        if (!FolderLlmTemplateStore.IsValidName(name))
        {
            return InvalidName();
        }

        if (await ReadBody(ctx, ct) is not { } body || JsonUtil.GetString(body, "text") is not { } text)
        {
            return Error(400, "The body must be { text: string }.");
        }

        if (Encoding.UTF8.GetByteCount(text) > MaxTemplateBytes)
        {
            return Error(400, $"A template may not exceed {MaxTemplateBytes} bytes.");
        }

        long size = await store.WriteAsync(name, text, ct);
        return Ok(new JsonObject { ["name"] = name, ["size"] = size });
    }

    private static async Task<IResult> DeleteTemplate(HttpContext ctx, string name, CancellationToken ct)
    {
        if (Store(ctx) is not { } store)
        {
            return NoTemplates();
        }

        if (!FolderLlmTemplateStore.IsValidName(name))
        {
            return InvalidName();
        }

        return await store.DeleteAsync(name, ct) ? HttpResults.NoContent() : Error(404, $"Template '{name}' does not exist.");
    }

    private static ILlmTemplateStore? Store(HttpContext ctx) => ctx.RequestServices.GetService<ILlmTemplateStore>();

    private static IResult NoTemplates() => Error(404, "This server does not store templates.");

    private static IResult InvalidName() => Error(400, "A template name is 1 to 80 characters of [A-Za-z0-9._-] and does not contain '..'.");

    // ---- helpers

    private static LlmServiceCatalog CatalogOf(HttpContext ctx) => new(ctx.RequestServices.GetServices<ILlmService>());

    private static JsonObject Empty() => new() { ["Providers"] = new JsonObject(), [LlmEnvironmentMigrator.ProfilesKey] = new JsonObject() };

    /// <summary>The body as an object, or null when it is empty, not JSON or not an object.</summary>
    private static async Task<JsonObject?> ReadBody(HttpContext ctx, CancellationToken ct, bool requireObject = true)
    {
        _ = requireObject;
        try
        {
            JsonNode? node = await JsonNode.ParseAsync(ctx.Request.Body, documentOptions: Lenient, cancellationToken: ct);
            return node as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ETagOf(JsonObject? section)
        => "\"" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(section?.ToJsonString() ?? string.Empty)))[..32].ToLowerInvariant() + "\"";

    private static bool Matches(string ifMatch, string current)
        => ifMatch.Split(',').Select(v => v.Trim()).Any(v => v == "*" || (v.StartsWith("W/", StringComparison.Ordinal) ? v[2..] : v) == current);

    private static void DropEtag(JsonObject env)
    {
        foreach (string key in JsonUtil.FindKeys(env, EtagKey))
        {
            env.Remove(key);
        }
    }

    private static string Normalize(string? url) => (url ?? string.Empty).Trim().TrimEnd('/');

    /// <summary>
    /// Expands <c>${NAME}</c> as the framework does (word characters only; a variable that does not exist stays literal), and
    /// only when <paramref name="trusted"/> (the value comes from the store) or the name is in
    /// <see cref="LlmConfigOptions.ExpandableVariables"/>. Anything else stays literal: the request is not a way to read the process environment.
    /// </summary>
    private static string? Expand(string? value, bool trusted, LlmConfigOptions options)
        => value == null
            ? null
            : VariableRegex().Replace(value, m => trusted || options.ExpandableVariables.Contains(m.Groups[1].Value)
                ? Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? m.Value
                : m.Value);

    /// <summary>Trusted when <paramref name="value"/> is identical to the value stored for the same provider and property.</summary>
    private static string? Expand(string? value, string? stored, LlmConfigOptions options)
        => Expand(value, value != null && value == stored, options);

    [GeneratedRegex(@"\$\{(\w+)\}")]
    private static partial Regex VariableRegex();

    private static JsonArray Strings(IEnumerable<string> items) => [.. items.Select(i => (JsonNode?)JsonValue.Create(i))];

    private static IResult Ok(JsonNode body) => Json(200, body);

    private static IResult Error(int status, string message, IEnumerable<string>? errors = null)
    {
        JsonObject body = new() { ["error"] = message };
        if (errors != null)
        {
            body["errors"] = Strings(errors);
        }

        return Json(status, body);
    }

    private static IResult ModelError(string code, string message)
        => Json(400, new JsonObject { ["error"] = message, ["code"] = code });

    private static IResult Json(int status, JsonNode body)
        => HttpResults.Text(body.ToJsonString(Output), "application/json; charset=utf-8", Encoding.UTF8, status);
}
