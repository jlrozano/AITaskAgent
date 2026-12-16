# @aitaskagent/llm-config

Reusable React 19 editor for the LLM configuration of an AITaskAgent application (providers, roles, defaults for all roles, global and per-role fallbacks, prompt templates). It consumes `llm-config-protocol/1` over plain HTTP and knows nothing about any particular host: the only thing it needs is an `LlmConfigClient`. Private package (`private: true`, MIT license), sibling of `Web/chat` with the same packaging and styling approach.

- Protocol contract: [`schema/llm-config-protocol.md`](schema/llm-config-protocol.md) (it rules over this README and over the code). Reference server: `AITaskAgent.Extensions.Llm.AspNetCore` (`MapLlmConfigEndpoints`).
- Entry point: `src/index.ts`. Styles: `@aitaskagent/llm-config/llm-config.css`.
- Runtime dependencies: `react`/`react-dom` 19 (peer). Nothing else.

## What it does

The screen adapts to the provider. The server publishes, for every registered `ILlmService`, a JSON Schema (`ServiceType.schema`, from `Describe()`); the editor shows **only** the fields that schema publishes, in their section, and nothing is hard-coded per service type:

| Schema says | The editor shows |
|---|---|
| `x-path: BaseUrl / ApiKey / ApiVersion` | connection fields (a service without `ApiKey`, like `claude-code`, simply has no key field) |
| `x-path: Inference.<Key>` / `Inference.Options.<Key>` | typed inference fields / the service's own options (number, integer, boolean, enum, list, JSON) |
| `required` (and no `default`) | required marker and a local error when empty |
| `minimum` / `maximum` / `type: integer` | local range validation |
| `x-secret: true` | a masked field: a saved value shows as «Valor guardado» + «Cambiar»; `${VAR}` references are shown in clear text |
| `x-scope` (`provider`, `role`) | where the field appears (provider form, role form, «Por defecto (todos los roles)») |
| `additionalProperties: false` | no free-form options editor |
| `listsModels` / `allowsCustomModel` | «Actualizar modelos» / «Consultar modelos»; the model is a dropdown fed by `listModels`, with free text only if `allowsCustomModel` |

Precedence of inference, lowest first: provider `Inference` < `RoleDefaults.Inference` (the «Por defecto (todos los roles)» entry) < role `Inference`. Keys the editor does not know are kept as they are when reading and saving. Secrets are never shown: the server returns `********` and the editor sends it back untouched to mean «keep what is stored».

## Install (tarball)

```bash
cd Web/llm-config
npm install
npm run pack:local          # builds and writes aitaskagent-llm-config-0.1.0.tgz into ../../../NpmLocal
```

In the host application:

```bash
npm install ../path/to/NpmLocal/aitaskagent-llm-config-0.1.0.tgz
```

```tsx
import { createHttpClient, LlmConfigEditor } from "@aitaskagent/llm-config";
import "@aitaskagent/llm-config/llm-config.css";

const client = createHttpClient({
  baseUrl: "/api/llm-config",            // no trailing slash
  headers: { /* the host's authentication, if any */ },
});

export function LlmSettings() {
  return <LlmConfigEditor client={client} onSaved={(r) => console.log(r.warnings)} />;
}
```

`LlmConfigEditor` props: `client`, `labels?` (partial `Labels`), `sections?` (`["providers","roles","templates"]`, in order; templates only appear if `GET /` reports `features.templates` and the client has `templates`), `onSaved?`, `className?`.

## Pieces

| Piece | Purpose |
|---|---|
| `LlmConfigClient`, `createHttpClient({ baseUrl, headers?, fetch? })` | `getInfo`, `getServiceTypes`, `getEnvironment` (+ `etag`), `saveEnvironment(env, etag?)`, `validate`, `listModels(name, provider)`, optional `templates` (`list/get/save/remove`). Errors are `LlmConfigError` (`status`, `errors`, `code`). Replace it with anything (mock, IPC...). |
| `LlmConfigEditor` | Everything: load, tabs, save bar (save, discard, validate on the server), 409 handling. |
| `ProvidersEditor`, `RolesEditor`, `TemplatesEditor`, `SaveBar`, `ModelPicker`, `SchemaFields`, `SecretField` | The parts, for hosts that lay the screen out themselves. They need `LlmConfigProvider` (labels, `serviceTypes`, client) and, for model queries, `ProviderListingsProvider`. |
| `useLlmConfig(client, { labels })` | The state behind `LlmConfigEditor`: draft, local issues, dirty, save/discard/validate. |
| `fromWire`, `toWire`, `validateEnvironment`, `schemaProps` | Pure model code (no React). |
| `defaultLabels`, `Labels` | Interface texts, Spanish by default; pass `labels={{ save: "Save" }}` to change any of them. Texts with blanks use `{0}`, `{1}`. |

Local validation blocks saving only for errors (missing required, numbers out of range, unknown provider in a role, duplicate names, DefaultRole that does not exist). A role model outside the provider's declared list is an error if the service does not allow custom models, and a warning if it does. The server validates again.

### Concurrency (ETag) and CORS

Saving sends `If-Match` with the ETag received on load. The kit reads it from the `ETag` response header of `GET /environment` and `PUT /environment` and, if the header is missing, from the `etag` key of the body (`GET`: next to the environment's own keys, which the client removes before the editor sees them; `PUT`: `{ environment, warnings, etag }`). The header wins when both are present. It never fetches an ETag with an extra `GET` after saving, because that one could belong to someone else's later save and would hide a conflict. If neither source gives an ETag, the editor shows a warning and saves without `If-Match`.

When the editor is served from another origin than the API, the server must expose the header (`Access-Control-Expose-Headers: ETag`) and allow `If-Match` in `Access-Control-Allow-Headers`, or else rely on the `etag` key of the body.

### Values the kit does not understand

A key whose type does not fit its field (`"${LLM_TEMP}"` in `Temperature`, `"4096"` in `MaxTokens`, a string in `Stop`) is kept as it came and written back unchanged. The form shows it as a hint on the field; typing a value there replaces it.

### Required inference

Like the framework binder, a required `Inference` property that a provider does not have is demanded of the provider when its `x-scope` lacks `role`; when it includes `role`, each role and fallback (the role's own, or the global ones for roles without any) that uses the provider must supply it, or `RoleDefaults`. A `default` in the schema does not exempt an `Inference` property (it does exempt `BaseUrl`/`ApiKey`/`ApiVersion`). A provider that no role uses is not checked.

## Theming

`llm-config.css` uses classes prefixed `alc-` and **only** the `--atc-*` variables of `@aitaskagent/chat/chat.css`, with the same names and the same default values (`--atc-font`, `--atc-fg`, `--atc-border`, `--atc-error`, `--atc-added`, `--atc-changed`, `--atc-link`, `--atc-bg-assistant`, `--atc-bg-code`, `--atc-font-mono`), so a host that themes the chat themes this too. Dark theme follows `prefers-color-scheme` and `data-theme="dark"` / `"light"` on the document, as the chat does. Variables the chat does not have are `--atc-cfg-*` with a default: `--atc-cfg-field-bg`, `--atc-cfg-field-fg`, `--atc-cfg-on-accent`.

## Mock and demo

```bash
npm run mock    # node mock-server/server.ts: llm-config-protocol/1 on http://127.0.0.1:7183/api/llm-config (LLM_CONFIG_MOCK_PORT)
npm run demo    # vite dev server that serves the mock itself and mounts the editor (index.html, demo/main.tsx)
```

The mock registers four service types with different schemas: `openai` (BaseUrl and ApiKey required, typed inference, one option), `claude-code` (no ApiKey, no BaseUrl, closed list of models, no free options), `azure-openai` (ApiVersion required) and `ollama` (BaseUrl with a default, own options). It keeps the environment and templates in memory, masks secrets, answers `ETag`/`If-Match` and validates with the schemas' `required`.

## Development and tests

```bash
npm install
npm run typecheck
npm test            # vitest: providerSchema, review fixes (round trip of ${VAR} in typed fields, binder rule, ETag in the body, a11y), mapping round trip, validation, secrets, provider/role forms, editor against the mock over HTTP
npm run build       # typecheck + vite build (dist/index.js) + .d.ts + dist/llm-config.css
```

## Limits

- It edits the configuration section only; it does not know how the host applies it (restart, reload).
- Templates are plain text; there is no editor beyond a monospaced textarea.
- The `Models` list of a provider is edited as name and prices per million tokens; per-model `Inference` and other keys are kept untouched.
- A role's/fallback's own `Inference` inside a fallback is kept but not editable (only provider and model are).
