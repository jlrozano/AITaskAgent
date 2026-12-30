# Releasing

A release publishes the 16 NuGet packages of the framework to nuget.org and the two front-end kits to npmjs.com. It is driven by
a git tag: `.github/workflows/release.yml` runs on every tag `v*`, builds, runs every .NET test project and the tests of both kits,
packs and publishes.

## What is published

| Package | Project |
|---|---|
| `AITaskAgent.Abstractions` | `AITaskAgent.Abstractions` |
| `AITaskAgent.Core` | `AITaskAgent.Core` |
| `AITaskAgent.Yaml` | `AITaskAgent.Yaml` |
| `AITaskAgent.NugetLoader` | `AITaskAgent.NugetLoader` |
| `AITaskAgent.Extensions.CSharp` | `AITaskAgent.Extensions.CSharp` |
| `AITaskAgent.Extensions.Script` | `AITaskAgent.Extensions.Script` (carries `AITaskAgent.Extensions.Script.Worker`) |
| `AITaskAgent.Extensions.Llm` | `AITaskAgent.Extensions.Llm` |
| `AITaskAgent.Extensions.Llm.AspNetCore` | `AITaskAgent.Extensions.Llm.AspNetCore` |
| `AITaskAgent.Extensions.Llm.ClaudeCode` | `ClaudeCodeLlmService` |
| `AITaskAgent.Extensions.Llm.OpenAI` | `OpenAILLmService` |
| `AITaskAgent.Extensions.Llm.Gemini` | `GeminiLlmService` |
| `AITaskAgent.Extensions.Llm.Ollama` | `OllamaLlmService` |
| `AITaskAgent.Extensions.Llm.CopilotCli` | `CopilotCliLlmService` |
| `AITaskAgent.Extensions.Llm.FileTools` | `FileTools` |
| `AITaskAgent.Extensions.Llm.Mcp` | `McpIntegration` |
| `AITaskAgent.Extensions.Agents` | `AITaskAgent.Extensions.Agents` |
| `@jlrozano/aitaskagent-chat` (npm) | `Web/chat` |
| `@jlrozano/aitaskagent-llm-config` (npm) | `Web/llm-config` |

Only the package id differs from the project: namespaces and assembly names are unchanged. A project is packed only if it says
`<IsPackable>true</IsPackable>` (`Directory.Build.props` defaults to `false`), so tests, samples and tools never reach nuget.org.
The fake CLIs (`ClaudeCodeLlmService.FakeClaude`, `CopilotCliLlmService.FakeCopilot`) are test support: only
`scripts/pack-local.sh` packs them (`-p:PackTestSupport=true`). Each package's README is the project's `PACKAGE.md`.

## Versioning

All packages share one version, taken from the tag: `v0.2.0` publishes `0.2.0`, `v0.2.0-preview.1` publishes a prerelease
(on npm under the `next` dist-tag). The files in the repository keep `0.1.0` (`Directory.Build.props`, both `package.json`); the
workflow overrides it with `-p:Version=` and `npm pkg set version=`, so there is nothing to bump before tagging. Semantic
versioning applies: while the major version is 0, a minor version may break the API.

`scripts/pack-local.sh` uses `0.1.0-dev.<yyyyMMddHHmm>` for consumers that commit the packages they build against; those
versions never go to nuget.org.

## One-time setup

1. **nuget.org**: create an account (or an organization) and, under *Trusted Publishing*, a policy with repository owner
   `jlrozano`, repository `AITaskAgent`, workflow file `release.yml`, no environment, the scope that pushes new packages and
   versions, and the glob `AITaskAgent.*`. No API key is stored: the workflow gets a temporary one on each run.
2. **Reserve the prefix** `AITaskAgent.` on nuget.org (ID prefix reservation, requested through nuget.org support), so that nobody
   else can publish packages under it. Not required to publish, but do it before the first release.
3. **npm**: the kits are published under the scope of the user `jlrozano` (`@jlrozano/...`), so no organization is needed (the
   name `aitaskagent` is taken on npm). Create a granular access token with *Read and write* on the `@jlrozano` scope and *Bypass
   two-factor authentication*. npm announces that direct publishing with such tokens ends in January 2027: once the two packages
   exist, move the workflow to trusted publishing.
4. **Repository secrets** (GitHub, Settings > Secrets and variables > Actions): `NUGET_USER` (the nuget.org profile name, not
   the email address) and `NPM_TOKEN`. Consider a protected `release` environment with required reviewers if more people can
   push tags.
5. `Web/chat/package.json` and `Web/llm-config/package.json` carry no `"private": true` (removed for `0.1.0-preview.1`). If it is
   ever put back, the workflow fails before publishing anything.

## Releasing a version

1. Make sure `master` has everything, builds, and the suites pass: `dotnet test AITaskAgent.slnx` (the 19 test projects of the
   solution, which is what the workflow runs, in Release) and `npm test` in both kits.
2. Optionally check the packages locally: `dotnet pack AITaskAgent.slnx -c Release -o <folder>` (use `dotnet pack`: the script
   package relies on the `_IsPacking` property it sets, see `AITaskAgent.Extensions.Script.csproj`).
3. Tag and push the tag. The first release is a preview: `git tag v0.1.0-preview.1` and `git push origin v0.1.0-preview.1`. While
   only preview versions exist, consumers install with `dotnet add package <id> --prerelease` and `npm install <kit>@next`, as the
   package READMEs say; drop both when a stable version is published.
4. Follow the run in the Actions tab. The packages are also uploaded as a workflow artifact. A re-run is safe for NuGet
   (`--skip-duplicate`); npm refuses a version that already exists, so a failure after the NuGet push needs a new version or a
   manual `npm publish` of the kit that was left out.

### What the workflow tests

`dotnet test AITaskAgent.slnx -c Release` runs every test project of the solution; none is left out, because none needs anything a
clean `windows-latest` runner lacks:

- the CLI providers run against their fakes (`ClaudeCodeLlmService.FakeClaude`, `CopilotCliLlmService.FakeCopilot`), built with
  the solution; the tests that call the real Claude Code are skipped unless `AITASK_CLAUDE_CODE_LIVE=1` is set
  (`ClaudeCodeLlmService.Tests/LiveTests.cs`);
- the HTTP providers and the hosts are tested in process (fake handlers, `TestServer`), with no network service and no Docker;
- `Samples/OddAgent.Tests/OddRealDotnetTests.cs` drives the real `dotnet` SDK with an offline restore and does nothing when the
  packages it needs are not in the NuGet cache.
- `AITaskAgent.Docs.Tests` checks the public documentation: it compiles the C# examples against the libraries, parses the JSON and
  YAML blocks and resolves the relative links, so a release cannot ship an example that no longer matches the code (see its
  `README.md`).

A test host that makes no progress for 15 minutes is killed (`--blame-hang-timeout`), so a hang fails the job with the name of the
test. The front-end tests of the designer (`Samples/WorkflowDesignerWeb/ClientApp`, vitest) are not part of the release: that SPA is a
sample and is not published.

nuget.org validates and indexes new packages, which takes a few minutes before they can be installed. A published version cannot be
deleted from nuget.org, only unlisted; npm allows `npm unpublish` only within 72 hours.

## Known points before 0.1.0-preview.1

- `AITaskAgent.Extensions.Llm.Mcp` depends on the stable `ModelContextProtocol.Core` `2.5.0` (the client, without the hosting
  extensions of `ModelContextProtocol`), which requires `Microsoft.Extensions.Logging.Abstractions` `11.0.1` (and through it
  `DependencyInjection.Abstractions` `11.0.1`; both target `net10.0`) and `Microsoft.Extensions.AI.Abstractions` `11.1.0`. The
  rest of the framework stays on `10.0.0`, so a consumer of the MCP package gets those two abstractions at `11.0.1`.
