using AITaskAgent.CSharp;
using System.Text.Json.Serialization;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesignerWeb.Api;

/// <summary>Body of <c>POST /api/code/complete</c>.</summary>
/// <param name="Language">Only <c>csharp</c> (JavaScript, JSON and YAML complete in the client).</param>
/// <param name="Text">A step body (with <paramref name="StepId"/>) or <c>csharp/shared.cs</c>.</param>
/// <param name="Caret">Offset of the caret in <paramref name="Text"/>.</param>
/// <param name="PackageId">The open package whose shared file, schemas and NuGet packages the code sees; null for none.</param>
/// <param name="StepId">The <c>CSharpStep</c> whose body <paramref name="Text"/> is; null for the shared file.</param>
public sealed record CodeCompleteRequest(string? Language, string? Text, int? Caret, string? PackageId = null, string? StepId = null);

/// <summary>Body of <c>POST /api/packages/{id}/code/check</c> (architecture §14.7).</summary>
/// <param name="Language"><c>csharp</c> (the text is <c>csharp/shared.cs</c>) or <c>javascript</c> (the text is the library <paramref name="Library"/>).</param>
/// <param name="Text">The editor's text, not saved.</param>
/// <param name="Library">JavaScript: the library name the text is (an existing one or a new one).</param>
/// <param name="Function">JavaScript, optional: a function the library must export.</param>
public sealed record CodeCheckRequest(string? Language, string? Text, string? Library = null, string? Function = null);

/// <summary>Body of <c>POST /api/packages/{id}/code/check-step</c>: the code of one code step, not saved (architecture §14.8).</summary>
/// <param name="Language"><c>javascript</c> (the text is the <c>script</c> of a <c>ScriptStep</c>) or <c>csharp</c> (the <c>code</c> of a <c>CSharpStep</c>).</param>
/// <param name="StepType">Optional: <c>ScriptStep</c> or <c>CSharpStep</c>; when given it has to match <paramref name="Language"/>.</param>
/// <param name="StepId">The step's id: what the errors are reported under and, in C#, the name of the generated method.</param>
/// <param name="Text">The editor's text, not saved: the body of the step's function or method.</param>
/// <param name="Uses">JavaScript, optional: the step's <c>uses</c>. When given, the static hints of the validation are added (a <c>require</c> or a <c>host.x.y(</c> not declared, unknown names).</param>
/// <param name="Allow">JavaScript, optional: the step's <c>allow</c> (read only with <paramref name="Uses"/>).</param>
public sealed record StepCodeCheckRequest(
    string? Language, string? StepType, string? StepId, string? Text, IReadOnlyList<string>? Uses = null, IReadOnlyList<string>? Allow = null);

/// <summary>One proposal (<see cref="CSharpCompletionItem"/> on the wire; a zero boost is left out).</summary>
public sealed record CodeCompletionItemDto(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("detail")] string? Detail,
    [property: JsonPropertyName("boost")] int? Boost)
{
    /// <summary>What the symbol is, in one line (the Spanish meaning of a hook argument, or the XML summary); shown beside the list. Additive (2026-10-23).</summary>
    [JsonPropertyName("info")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Info { get; init; }
}

/// <summary>Answer of <c>GET /api/help/{topic}</c>: the Markdown of a topic (<see cref="HelpTopics"/>).</summary>
public sealed record HelpTopicDto(
    [property: JsonPropertyName("topic")] string Topic,
    [property: JsonPropertyName("markdown")] string Markdown);

/// <summary>Answer of <c>POST /api/code/complete</c>: the range to replace (offsets of the request's text) and the proposals.</summary>
public sealed record CodeCompletionDto(
    [property: JsonPropertyName("from")] int From,
    [property: JsonPropertyName("to")] int To,
    [property: JsonPropertyName("items")] IReadOnlyList<CodeCompletionItemDto> Items,
    [property: JsonPropertyName("timedOut")] bool? TimedOut = null);

/// <summary>
/// The backend of the code editor (architecture §8.1): C# completion through the package's unit and the validator skeletons. The
/// routes are under <c>/api</c>, so the cross-site guard and the body limits of every route apply.
/// </summary>
public static class CodeEndpoints
{
    /// <summary>Longest text completed (characters): a step body or a shared file larger than this is a 413.</summary>
    public const int MaxTextChars = 256 * 1024;

    // Completions are CPU work: at most two at once; waiting for a slot counts against the timeout. Internal for the test of the timeout,
    // which holds both slots so that the request times out whatever the speed of the machine.
    internal static readonly SemaphoreSlim Gate = new(2, 2);

    // Checks compile a whole unit or start a script worker: at most two at once, apart from the completions. Internal for the tests of
    // the timeout, like Gate.
    internal static readonly SemaphoreSlim CheckGate = new(2, 2);

    public static void MapCodeEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/code");

        group.MapPost("/complete", async (HttpContext context, PackageStore store, CodeCompletion completion, IConfiguration configuration) =>
        {
            var body = await RequestBody.ReadAsync<CodeCompleteRequest>(context);
            if (!string.Equals(body.Language, "csharp", StringComparison.Ordinal))
            {
                throw new ApiException(ApiErrors.BadRequest($"Completion is only offered for 'csharp' (got '{body.Language}'): JavaScript, JSON and YAML complete in the editor.") with { Code = "unsupported_language" });
            }

            var text = body.Text ?? throw new ApiException(ApiErrors.BadRequest("'text' is required."));
            if (text.Length > MaxTextChars)
            {
                throw new ApiException(ApiErrors.TooLarge($"The text exceeds the maximum of {MaxTextChars / 1024} Ki characters."));
            }

            if (body.Caret is not { } caret || caret < 0 || caret > text.Length)
            {
                throw new ApiException(ApiErrors.BadRequest($"'caret' must be between 0 and the length of the text ({text.Length})."));
            }

            IPackageFolder? package = string.IsNullOrEmpty(body.PackageId) ? null : PackageEndpoints.Session(store, body.PackageId);
            var timeout = TimeSpan.FromMilliseconds(Math.Max(1, configuration.GetValue("WorkflowDesigner:CodeCompletionTimeoutMilliseconds", 5000)));
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            limit.CancelAfter(timeout);
            var timedOut = new CodeCompletionDto(caret, caret, [], TimedOut: true);
            try
            {
                await Gate.WaitAsync(limit.Token);
            }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            {
                return Results.Json(timedOut);
            }

            Task<CSharpCompletionList> work;
            try
            {
                work = completion.CompleteCSharpAsync(package, new CSharpCompletionRequest(text, caret, body.StepId), limit.Token);
            }
            catch
            {
                Gate.Release();
                throw;
            }

            // The slot is freed when the work really ends, not when the request gives up on it.
            _ = work.ContinueWith(t =>
            {
                _ = t.Exception;
                Gate.Release();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            try
            {
                var list = await work.WaitAsync(limit.Token);
                return Results.Json(new CodeCompletionDto(
                    list.From, list.To, [.. list.Items.Select(i => new CodeCompletionItemDto(i.Label, i.Kind, i.Detail, i.Boost == 0 ? null : i.Boost) { Info = i.Documentation })]));
            }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            {
                return Results.Json(timedOut);
            }
        });

        group.MapGet("/snippets", () => Results.Json(new { snippets = CodeCompletion.Snippets() }));

        // «Comprobar» of the hook and validator dialogs: compiles (C#) or compiles and lists (JavaScript) the editor's text without saving it.
        // Nothing is written to the package and none of the author's code runs in this process (JavaScript runs only inside the script worker,
        // with the run's limits, to list its exports). A check that does not end in time answers { timedOut: true }.
        app.MapPost("/api/packages/{id}/code/check", async (string id, HttpContext context, PackageStore store, CodeCompletion code, IConfiguration configuration) =>
        {
            var session = PackageEndpoints.Session(store, id);
            var body = await RequestBody.ReadAsync<CodeCheckRequest>(context);
            var text = CheckedText(body.Text);
            var javascript = IsJavaScript(body.Language);
            if (javascript && (string.IsNullOrEmpty(body.Library) || !WorkspaceStore.IsValidName(body.Library)))
            {
                throw new ApiException(new ApiError($"'{body.Library}' is not a valid library name (letters, digits, '-' and '_').") { Code = "invalid_script_name" });
            }

            return await CheckAsync(context, configuration, token => javascript
                ? code.CheckJavaScriptAsync(session, body.Library!, text, body.Function, token)
                : code.CheckCSharpAsync(session, text, token));
        });

        // «Comprobar» of the code dialog of a ScriptStep or a CSharpStep (architecture §14.8): the same guarantees, gate and timeout as the check
        // above, for the code of one step. JavaScript: the step's function in the bundle a run compiles, with the libraries of the run's catalog,
        // compiled in the script worker and not run. C#: the step's method over the package's unit (saved shared.cs, schemas, locked NuGet
        // packages), compiled in memory. Lines and columns are those of the text sent.
        app.MapPost("/api/packages/{id}/code/check-step", async (string id, HttpContext context, PackageStore store, CodeCompletion code, IConfiguration configuration) =>
        {
            var session = PackageEndpoints.Session(store, id);
            var body = await RequestBody.ReadAsync<StepCodeCheckRequest>(context);
            var text = CheckedText(body.Text);
            var javascript = IsJavaScript(body.Language);
            if (body.StepType is { } stepType && stepType != (javascript ? "ScriptStep" : "CSharpStep"))
            {
                throw new ApiException(ApiErrors.BadRequest(
                    $"'stepType' must be '{(javascript ? "ScriptStep" : "CSharpStep")}' for '{body.Language}' (got '{stepType}').") with { Code = "unsupported_step_type" });
            }

            var stepId = string.IsNullOrWhiteSpace(body.StepId) ? throw new ApiException(ApiErrors.BadRequest("'stepId' is required.")) : body.StepId;
            return await CheckAsync(context, configuration, token => javascript
                ? code.CheckJavaScriptStepAsync(session, stepId, text, body.Uses, body.Allow, token)
                : code.CheckCSharpStepAsync(session, stepId, text, token));
        });

        // The help of the code dialogs (hooks, validators and the code steps; Markdown, embedded in WorkflowDesigner.Core): the list and one topic.
        app.MapGet("/api/help", () => Results.Json(new { topics = HelpTopics.All() }));
        app.MapGet("/api/help/{topic}", (string topic) => HelpTopics.Read(topic) is { } markdown
            ? Results.Json(new HelpTopicDto(topic, markdown))
            : throw new ApiException(ApiErrors.NotFound($"There is no help topic '{topic}'.") with { Code = "help_topic_not_found" }));
    }

    /// <summary>The text of a check: required, and no longer than <see cref="MaxTextChars"/> (413).</summary>
    private static string CheckedText(string? text)
    {
        if (text == null)
        {
            throw new ApiException(ApiErrors.BadRequest("'text' is required."));
        }

        return text.Length > MaxTextChars
            ? throw new ApiException(ApiErrors.TooLarge($"The text exceeds the maximum of {MaxTextChars / 1024} Ki characters."))
            : text;
    }

    /// <summary>True for <c>javascript</c>, false for <c>csharp</c>; anything else is a 400 <c>unsupported_language</c>.</summary>
    private static bool IsJavaScript(string? language)
    {
        if (string.Equals(language, "javascript", StringComparison.Ordinal))
        {
            return true;
        }

        return string.Equals(language, "csharp", StringComparison.Ordinal)
            ? false
            : throw new ApiException(ApiErrors.BadRequest($"'language' must be 'csharp' or 'javascript' (got '{language}').") with { Code = "unsupported_language" });
    }

    /// <summary>
    /// Runs one check under the gate of the checks and <c>WorkflowDesigner:CodeCheckTimeoutMilliseconds</c> (20 s by default; waiting for a slot
    /// counts): its result, or <c>{ timedOut: true }</c> when it does not end in time.
    /// </summary>
    private static async Task<IResult> CheckAsync(HttpContext context, IConfiguration configuration, Func<CancellationToken, Task<CodeCheckResult>> check)
    {
        var timeout = TimeSpan.FromMilliseconds(Math.Max(1, configuration.GetValue("WorkflowDesigner:CodeCheckTimeoutMilliseconds", 20000)));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        limit.CancelAfter(timeout);
        try
        {
            await CheckGate.WaitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Results.Json(new { timedOut = true });
        }

        try
        {
            return Results.Json(await check(limit.Token));
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Results.Json(new { timedOut = true });
        }
        finally
        {
            CheckGate.Release();
        }
    }
}
