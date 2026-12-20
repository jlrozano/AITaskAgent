# AITaskAgent.Extensions.Llm.AspNetCore

Server side of `llm-config-protocol/2` (contract: `Web/llm-config/schema/llm-config-protocol.md`, client kit: `Web/llm-config`).
It exposes, over HTTP, the `AITaskAgent:LlmProviders` section of a host so a screen can edit it.

There is no list of providers in this package. The service types are the `ILlmService` instances registered in DI (one per `Name`, ignoring
case), and each describes itself with `ILlmService.Describe()`: schema (`required`, `x-path`, `x-scope`, `x-secret`), `CanListModels`,
`AllowsCustomModel`. Register a new provider and it appears.

## Registration

```csharp
using AITaskAgent.ClaudeCode;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

// Every ILlmService registered in DI is a service type the screen offers. The OpenAI-compatible, Ollama and Gemini
// providers have no registration helper: register the class (OpenAILLmService.OpenAILlmService, AzureOpenAILlmService,
// OpenRouterLlmService, ..., AITaskAgent.Ollama.OllamaLlmService, GeminiLlmService.GeminiLlmService, or your own).
builder.Services.AddSingleton<ILlmService, OpenAILLmService.OpenAILlmService>();
builder.Services.AddClaudeCodeLlmService();   // the CLI providers have one: AddClaudeCodeLlmService, AddCopilotCliLlmService

builder.Services.AddLlmConfigEndpoints(o =>
{
    o.EnvironmentFile = Path.Combine(builder.Environment.ContentRootPath, "appsettings.json"); // JsonFileLlmEnvironmentStore
    o.SectionPath = "AITaskAgent:LlmProviders";                                                  // default
    o.TemplatesFolder = Path.Combine(builder.Environment.ContentRootPath, "prompts");            // FolderLlmTemplateStore; omit: no templates
    o.ModelListTimeout = TimeSpan.FromSeconds(15);                                               // default
});

var app = builder.Build();
app.MapLlmConfigEndpoints("/api/llm-config")   // default prefix
   .RequireAuthorization();                    // the endpoints read and write secrets: protect them
```

`MapLlmConfigEndpoints` returns the `RouteGroupBuilder`, so authorization, CORS or rate limiting are the host's to apply. This package adds no authentication.

## Stores

- `ILlmEnvironmentStore` (`ReadAsync` / `WriteAsync` of the section object). Default: `JsonFileLlmEnvironmentStore(path, sectionPath)`: keeps the rest of
  the file, writes atomically (temporary file in the same folder, then move), accepts comments and trailing commas when reading (comments are lost on write).
  Register your own before `AddLlmConfigEndpoints` (or after: the last registration wins) to keep the section somewhere else.
- `ILlmTemplateStore` (optional). Default: `FolderLlmTemplateStore(folder)`, files `name.md`, the layout `FileTemplateProvider` of AITaskAgent.Core reads.
  Without a store `features.templates` is false and the `/templates` routes answer 404.

## Behaviour worth knowing

- **Profiles, not roles (protocol `/2`).** `GET /` answers `{ protocol: "llm-config-protocol/2", features }`. The environment
  travels with the current keys `Profiles`, `DefaultProfile` and `ProfileDefaults`: `GET /environment` returns a stored section
  written with the former keys (`Roles`, `DefaultRole`, `RoleDefaults`) already migrated, and `PUT /environment` and
  `POST /environment/validate` accept the former keys and migrate them (`LlmEnvironmentMigrator.Migrate`) before validating
  or saving. The migration notes (a former key dropped because the current one is also present, a `SystemPrompt` or
  `Skills` left in a profile, where they are ignored) come first in `warnings`. What is saved always has the current keys,
  so the first save through the API migrates the file. With no stored section the environment is
  `{ "Providers": {}, "Profiles": {} }`.
- Secrets are the properties whose schema says `x-secret` (provider level, and the same key under `Inference` of the profiles, fallbacks and `ProfileDefaults`).
  A masked value is restored even when the stored file still says `Roles` and the client sends `Profiles`.
  They are returned as `********`; on save, `********` keeps the stored value at the same place (a mask with nothing stored there, or whose provider/service changed, is a 400). `${VARIABLE}` references are returned as they are.
- `ETag` / `If-Match` guard `PUT /environment` (409 when the file changed since it was read). The ETag also travels in the `etag` key of the `GET /environment` body and of the `PUT` answer (the server drops that key from any body it receives); with CORS the host must still expose the header (`Access-Control-Expose-Headers: ETag`) if the client reads it.
- `POST /providers/models` lists the models of a provider that is not saved yet; a masked `ApiKey` uses the stored key of the provider of the same `name`, only while its `BaseUrl` and service type are unchanged (otherwise `models_no_key`);
  `${VARIABLE}` (word characters, literal if the variable does not exist) in `BaseUrl`, `ApiKey` and `ApiVersion` is expanded only when the value equals the stored one of that provider, or the variable is in `LlmConfigOptions.ExpandableVariables`. Failures carry the `LlmModelListException.Code`.
- `POST /environment/validate` and `PUT /environment` validate with the framework's `ILlmEnvironmentValidator` (registered by `AddLlmConfigEndpoints` if the host has not: the startup's own rules and messages, plus warnings for what the startup ignores), reading the body as configuration with `${VARIABLE}` references left literal: they count as a value present and are not type-checked.
- Template names are `[A-Za-z0-9._-]{1,80}` without `..`; the folder store checks the resolved path again.

## Tests

`dotnet test AITaskAgent.Extensions.Llm.AspNetCore.Tests` (TestServer; fake services with different schemas).
