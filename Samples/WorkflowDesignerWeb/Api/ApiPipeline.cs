using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using System.Text.Json;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Library;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesignerWeb.Api;

/// <summary>Limits of the web layer (request body size).</summary>
/// <param name="MaxBodyBytes">Largest JSON body.</param>
/// <param name="MaxPluginUploadBytes">Largest <c>.nupkg</c> of <c>POST /api/plugins/files</c> (<c>WorkflowDesigner:MaxPluginUploadBytes</c>, 100 MiB).</param>
public sealed record WebLimits(int MaxBodyBytes, long MaxPluginUploadBytes = 100L * 1024 * 1024);

/// <summary>Thrown by endpoint helpers to answer with a given <see cref="ApiError"/>.</summary>
public sealed class ApiException(ApiError error) : Exception(error.Error)
{
    public ApiError Error { get; } = error;
}

/// <summary>Reads JSON request bodies (and the zip of an import) with a size limit.</summary>
public static class RequestBody
{
    /// <summary>Deserializes the body; a missing, oversized or malformed body is an <see cref="ApiException"/>.</summary>
    public static async Task<T> ReadAsync<T>(HttpContext context) where T : class
    {
        var limit = context.RequestServices.GetRequiredService<WebLimits>().MaxBodyBytes;
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                throw new ApiException(ApiErrors.TooLarge());
            }

            buffer.Write(chunk, 0, read);
        }

        if (buffer.Length == 0)
        {
            throw new ApiException(ApiErrors.BadRequest("A JSON body is required."));
        }

        var options = context.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        try
        {
            return JsonSerializer.Deserialize<T>(buffer.ToArray(), options)
                   ?? throw new ApiException(ApiErrors.BadRequest("A JSON object is required."));
        }
        catch (JsonException ex)
        {
            throw new ApiException(ApiErrors.BadRequest($"The body is not valid JSON or has an unexpected shape: {ex.Message}"));
        }
    }

    /// <summary>Like <see cref="ReadAsync{T}"/>, but an absent body gives <c>null</c> (endpoints whose body is optional).</summary>
    public static async Task<T?> ReadOptionalAsync<T>(HttpContext context) where T : class
    {
        var hasBody = context.Request.ContentLength > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding");
        return hasBody ? await ReadAsync<T>(context) : null;
    }

    /// <summary>The raw body, at most <paramref name="limit"/> bytes (more is a 413); an empty body is a 400.</summary>
    public static async Task<byte[]> ReadBytesAsync(HttpContext context, long limit, string tooLargeMessage)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                throw new ApiException(ApiErrors.TooLarge(tooLargeMessage));
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.Length == 0 ? throw new ApiException(ApiErrors.BadRequest("A body is required.")) : buffer.ToArray();
    }
}

/// <summary>
/// Middleware of <c>/api</c>: JSON-only bodies on POST/PUT (a zip on the import route), early 413, and one place that
/// maps the Core's exceptions to the contract's statuses (architecture §6, §12). Unexpected errors are logged and
/// answered without their message.
/// </summary>
public static class ApiPipeline
{
    /// <summary>The route that imports a package: it takes a zip instead of JSON (specification §9.2), with its own size limit.</summary>
    public const string ImportPath = "/api/packages/import";

    /// <summary>The routes that import a zip: packages and the two library kinds (<c>/api/library/configs|templates/import</c>).</summary>
    public static bool IsImportPath(PathString path)
    {
        var value = path.Value?.TrimEnd('/');
        return string.Equals(value, ImportPath, StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "/api/library/configs/import", StringComparison.OrdinalIgnoreCase)
               || string.Equals(value, "/api/library/templates/import", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The route that adds a <c>.nupkg</c> to the local repository of plugins: the raw file as the body, with its own size limit (architecture §25.10).</summary>
    public const string PluginUploadPath = "/api/plugins/files";

    /// <summary>True for <see cref="PluginUploadPath"/>.</summary>
    public static bool IsPluginUploadPath(PathString path)
        => string.Equals(path.Value?.TrimEnd('/'), PluginUploadPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>Size limit of an imported zip (RN-04): 20 MiB.</summary>
    public static readonly long ImportLimit = new PackageLimits().MaxZipBytes;

    /// <summary>Message of the 413 of an oversized zip.</summary>
    public static readonly string ZipTooLarge = $"The zip exceeds the maximum size of {ImportLimit / (1024 * 1024)} MiB.";

    private static readonly string[] ZipTypes = ["application/zip", "application/x-zip-compressed", "application/octet-stream"];

    public static IApplicationBuilder UseApiPipeline(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments("/api"))
            {
                await next(context);
                return;
            }

            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("WorkflowDesignerWeb.Api");
            try
            {
                if (GuardBody(context) is { } rejection)
                {
                    await rejection.ToResult().ExecuteAsync(context);
                    return;
                }

                await next(context);
                await FixEmptyErrorsAsync(context);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // The client went away.
            }
            catch (Exception ex) when (!context.Response.HasStarted)
            {
                var error = Map(ex);
                if (error == null)
                {
                    logger.LogError(ex, "Unhandled error in {Method} {Path}", context.Request.Method, context.Request.Path);
                    error = new ApiError("Internal error.") { Status = StatusCodes.Status500InternalServerError };
                }

                context.Response.Clear();
                await error.ToResult().ExecuteAsync(context);
            }
        });

    /// <summary>A body (declared length or chunked) on POST/PUT must be JSON and not exceed the limit (a zip for the import route).</summary>
    private static ApiError? GuardBody(HttpContext context)
    {
        var request = context.Request;
        if (!HttpMethods.IsPost(request.Method) && !HttpMethods.IsPut(request.Method))
        {
            return null;
        }

        var hasBody = request.ContentLength > 0 || request.Headers.ContainsKey("Transfer-Encoding");
        if (!hasBody)
        {
            return null;
        }

        if (HttpMethods.IsPost(request.Method) && IsImportPath(request.Path))
        {
            var type = (request.ContentType ?? string.Empty).Split(';', 2)[0].Trim();
            if (!ZipTypes.Contains(type, StringComparer.OrdinalIgnoreCase))
            {
                return new ApiError("The body must be a zip (Content-Type: application/zip).")
                {
                    Status = StatusCodes.Status415UnsupportedMediaType
                };
            }

            // Kestrel's own limit (the JSON one) would cut the zip first; this route has its own.
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
            {
                feature.MaxRequestBodySize = ImportLimit;
            }

            return request.ContentLength > ImportLimit ? ApiErrors.TooLarge(ZipTooLarge) : null;
        }

        if (HttpMethods.IsPost(request.Method) && IsPluginUploadPath(request.Path))
        {
            var type = (request.ContentType ?? string.Empty).Split(';', 2)[0].Trim();
            if (!ZipTypes.Contains(type, StringComparer.OrdinalIgnoreCase))
            {
                return new ApiError("The body must be the .nupkg itself (Content-Type: application/octet-stream or application/zip).")
                {
                    Status = StatusCodes.Status415UnsupportedMediaType
                };
            }

            var cap = context.RequestServices.GetRequiredService<WebLimits>().MaxPluginUploadBytes;
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
            {
                feature.MaxRequestBodySize = cap;
            }

            return request.ContentLength > cap ? ApiErrors.TooLarge($"The package exceeds the maximum size of {cap / (1024 * 1024)} MiB.") : null;
        }

        if (!IsJson(request.ContentType))
        {
            return new ApiError("The body must be JSON (Content-Type: application/json).")
            {
                Status = StatusCodes.Status415UnsupportedMediaType
            };
        }

        var limit = context.RequestServices.GetRequiredService<WebLimits>().MaxBodyBytes;
        return request.ContentLength > limit ? ApiErrors.TooLarge() : null;
    }

    /// <summary><c>application/json</c> or <c>application/*+json</c>, with any parameters.</summary>
    public static bool IsJson(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }

        var type = contentType.Split(';', 2)[0].Trim();
        return type.Equals("application/json", StringComparison.OrdinalIgnoreCase)
               || (type.StartsWith("application/", StringComparison.OrdinalIgnoreCase) && type.EndsWith("+json", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Unknown <c>/api</c> routes and wrong methods answer with the API's error body, not an empty one.</summary>
    private static async Task FixEmptyErrorsAsync(HttpContext context)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        ApiError? error = null;
        if (context.Response.StatusCode == StatusCodes.Status404NotFound && context.GetEndpoint() == null)
        {
            error = ApiErrors.NotFound("Unknown API route.");
        }
        else if (context.Response.StatusCode == StatusCodes.Status405MethodNotAllowed && context.Response.ContentLength is null or 0)
        {
            error = new ApiError("Method not allowed.") { Status = StatusCodes.Status405MethodNotAllowed };
        }

        if (error != null)
        {
            await error.ToResult().ExecuteAsync(context);
        }
    }

    /// <summary>The contract's status for a Core or request exception; null when it is not an expected one.</summary>
    public static ApiError? Map(Exception ex) => ex switch
    {
        ApiException api => api.Error,
        // Local repository of .nupkg files (architecture §25.10): what the file is, not what the request is.
        AITaskAgent.NugetLoader.NupkgException nupkg => new ApiError(nupkg.Message)
        {
            Status = nupkg.Code switch
            {
                "package_conflict" => StatusCodes.Status409Conflict,
                "too_large" => StatusCodes.Status413PayloadTooLarge,
                _ => StatusCodes.Status400BadRequest
            },
            Code = nupkg.Code
        },
        BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge } => ApiErrors.TooLarge(),
        BadHttpRequestException bad => ApiErrors.BadRequest(bad.Message),
        InvalidWorkspaceNameException name => ApiErrors.BadRequest(name.Message),
        WorkflowYamlException yaml => ApiErrors.Unprocessable(yaml.Message, yaml.Errors),
        WorkflowValidationException validation => ApiErrors.Unprocessable(validation.Message, validation.Errors),
        EnvironmentValidationException env => ApiErrors.Unprocessable(env.Message, env.Errors),
        // Secrets (core-api §10.1). Most specific first: both typed cases descend from ApiKeyDecryptionException. No message
        // carries a value, its encryption or the password; `provider` only names the provider or server.
        SecretsLockedException locked => ApiErrors.Locked(locked.Message, locked.Code),
        WrongMasterKeyException wrong => new ApiError(wrong.Message) { Status = StatusCodes.Status422UnprocessableEntity, Code = wrong.Code },
        ApiKeyDecryptionException key => new ApiError(key.Message)
        {
            Status = StatusCodes.Status422UnprocessableEntity,
            Code = key.Code,
            Extra = string.IsNullOrEmpty(key.Provider) ? null : new() { ["provider"] = key.Provider }
        },
        // Listing a provider's models (core-api §11): what is wrong with the provider's configuration is a 422, what the provider (or the
        // network) answers is a 502. Messages carry no key and no provider body.
        ProviderModelsException models => new ApiError(models.Message)
        {
            Status = models.Code is "models_unauthorized" or "models_unreachable" or "models_failed"
                ? StatusCodes.Status502BadGateway
                : StatusCodes.Status422UnprocessableEntity,
            Code = models.Code
        },
        // Library and templates (core-api §10.2, §10.3). TemplateParameterException and the other two template errors are
        // ArgumentExceptions, and LibraryItemNotFoundException a FileNotFoundException: they must come before those.
        TemplateParameterException parameters => new ApiError(parameters.Message, parameters.Errors)
        {
            Status = StatusCodes.Status422UnprocessableEntity,
            Code = "invalid_parameters"
        },
        InvalidTemplateException template => new ApiError(template.Message, template.Errors)
        {
            Status = StatusCodes.Status422UnprocessableEntity,
            Code = "invalid_template"
        },
        InvalidTemplateSelectionException selection => new ApiError(selection.Message)
        {
            Status = StatusCodes.Status422UnprocessableEntity,
            Code = "invalid_selection"
        },
        LibraryItemNotFoundException item => new ApiError(item.Message) { Status = StatusCodes.Status404NotFound, Code = "library_item_not_found" },
        LibraryNameConflictException taken => new ApiError(taken.Message) { Status = StatusCodes.Status409Conflict, Code = "library_name_conflict" },
        // Packages (core-api §9.2). Most specific first: PackageTooLarge is an InvalidPackage, PackageNotFound a FileNotFound.
        PackageTooLargeException large => new ApiError(large.Message)
        {
            Status = StatusCodes.Status413PayloadTooLarge,
            Code = large.Code,
            Extra = large.Entry == null ? null : new() { ["entry"] = large.Entry }
        },
        InvalidPackageException invalid => new ApiError(invalid.Message)
        {
            Status = StatusCodes.Status422UnprocessableEntity,
            Code = invalid.Code,
            Extra = invalid.Entry == null ? null : new() { ["entry"] = invalid.Entry }
        },
        PackageNotFoundException missing => new ApiError(missing.Message) { Status = StatusCodes.Status404NotFound, Code = "package_not_found" },
        PackageNotOpenException notOpen => new ApiError(notOpen.Message) { Status = StatusCodes.Status404NotFound, Code = "package_not_open" },
        DuplicatePackageIdException duplicate => new ApiError(duplicate.Message)
        {
            Status = StatusCodes.Status409Conflict,
            Code = "duplicate-id",
            Extra = new() { ["files"] = duplicate.Files }
        },
        PackageNameConflictException taken => new ApiError(taken.Message) { Status = StatusCodes.Status409Conflict, Code = "name_conflict" },
        PackageConflictException changed => new ApiError(changed.Message)
        {
            Status = StatusCodes.Status409Conflict,
            Code = "conflict",
            Extra = new() { ["conflict"] = changed.Conflict, ["savedAt"] = changed.SavedAt }
        },
        PackageHasChangesException has => new ApiError(has.Message) { Status = StatusCodes.Status409Conflict, Code = "has_changes" },
        PackageOpenException open => new ApiError(open.Message) { Status = StatusCodes.Status409Conflict, Code = "package_open" },
        PackageReadOnlyException readOnly => ApiErrors.Locked(readOnly.Message, "read_only",
            readOnly.LockedBy == null ? null : new() { ["lockedBy"] = readOnly.LockedBy }),
        RunLimitExceededException limit => ApiErrors.Conflict(limit.Message),
        SuspendedRunConflictException conflict => ApiErrors.Conflict(conflict.Message),
        WorkflowDesigner.Core.Sessions.SessionConflictException conflict => ApiErrors.Conflict(conflict.Message),
        KeyNotFoundException missing => ApiErrors.NotFound(missing.Message),
        FileNotFoundException notFound => ApiErrors.NotFound(notFound.Message),
        InvalidDataException data => ApiErrors.Unprocessable(data.Message),
        ArgumentException arg => ApiErrors.BadRequest(arg.Message),
        _ => null
    };
}
