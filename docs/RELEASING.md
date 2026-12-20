# Releasing

A release publishes the 16 NuGet packages of the framework to nuget.org and the two front-end kits to npmjs.com. It is driven by
a git tag: `.github/workflows/release.yml` runs on every tag `v*`, builds, runs the main test suites, packs and publishes.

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
| `@aitaskagent/chat` (npm) | `Web/chat` |
| `@aitaskagent/llm-config` (npm) | `Web/llm-config` |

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

1. **nuget.org**: create an account (or an organization) and an API key with the *Push* scope limited to the glob `AITaskAgent.*`.
2. **Reserve the prefix** `AITaskAgent.` on nuget.org (ID prefix reservation, requested through nuget.org support), so that nobody
   else can publish packages under it. Not required to publish, but do it before the first release.
3. **npm**: create the organization `aitaskagent` on npmjs.com (scoped public packages are free) and an access token that can
   publish to it (a granular token limited to the `@aitaskagent` scope, with 2FA bypass for automation if the account uses 2FA).
4. **Repository secrets** (GitHub, Settings > Secrets and variables > Actions): `NUGET_API_KEY` and `NPM_TOKEN`. Consider a
   protected `release` environment with required reviewers if more people can push tags.
5. **Remove `"private": true`** from `Web/chat/package.json` and `Web/llm-config/package.json`. It is kept on purpose until the
   first release so that an `npm publish` by mistake is refused; the workflow fails before publishing anything while it is there.

## Releasing a version

1. Make sure `master` has everything, builds, and the suites pass (`Tests/AITaskAgent.Tests.csproj`,
   `AITaskAgent.Extensions.Agents.Tests`, `Samples/KitsDemo.Tests`, `npm test` in both kits).
2. Optionally check the packages locally: `dotnet pack AITaskAgent.slnx -c Release -o <folder>` (use `dotnet pack`: the script
   package relies on the `_IsPacking` property it sets, see `AITaskAgent.Extensions.Script.csproj`).
3. Tag and push the tag: `git tag v0.1.0` and `git push origin v0.1.0`.
4. Follow the run in the Actions tab. The packages are also uploaded as a workflow artifact. A re-run is safe for NuGet
   (`--skip-duplicate`); npm refuses a version that already exists, so a failure after the NuGet push needs a new version or a
   manual `npm publish` of the kit that was left out.

nuget.org validates and indexes new packages, which takes a few minutes before they can be installed. A published version cannot be
deleted from nuget.org, only unlisted; npm allows `npm unpublish` only within 72 hours.

## Known points before 0.1.0

- `AITaskAgent.Extensions.Llm.Mcp` depends on the stable `ModelContextProtocol.Core` `2.5.0` (the client, without the hosting
  extensions of `ModelContextProtocol`), which requires `Microsoft.Extensions.Logging.Abstractions` `11.0.1` (and through it
  `DependencyInjection.Abstractions` `11.0.1`; both target `net10.0`) and `Microsoft.Extensions.AI.Abstractions` `11.1.0`. The
  rest of the framework stays on `10.0.0`, so a consumer of the MCP package gets those two abstractions at `11.0.1`.
