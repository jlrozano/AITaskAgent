// @vitest-environment jsdom
// Hallazgos de la revisión independiente: ida y vuelta de valores de otro tipo, regla del binder para Inference obligatoria,
// ETag en el cuerpo y accesibilidad de los editores.
import { useState } from "react";
import { afterAll, afterEach, beforeAll, describe, expect, it } from "vitest";
import { cleanup, render, renderHook, screen, waitFor } from "@testing-library/react";
import { startMock, type LlmConfigMock } from "../mock-server/server.ts";
import { createHttpClient, defaultLabels, labelsEs, LlmConfigProvider, useLlmConfig, validateEnvironment, type Environment, type LlmConfigClient, type ServiceType } from "../src/index.ts";
import { KeyValueEditor, ModelListEditor, SecretField } from "../src/components/forms.tsx";
import { fromWire, toWire } from "../src/model/environmentMapping.ts";
import { schemaProps, writeInferencePath } from "../src/model/providerSchema.ts";
import type { ModelRow, OptionRow } from "../src/model/types.ts";

afterEach(cleanup);

describe("values whose type does not fit survive a round trip (finding 3)", () => {
  const env = {
    Providers: {
      P: { ServiceType: "x", Inference: { Temperature: "${LLM_TEMP}", MaxTokens: "4096", UseStreaming: "true", Stop: "END", RequestTimeoutSeconds: "${T}", Options: "${OPTS}" } },
      Q: { ServiceType: "x", Inference: "${WHOLE}", Models: "${MODELS}" },
    },
    Profiles: { r: { Provider: "P", Model: "m", Weight: "\${W}" } },
    DefaultProfile: "r",
    ProfileDefaults: "${RD}",
  } as unknown as Environment;

  it("keeps ${VAR} and text in numeric, boolean, list and object fields", () => {
    expect(toWire(fromWire(env))).toEqual(env);
  });

  it("a typed value written over a kept one replaces it, with no duplicate key", () => {
    const model = fromWire({ Providers: { P: { Inference: { temperature: "${T}" } } }, Profiles: {} } as unknown as Environment);
    const inference = writeInferencePath(model.providers[0]!.inference, "Temperature", 0.5);
    model.providers[0]!.inference = inference;
    expect(toWire(model)).toEqual({ Providers: { P: { Inference: { Temperature: 0.5 } } }, Profiles: {} });
  });
});

describe("required Inference follows the framework binder (finding 4)", () => {
  const service = (inference: Record<string, object>, required: string[]): ServiceType => ({
    name: "svc",
    listsModels: false,
    allowsCustomModel: true,
    schema: {
      type: "object",
      required,
      properties: Object.fromEntries(Object.entries(inference).map(([k, v]) => [k, { "x-path": `Inference.${k}`, type: "integer", ...v }])),
    },
  });
  const profileScoped = service({ MaxTokens: { "x-scope": ["profile"] } }, ["MaxTokens"]);
  const both = service({ MaxTokens: { "x-scope": ["provider", "profile"] } }, ["MaxTokens"]);
  const providerOnly = service({ MaxTokens: { "x-scope": ["provider"] } }, ["MaxTokens"]);
  const withDefault = service({ MaxTokens: { "x-scope": ["provider", "profile"], default: 100 } }, ["MaxTokens"]);
  const run = (type: ServiceType, env: object) => validateEnvironment(fromWire(env as Environment), { serviceTypes: [type], labels: labelsEs });
  const fields = (issues: { field: string; code: string }[]) => issues.filter((i) => i.code === "required-missing").map((i) => i.field);

  it("a profile-scoped property is demanded of each profile, not of the provider", () => {
    const issues = run(profileScoped, { Providers: { P: { ServiceType: "svc" } }, Profiles: { r: { Provider: "P", Model: "m" }, ok: { Provider: "P", Model: "m", Inference: { MaxTokens: 5 } } } });
    expect(fields(issues)).toEqual(["prop.MaxTokens"]);
    expect(issues.filter((i) => i.code === "required-missing")).toHaveLength(1);
  });

  it("a provider that has it exempts its profiles; ProfileDefaults supplies it too", () => {
    expect(fields(run(both, { Providers: { P: { ServiceType: "svc", Inference: { MaxTokens: 1 } } }, Profiles: { r: { Provider: "P", Model: "m" } } }))).toEqual([]);
    expect(fields(run(both, { Providers: { P: { ServiceType: "svc" } }, Profiles: { r: { Provider: "P", Model: "m" } }, ProfileDefaults: { Inference: { MaxTokens: 1 } } }))).toEqual([]);
    expect(fields(run(both, { Providers: { P: { ServiceType: "svc" } }, Profiles: { r: { Provider: "P", Model: "m" } } }))).toEqual(["prop.MaxTokens"]);
  });

  it("an unused provider is not an error: the binder checks it per profile and fallback", () => {
    expect(fields(run(profileScoped, { Providers: { P: { ServiceType: "svc" } }, Profiles: {} }))).toEqual([]);
  });

  it("a property outside the profile scope is demanded of the provider", () => {
    const issues = run(providerOnly, { Providers: { P: { ServiceType: "svc" } }, Profiles: { r: { Provider: "P", Model: "m", Inference: { MaxTokens: 5 } } } });
    expect(fields(issues)).toEqual(["prop.MaxTokens"]);
  });

  it("a default value in the schema does not exempt an Inference property", () => {
    expect(schemaProps(withDefault.schema)[0]!.required).toBe(true);
    expect(fields(run(withDefault, { Providers: { P: { ServiceType: "svc" } }, Profiles: { r: { Provider: "P", Model: "m" } } }))).toEqual(["prop.MaxTokens"]);
  });

  it("fallbacks (of a profile, or global for profiles without their own) must supply it in their own Inference", () => {
    const base = { Providers: { P: { ServiceType: "svc", Inference: { MaxTokens: 1 } }, F: { ServiceType: "svc" } } };
    const own = run(both, { ...base, Profiles: { r: { Provider: "P", Model: "m", Fallbacks: [{ Provider: "F", Model: "m" }, { Provider: "F", Model: "m", Inference: { maxtokens: 3 } }] } } });
    expect(fields(own)).toEqual(["fallbacks.0.prop.MaxTokens"]);
    const global = run(both, { ...base, Profiles: { r: { Provider: "P", Model: "m" } }, FallbackProviders: [{ Provider: "F", Model: "m" }] });
    expect(fields(global)).toEqual(["fallbackProviders.0.prop.MaxTokens"]);
    const unused = run(both, { ...base, Profiles: { r: { Provider: "P", Model: "m", Fallbacks: [{ Provider: "P", Model: "m" }] } }, FallbackProviders: [{ Provider: "F", Model: "m" }] });
    expect(fields(unused)).toEqual([]);
  });
});

describe("ETag in the body (finding 7)", () => {
  let header: LlmConfigMock, body: LlmConfigMock, none: LlmConfigMock;
  beforeAll(async () => {
    [header, body, none] = await Promise.all([startMock({ etag: "header" }), startMock({ etag: "body" }), startMock({ etag: "none" })]);
  });
  afterAll(async () => {
    await Promise.all([header.close(), body.close(), none.close()]);
  });

  it("GET and PUT give the etag from the header or, failing that, from the body; it never reaches the environment", async () => {
    for (const [mock, expected] of [[header, true], [body, true], [none, false]] as const) {
      const client = createHttpClient({ baseUrl: mock.url });
      const got = await client.getEnvironment();
      expect(Boolean(got.etag)).toBe(expected);
      expect("etag" in got.environment).toBe(false);
      const saved = await client.saveEnvironment(got.environment, got.etag);
      expect(Boolean(saved.etag)).toBe(expected);
      if (expected) expect(saved.etag).not.toBe(got.etag);
    }
  });

  it("the header wins over the body", async () => {
    const client = createHttpClient({ baseUrl: body.url, fetch: async (input, init) => {
      const res = await fetch(input, init);
      return new Response(await res.text(), { status: res.status, headers: { "Content-Type": "application/json", ETag: '"from-header"' } });
    } });
    expect((await client.getEnvironment()).etag).toBe('"from-header"');
  });

  it("without any etag the hook warns and never asks for one with an extra GET after saving", async () => {
    const inner = createHttpClient({ baseUrl: none.url });
    let gets = 0;
    const client: LlmConfigClient = { ...inner, getEnvironment: () => (gets++, inner.getEnvironment()) };
    const { result } = renderHook(() => useLlmConfig(client, { labels: defaultLabels }));
    await waitFor(() => expect(result.current.status).toBe("ready"));
    expect(result.current.warnings).toEqual([defaultLabels.noEtag]);
    result.current.update((m) => ({ ...m, defaultProfile: "coder" }));
    await waitFor(() => expect(result.current.dirty).toBe(true));
    await expect(result.current.save()).resolves.toBe(true);
    expect(gets).toBe(1);
    await waitFor(() => expect(result.current.warnings).toContain(defaultLabels.noEtag));
  });

  it("with an etag the hook is silent", async () => {
    const client = createHttpClient({ baseUrl: body.url });
    const { result } = renderHook(() => useLlmConfig(client, { labels: defaultLabels }));
    await waitFor(() => expect(result.current.status).toBe("ready"));
    expect(result.current.warnings).toEqual([]);
  });
});

describe("accessibility of the field editors (finding 8)", () => {
  it("a saved secret is a labelled group, not a label pointing at a span", () => {
    const { container } = render(
      <LlmConfigProvider labels={labelsEs} serviceTypes={[]}>
        <SecretField label="ApiKey" name="ApiKey" value="********" onChange={() => {}} error="Mal" />
      </LlmConfigProvider>,
    );
    expect(container.querySelector("label")).toBeNull();
    const group = screen.getByRole("group", { name: "ApiKey" });
    expect(group.getAttribute("aria-describedby")).toBeTruthy();
    for (const id of group.getAttribute("aria-describedby")!.split(" ")) expect(container.querySelector(`[id="${id}"]`)).toBeTruthy();
  });

  it("an unsaved secret keeps a real label bound to the input", () => {
    render(
      <LlmConfigProvider labels={labelsEs} serviceTypes={[]}>
        <SecretField label="ApiKey" name="ApiKey" value="" onChange={() => {}} />
      </LlmConfigProvider>,
    );
    expect(screen.getByLabelText("ApiKey")).toBeTruthy();
  });

  it("KeyValueEditor and ModelListEditor link the invalid input to its error", () => {
    function Harness() {
      const [rows, setRows] = useState<OptionRow[]>([{ key: "", value: "1" }]);
      const [models, setModels] = useState<ModelRow[]>([{ name: "", inputPrice: -1, extra: {} }]);
      return (
        <LlmConfigProvider labels={labelsEs} serviceTypes={[]}>
          <KeyValueEditor label="Options" rows={rows} onChange={setRows} errorOf={() => "Falta nombre"} />
          <ModelListEditor models={models} onChange={setModels} errorOf={(f) => (f === "0.name" ? "Sin nombre" : f === "0.inputPrice" ? "Precio" : null)} />
        </LlmConfigProvider>
      );
    }
    const { container } = render(<Harness />);
    const described = (el: HTMLElement) => {
      expect(el.getAttribute("aria-invalid")).toBe("true");
      const id = el.getAttribute("aria-describedby");
      expect(id).toBeTruthy();
      expect(container.querySelector(`[id="${id}"]`)?.textContent).toMatch(/\S/);
    };
    const inputs = Array.from(container.querySelectorAll<HTMLInputElement>("input[aria-invalid]"));
    expect(inputs.length).toBeGreaterThanOrEqual(3);
    inputs.forEach((el) => described(el));
  });
});
