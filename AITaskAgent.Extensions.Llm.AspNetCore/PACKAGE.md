# AITaskAgent.Extensions.Llm.AspNetCore

Server side of the llm-config protocol for ASP.NET Core: HTTP endpoints that read, validate and save the
`AITaskAgent:LlmProviders` section of a host, so a screen can edit providers, profiles and prompt templates. There is no list
of providers in the package: the service types are the `ILlmService` instances registered in DI, each described by its
own `Describe()`.

## Install

```shell
dotnet add package AITaskAgent.Extensions.Llm.AspNetCore --prerelease
```

It depends on `AITaskAgent.Extensions.Llm` and on the ASP.NET Core shared framework (`Microsoft.AspNetCore.App`).

## Minimal example

```csharp
using AITaskAgent.LLM.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);

// Register the ILlmService providers the screen may configure (for example from AITaskAgent.Extensions.Llm.OpenAI),
// and the host's authentication and authorization.

builder.Services.AddLlmConfigEndpoints(o =>
{
    o.EnvironmentFile = Path.Combine(builder.Environment.ContentRootPath, "appsettings.json");
    o.TemplatesFolder = Path.Combine(builder.Environment.ContentRootPath, "prompts");   // omit: the template routes answer 404
});

var app = builder.Build();
app.MapLlmConfigEndpoints("/api/llm-config")   // the default prefix
   .RequireAuthorization();                    // the endpoints read and write secrets: protect them
app.Run();
```

Routes under the prefix: `GET /` (protocol and features), `GET /service-types`, `GET` and `PUT /environment`,
`POST /environment/validate`, `POST /providers/models`, `GET /templates` and `GET`, `PUT` and `DELETE /templates/{name}`.
The package adds no authentication; secrets are returned masked.

## Documentation

- [Configuration](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/configuration.md)
- [Full README](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.Extensions.Llm.AspNetCore/README.md)

License: MIT.
