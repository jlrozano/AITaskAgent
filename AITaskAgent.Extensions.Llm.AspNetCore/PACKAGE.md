# AITaskAgent.Extensions.Llm.AspNetCore

Server side of the llm-config protocol for ASP.NET Core: HTTP endpoints that read, validate and save the
`AITaskAgent:LlmProviders` section of a host, so a screen can edit providers, profiles and prompt templates. There is no list
of providers in the package: the service types are the `ILlmService` instances registered in DI, each described by its
own `Describe()`.

## Install

```shell
dotnet add package AITaskAgent.Extensions.Llm.AspNetCore
```

It depends on `AITaskAgent.Extensions.Llm`.

## Minimal example

```csharp
using AITaskAgent.LLM.AspNetCore;

// Register the ILlmService providers the screen may configure (for example from AITaskAgent.Extensions.Llm.OpenAI).

builder.Services.AddLlmConfigEndpoints(o =>
{
    o.EnvironmentFile = Path.Combine(builder.Environment.ContentRootPath, "appsettings.json");
    o.TemplatesFolder = Path.Combine(builder.Environment.ContentRootPath, "prompts");   // omit: no template routes
});

var app = builder.Build();
app.MapLlmConfigEndpoints("/api/llm-config")   // the default prefix
   .RequireAuthorization();                    // the endpoints read and write secrets: protect them
```

Routes under the prefix: `GET /service-types`, `GET` and `PUT /environment`, `POST /environment/validate`,
`POST /providers/models` and `/templates/{name}`. The package adds no authentication; secrets are returned masked.

## Documentation

- [Configuration](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/configuration.md)
- [Full README](https://github.com/jlrozano/AITaskAgent/blob/master/AITaskAgent.Extensions.Llm.AspNetCore/README.md)

License: MIT.
