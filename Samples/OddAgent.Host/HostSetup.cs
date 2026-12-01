using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Hosting;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OddAgent.Host;

/// <summary>Registration of the host's services and mapping of its endpoints.</summary>
public static class HostSetup
{
    /// <summary>Registers options, the single shared <see cref="OddRuntime"/> and the host's services.</summary>
    public static IServiceCollection AddOddHost(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<OddHostOptions>(configuration.GetSection(OddHostOptions.SectionName));
        services.Configure<JsonOptions>(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        });

        services.AddSingleton(sp => HostConfig.Resolve(
            sp.GetRequiredService<IOptions<OddHostOptions>>().Value,
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<IHostEnvironment>().ContentRootPath));

        // One engine for the whole host: the framework keeps process-wide registries (middlewares, schemas), see OddRuntime.
        services.AddSingleton(sp =>
        {
            ResolvedHostOptions options = sp.GetRequiredService<ResolvedHostOptions>();
            AllowListStore allowList;
            try
            {
                allowList = new AllowListStore(options.AllowListFile);
            }
            catch (InvalidDataException e)
            {
                throw new OddConfigurationException(e.Message);
            }

            return OddRuntime.Create(new OddRuntimeOptions
            {
                RepoRoot = options.RepoRoot,
                DocsRoot = options.DocsRoot,
                Settings = OddSettings.Load(options.SettingsFile),
                AllowListStore = allowList
            });
        });

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(sp =>
        {
            ResolvedHostOptions options = sp.GetRequiredService<ResolvedHostOptions>();
            return new GlobalBudget(options.MaxGlobalCostUsd, options.PersistenceDir, sp.GetRequiredService<TimeProvider>());
        });
        services.AddSingleton(sp =>
        {
            ResolvedHostOptions options = sp.GetRequiredService<ResolvedHostOptions>();
            OddSettings settings = sp.GetRequiredService<OddRuntime>().Options.Settings;
            return new SecretRedactor([options.HostApiKey, settings.ApiKey, Environment.GetEnvironmentVariable(settings.ApiKeyEnvVar)]);
        });
        services.AddSingleton(sp => new EventProjector(sp.GetRequiredService<SecretRedactor>(), sp.GetRequiredService<ResolvedHostOptions>().EventTextMaxChars));
        services.AddSingleton<ConversationStore>();
        services.AddSingleton<TurnService>();
        services.AddHostedService<ConversationJanitor>();
        return services;
    }

    /// <summary>
    /// Moves the current directory out of the repository (next to the settings file, which is outside it) and refuses to start when a <c>dotnet.exe</c> or
    /// <c>git.exe</c> sits where Windows would find it before <c>PATH</c> (see <see cref="ProcessHardening"/>).
    /// </summary>
    public static void HardenProcess(this WebApplication app)
    {
        ResolvedHostOptions options = app.Services.GetRequiredService<ResolvedHostOptions>();
        string safe = ProcessHardening.MoveCurrentDirectoryOutside(options.RepoRoot, Path.GetDirectoryName(options.SettingsFile)!);
        ProcessHardening.Enforce(options.RepoRoot, AppContext.BaseDirectory, safe);
    }

    /// <summary>Maps <c>POST /turn</c>, <c>GET /events</c> and <c>GET /health</c>.</summary>
    public static WebApplication MapOddHost(this WebApplication app)
    {
        ResolvedHostOptions options = app.Services.GetRequiredService<ResolvedHostOptions>();
        SecretRedactor redactor = app.Services.GetRequiredService<SecretRedactor>();

        // DNS-rebinding guard: a page on another origin can make the browser send requests to 127.0.0.1 under its own name. Only the configured Host values pass.
        app.Use(async (context, next) =>
        {
            HostString host = context.Request.Host;
            if (!HostConfig.IsHostAllowed(host.Host, host.Port, options))
            {
                context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
                await context.Response.WriteAsJsonAsync(new { error = "host_not_allowed", message = "The Host header is not one this host answers to (OddHost:AllowedHosts)." });
                return;
            }

            // Bound the body before anything reads it.
            if (context.Request.ContentLength is { } length && length > options.MaxRequestBodyBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await context.Response.WriteAsJsonAsync(new { error = "body_too_large", message = $"The request body is {length} bytes; the limit is {options.MaxRequestBodyBytes}." });
                return;
            }

            if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            {
                limit.MaxRequestBodySize = options.MaxRequestBodyBytes;
            }

            await next();
        });

        app.Use(async (context, next) =>
        {
            PathString path = context.Request.Path;
            if (options.HostApiKey is { } key && (path.StartsWithSegments("/turn") || path.StartsWithSegments("/events")) && !KeyMatches(context.Request, key))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Bearer";
                await context.Response.WriteAsJsonAsync(new { error = "unauthorized", message = "A valid API key is required (X-Api-Key or Authorization: Bearer)." });
                return;
            }

            await next();
        });

        app.MapGet("/health", () => Results.Json(new { status = "ok" }));

        app.MapPost("/turn", async (HttpContext http, TurnService turns) =>
        {
            TurnRequest? request;
            try
            {
                request = await http.Request.ReadFromJsonAsync<TurnRequest>(http.RequestAborted);
            }
            catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return Error(413, "body_too_large", "The request body is over the limit.");
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or BadHttpRequestException)
            {
                return Error(400, "invalid_json", "The body is not a valid JSON turn request.");
            }

            if (request is null)
            {
                return Error(400, "invalid_json", "The body is empty.");
            }

            try
            {
                return Results.Json(await turns.RunAsync(request, http.RequestAborted));
            }
            catch (HostException e)
            {
                return Error(e.Status, e.Code, redactor.Clip(e.Message, 500)!, e.Extra);
            }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
            {
                return Results.StatusCode(499);
            }
        });

        app.MapGet("/events", async (HttpContext http, TurnService turns, string? idConversacion, string? lastEventId) =>
        {
            Conversation? conversation = turns.FindConversation(idConversacion);
            if (conversation is null)
            {
                await Error(idConversacion is null ? 400 : 404, idConversacion is null ? "invalid_request" : "conversation_not_found",
                    idConversacion is null ? "idConversacion is required." : "Unknown idConversacion.").ExecuteAsync(http);
                return;
            }

            long cursor = long.TryParse(http.Request.Headers["Last-Event-ID"].FirstOrDefault() ?? lastEventId, out long parsed) && parsed > 0 ? parsed : 0;
            await SseWriter.StreamAsync(http, conversation.Feed, cursor, options.KeepAlive);
        });

        return app;
    }

    private static IResult Error(int status, string code, string message, object? extra = null)
        => Results.Json(new ErrorBody(code, message, extra as PermissionInfo), statusCode: status);

    private static bool KeyMatches(HttpRequest request, string expected)
    {
        string? presented = request.Headers["X-Api-Key"].FirstOrDefault();
        if (string.IsNullOrEmpty(presented))
        {
            string? authorization = request.Headers.Authorization.FirstOrDefault();
            if (authorization is not null && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                presented = authorization["Bearer ".Length..].Trim();
            }
        }

        if (string.IsNullOrEmpty(presented))
        {
            return false;
        }

        // Hash both sides so the comparison takes the same time whatever the length or the first differing byte.
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(presented)), SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
    }

    private sealed record ErrorBody(string Error, string Message, PermissionInfo? Permission);
}

/// <summary>Drops expired conversations once a minute.</summary>
public sealed class ConversationJanitor(ConversationStore store, ILogger<ConversationJanitor> logger) : BackgroundService
{
    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                int removed = store.Purge();
                if (removed > 0)
                {
                    logger.LogInformation("Dropped {Count} expired conversations", removed);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }
}

/// <summary>Writes a conversation's feed as Server-Sent Events.</summary>
public static class SseWriter
{
    /// <summary>
    /// Sends what is after <paramref name="cursor"/>, then every new event, with a keep-alive comment after <paramref name="keepAlive"/> of silence.
    /// Returns when the client disconnects or the conversation is gone.
    /// </summary>
    public static async Task StreamAsync(HttpContext http, EventFeed feed, long cursor, TimeSpan keepAlive)
    {
        HttpResponse response = http.Response;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers["X-Accel-Buffering"] = "no";
        CancellationToken ct = http.RequestAborted;
        try
        {
            await response.WriteAsync(": connected\n\n", ct);
            await response.Body.FlushAsync(ct);
            while (!ct.IsCancellationRequested)
            {
                FeedRead read = feed.ReadAfter(cursor);
                if (read.Gap)
                {
                    await response.WriteAsync("event: odd.gap\ndata: {\"type\":\"odd.gap\",\"message\":\"older events were dropped from the buffer\"}\n\n", ct);
                }

                foreach (FeedEvent evt in read.Events)
                {
                    await response.WriteAsync($"id: {evt.Id}\nevent: {evt.Type}\ndata: {evt.Json}\n\n", ct);
                    cursor = evt.Id;
                }

                if (read.Events.Count > 0)
                {
                    await response.Body.FlushAsync(ct);
                    continue;
                }

                if (read.Completed)
                {
                    return;
                }

                try
                {
                    await read.Signal.WaitAsync(keepAlive, ct);
                }
                catch (TimeoutException)
                {
                    await response.WriteAsync(": keep-alive\n\n", ct);
                    await response.Body.FlushAsync(ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The client went away: a clean end.
        }
    }
}
