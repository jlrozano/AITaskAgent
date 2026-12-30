# @jlrozano/aitaskagent-llm-config

Reusable React 19 editor for the LLM configuration of an AITaskAgent application (providers, profiles, defaults for all profiles, global and per-profile fallbacks, prompt templates). It consumes `llm-config-protocol/2` over plain HTTP and knows nothing about any particular host: the only thing it needs is an `LlmConfigClient`. MIT license, published to npm as `@jlrozano/aitaskagent-llm-config` (see [Install](#install)), sibling of `Web/chat` with the same packaging and styling approach.

- Protocol contract: [`schema/llm-config-protocol.md`](https://github.com/jlrozano/AITaskAgent/blob/master/Web/llm-config/schema/llm-config-protocol.md) (it rules over this README and over the code; shipped in the package as `@jlrozano/aitaskagent-llm-config/protocol`). Reference server: `AITaskAgent.Extensions.Llm.AspNetCore` (`MapLlmConfigEndpoints`).
- Entry point: `@jlrozano/aitaskagent-llm-config` (`dist/index.js`, built from `src/index.ts` in the repository). Styles: `@jlrozano/aitaskagent-llm-config/llm-config.css`.
- Runtime dependencies: `react`/`react-dom` 19 (peer). Nothing else.

## What it does

The screen adapts to the provider. The server publishes, for every registered `ILlmService`, a JSON Schema (`ServiceType.schema`, from `Describe()`); the editor shows **only** the fields that schema publishes, in their section, and nothing is hard-coded per service type:

| Schema says | The editor shows |
|---|---|
| `x-path: BaseUrl / ApiKey / ApiVersion` | connection fields (a service without `ApiKey`, like `claude-code`, simply has no key field) |
| `x-path: Inference.<Key>` / `Inference.Options.<Key>` | typed inference fields / the service's own options (number, integer, boolean, enum, list, JSON) |
| `required` | required marker and a local error when empty (a connection field with a `default` is not required; an `Inference` one still is) |
| `minimum` / `maximum` / `type: integer` | local range validation |
| `x-secret: true` | a masked field: a saved value shows as «Value saved» + «Change» (labels `secretSaved`, `secretChange`); `${VAR}` references are shown in clear text |
| `x-scope` (`provider`, `profile`; `role` is read as `profile`) | where the field appears (provider form, profile form, «Defaults (all profiles)») |
| `additionalProperties: false` | no free-form options editor |
| `listsModels` / `allowsCustomModel` | «Refresh models» / «Query models» (labels `refreshModels`, `queryModels`); the model is a dropdown fed by `listModels`, with free text only if `allowsCustomModel` |

Precedence of inference, lowest first: provider `Inference` < `ProfileDefaults.Inference` (the «Defaults (all profiles)» entry, label `defaultsEntry`) < profile `Inference`. Keys the editor does not know are kept as they are when reading and saving. Secrets are never shown: the server returns `********` and the editor sends it back untouched to mean «keep what is stored».

## Profiles (protocol /2) and the former roles

A **profile** is an entry of `Profiles`: provider, model, inference and fallbacks. It has no `SystemPrompt` and no `Skills` — instructions belong to an agent (`agents/<name>.md`) that uses a profile — so the profile form does not offer them. If an environment brings them inside a profile, the kit keeps them untouched in the JSON it sends back (never drops them silently), shows a note on the profile, and the framework ignores them with a warning.

`llm-config-protocol/2` renamed the keys of `/1`: `Roles` → `Profiles`, `DefaultRole` → `DefaultProfile`, `RoleDefaults` → `ProfileDefaults`, and `x-scope: "role"` → `"profile"`. Migration is the server's job: a `/2` server returns the environment migrated even if the stored file says `Roles`, accepts the former keys in `PUT` and `validate`, migrates them before validating and saving (the migration notes come first in `warnings`) and always saves the new keys (`LlmEnvironmentMigrator.Migrate` in .NET). The kit is tolerant on its side:

- It reads `Roles`, `DefaultRole` and `RoleDefaults` (any case) as aliases when an environment still has them (an old server, a file, a custom client), and always writes `Profiles`, `DefaultProfile` and `ProfileDefaults`. When both are present the new key wins and the former one is dropped, as the server migrator does. `isLegacyEnvironment(env)` tells whether an environment uses a former key; `LEGACY_KEYS` lists them.
- It reads `x-scope: "role"` in a service schema as `"profile"`.
- `sections={["roles", ...]}` is accepted as `"profiles"` (`normalizeSections`).
- It checks `GET /` before editing: a server that announces `llm-config-protocol/1` is refused with a load error (saving `Profiles` to it would lose the configuration); a newer or unknown protocol loads with a warning (`protocolCompatibility`).

Renamed exports (pre-publication, no deprecated aliases): `RolesEditor` → `ProfilesEditor`, `RoleForm` → `ProfileForm`, `RoleDefaultsForm` → `ProfileDefaultsForm`, `RoleModel` → `ProfileModel` (plus `ProfileDefaultsModel`), protocol type `Role` → `Profile` (plus `ProfileDefaults`), `EnvModel.roles/defaultRole/roleDefaults` → `profiles/defaultProfile/profileDefaults`, `SectionId` `"roles"` → `"profiles"`, `SchemaScope` `"role"` → `"profile"`, issue codes `default-role-*` → `default-profile-*` and issue fields `roleDefaults.*`/`defaultRole` → `profileDefaults.*`/`defaultProfile`. Labels: the `*Role*` keys became `*Profile*` (`tabProfiles`, `profiles`, `addProfile`, `profileAria`, `defaultProfile`...), and `systemPrompt`, `systemPromptHint`, `useTemplate`, `chooseTemplate` were removed.

## Install

```bash
npm install @jlrozano/aitaskagent-llm-config@next react react-dom
```

`0.1.0-preview.1` is a prerelease, published under the npm `next` dist-tag, so it has to be asked for by tag (`@next`) or by
version (`@0.1.0-preview.1`); a plain `npm install @jlrozano/aitaskagent-llm-config` only resolves once a stable version is on `latest`.

To try an unreleased build instead, pack it from a clone of the [repository](https://github.com/jlrozano/AITaskAgent):

```bash
cd Web/llm-config
npm install
npm run pack:local          # builds and writes jlrozano-aitaskagent-llm-config-0.1.0.tgz into ../../../NpmLocal
```

In the host application:

```bash
npm install ../path/to/NpmLocal/jlrozano-aitaskagent-llm-config-0.1.0.tgz
```

```tsx
import { createHttpClient, LlmConfigEditor } from "@jlrozano/aitaskagent-llm-config";
import "@jlrozano/aitaskagent-llm-config/llm-config.css";

const client = createHttpClient({
  baseUrl: "/api/llm-config",            // no trailing slash
  headers: { /* the host's authentication, if any */ },
});

export function LlmSettings() {
  return <LlmConfigEditor client={client} onSaved={(r) => console.log(r.warnings)} />;
}
```

`LlmConfigEditor` props: `client`, `labels?` (partial `Labels`; `labelsEs` for Spanish, see [Language](#language)), `sections?` (`["providers","profiles","templates"]`, in order; `"roles"` is read as `"profiles"`; templates only appear if `GET /` reports `features.templates` and the client has `templates`), `onSaved?`, `className?`.

## Pieces

| Piece | Purpose |
|---|---|
| `LlmConfigClient`, `createHttpClient({ baseUrl, headers?, fetch? })` | `getInfo`, `getServiceTypes`, `getEnvironment` (+ `etag`), `saveEnvironment(env, etag?)`, `validate`, `listModels(name, provider)`, optional `templates` (`list/get/save/remove`). Errors are `LlmConfigError` (`status`, `errors`, `code`). Replace it with anything (mock, IPC...). |
| `LlmConfigEditor` | Everything: load (refusing a `/1` server), tabs, save bar (save, discard, validate on the server), 409 handling. |
| `ProvidersEditor`, `ProfilesEditor` (`ProfileForm`, `ProfileDefaultsForm`), `TemplatesEditor`, `SaveBar`, `ModelPicker`, `SchemaFields`, `SecretField` | The parts, for hosts that lay the screen out themselves. They need `LlmConfigProvider` (labels, `serviceTypes`, client) and, for model queries, `ProviderListingsProvider`. |
| `useLlmConfig(client, { labels })` | The state behind `LlmConfigEditor`: draft, local issues, dirty, save/discard/validate. |
| `fromWire`, `toWire`, `isLegacyEnvironment`, `validateEnvironment`, `schemaProps`, `protocolCompatibility` | Pure model code (no React). `validateEnvironment(model, { serviceTypes, labels })` writes its messages from the `issue*` labels (English by default); `useLlmConfig` passes the editor's `labels`, so a host that translates the editor also gets the issues translated. Codes and fields do not depend on the language. |
| `defaultLabels`, `labelsEs`, `Labels` | Interface texts, English by default (`defaultLabels`); `labelsEs` is the Spanish set, with the same keys (see [Language](#language)). Pass `labels={{ save: "Store" }}` to change any of them. Texts with blanks use `{0}`, `{1}`. |

Local validation blocks saving only for errors (missing required, numbers out of range, unknown provider in a profile, duplicate names, DefaultProfile that does not exist). A profile model outside the provider's declared list is an error if the service does not allow custom models, and a warning if it does. The server validates again.

### Concurrency (ETag) and CORS

Saving sends `If-Match` with the ETag received on load. The kit reads it from the `ETag` response header of `GET /environment` and `PUT /environment` and, if the header is missing, from the `etag` key of the body (`GET`: next to the environment's own keys, which the client removes before the editor sees them; `PUT`: `{ environment, warnings, etag }`). The header wins when both are present. It never fetches an ETag with an extra `GET` after saving, because that one could belong to someone else's later save and would hide a conflict. If neither source gives an ETag, the editor shows a warning and saves without `If-Match`.

When the editor is served from another origin than the API, the server must expose the header (`Access-Control-Expose-Headers: ETag`) and allow `If-Match` in `Access-Control-Allow-Headers`, or else rely on the `etag` key of the body.

### Values the kit does not understand

A key whose type does not fit its field (`"${LLM_TEMP}"` in `Temperature`, `"4096"` in `MaxTokens`, a string in `Stop`) is kept as it came and written back unchanged. A number or boolean field shows it as a hint (typing a value there replaces it); a text field shows it as its value. A list field (`Stop`) does not show it, and adding an item replaces it.

### Required inference

Like the framework binder, a required `Inference` property that a provider does not have is demanded of the provider when its `x-scope` lacks `profile`; when it includes `profile`, each profile and fallback (the profile's own, or the global ones for profiles without any) that uses the provider must supply it, or `ProfileDefaults`. A `default` in the schema does not exempt an `Inference` property (it does exempt `BaseUrl`/`ApiKey`/`ApiVersion`). A provider that no profile uses is still checked for what it has to declare itself; the profile-scoped properties go unchecked, as nobody has to supply them.

## Language

The texts are English by default. The kit also exports the Spanish set, `labelsEs` (typed `Labels`, so it has every key of
`defaultLabels`). To show the editor in Spanish, pass it as `labels`; `useLlmConfig` hands the same set to
`validateEnvironment`, so the local issues come in Spanish too (call `validateEnvironment(model, { serviceTypes, labels: labelsEs })`
yourself if you use it without the editor):

```tsx
import { LlmConfigEditor, labelsEs } from "@jlrozano/aitaskagent-llm-config";

<LlmConfigEditor client={client} labels={lang === "es" ? labelsEs : undefined} />;
// Your own texts go on top of either set: labels={{ ...labelsEs, save: "Guardar cambios" }}.
```

## Theming

`llm-config.css` uses classes prefixed `alc-` and **only** the `--atc-*` variables of `@jlrozano/aitaskagent-chat/chat.css`, with the same names and the same default values except `--atc-bg-assistant` (faint grey here, transparent in the chat) (`--atc-font`, `--atc-fg`, `--atc-border`, `--atc-error`, `--atc-added`, `--atc-changed`, `--atc-link`, `--atc-bg-assistant`, `--atc-font-mono`), so a host that themes the chat themes this too. Dark theme follows `prefers-color-scheme` and `data-theme="dark"` / `"light"` on the document, as the chat does. Variables the chat does not have are `--atc-cfg-*` with a default: `--atc-cfg-field-bg`, `--atc-cfg-field-fg`, `--atc-cfg-on-accent`.

## Mock and demo

From `Web/llm-config` in a clone of the repository (the mock, the demo and the tests are not in the package):

```bash
npm run mock    # node mock-server/server.ts: llm-config-protocol/2 on http://127.0.0.1:7183/api/llm-config (LLM_CONFIG_MOCK_PORT)
npm run demo    # vite dev server that serves the mock itself and mounts the editor (index.html, demo/main.tsx)
```

The mock registers four service types with different schemas: `openai` (BaseUrl and ApiKey required, typed inference, one option), `claude-code` (no ApiKey, no BaseUrl, closed list of models, no free options), `azure-openai` (ApiVersion required) and `ollama` (BaseUrl with a default, own options). It keeps the environment and templates in memory, masks secrets, answers `ETag`/`If-Match` and validates with the schemas' `required`. Its starting environment is written with the `/1` keys (`Roles`, with a `SystemPrompt` in one entry) and the `ollama` schema still says `x-scope: "role"`, so the demo and the tests exercise the migration: `GET` returns it migrated, `PUT`/`validate` migrate what they receive and put the notes first in `warnings`. `startMock({ protocol })` announces another protocol version.

## Development and tests

```bash
npm install
npm run typecheck
npm test            # vitest: providerSchema (x-scope alias), review fixes (round trip of ${VAR} in typed fields, binder rule, ETag in the body, a11y), mapping round trip and former keys, validation, secrets, provider/profile forms, editor against the mock over HTTP (migration, protocol check)
npm run build       # typecheck + vite build (dist/index.js) + .d.ts + dist/llm-config.css
```

## Limits

- It edits the configuration section only; it does not know how the host applies it (restart, reload).
- Templates are plain text; there is no editor beyond a monospaced textarea.
- The `Models` list of a provider is edited as name and prices per million tokens; per-model `Inference` and other keys are kept untouched.
- A fallback's own `Inference` is kept but not editable (only provider and model are).
- A profile's `SystemPrompt`/`Skills` (from a former role) are kept but not editable; move them to an agent.
