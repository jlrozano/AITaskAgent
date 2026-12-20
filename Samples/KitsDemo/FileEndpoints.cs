using KitsDemo.Tools;
using Microsoft.Net.Http.Headers;

namespace KitsDemo;

/// <summary>
/// The files of <c>create_download</c>, by session (<c>sid</c> in the query: the agents tab's session id, or
/// <c>chat:{sessionId}</c> for the chat tab). A file of another session, an unknown id or another name answer 404, as if
/// it did not exist. A download is always an attachment of type <c>application/octet-stream</c>: the browser never
/// renders what a model wrote.
/// </summary>
public static class FileEndpoints
{
    public static void MapFileEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/files", (string? sid, HttpContext http, DownloadStore store) =>
            !DownloadStore.IsValidSession(sid)
                ? InvalidSid(http)
                : Results.Json(new
                {
                    files = store.List(sid!).Select(f => new { id = f.Id, name = f.Name, size = f.Size, createdAt = f.CreatedAt, url = f.Url }),
                }));

        app.MapGet("/api/files/{id}/{name}", (string id, string name, string? sid, HttpContext http, DownloadStore store) =>
        {
            if (!DownloadStore.IsValidSession(sid) || !store.TryOpen(sid!, id, name, out DownloadEntry? entry, out Stream? content))
            {
                return Results.NotFound();
            }

            ContentDispositionHeaderValue disposition = new("attachment");
            disposition.SetHttpFileName(entry!.Name);
            IHeaderDictionary headers = http.Response.Headers;
            headers.ContentDisposition = disposition.ToString();
            headers.XContentTypeOptions = "nosniff";
            headers.CacheControl = "no-store";
            headers.ContentSecurityPolicy = "sandbox";
            return Results.Stream(content!, "application/octet-stream");
        });

        app.MapDelete("/api/files/{id}", (string id, string? sid, DownloadStore store) =>
            DownloadStore.IsValidSession(sid) && store.Delete(sid!, id) ? Results.NoContent() : Results.NotFound());

        app.MapDelete("/api/files", (string? sid, HttpContext http, DownloadStore store) =>
            !DownloadStore.IsValidSession(sid)
                ? InvalidSid(http)
                : Results.Json(new { deleted = store.DeleteAll(sid!) }));
    }

    /// <summary>The 400 of a missing or invalid <c>sid</c>, in the language of the request.</summary>
    private static IResult InvalidSid(HttpContext http) =>
        Results.Json(new
        {
            code = "request.invalid",
            message = DemoLanguage.Of(http.Request).Pick("The 'sid' parameter is missing or not valid.", "Falta el parámetro 'sid' o no es válido."),
        }, statusCode: StatusCodes.Status400BadRequest);
}
