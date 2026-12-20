// @vitest-environment jsdom
// El editor completo contra el mock de llm-config-protocol/2 por HTTP real (node:http en un puerto libre).
import { afterAll, afterEach, beforeAll, describe, expect, it } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { startMock, type LlmConfigMock } from "../mock-server/server.ts";
import { createHttpClient, labelsEs, LlmConfigEditor, LlmConfigError, PROTOCOL, protocolCompatibility, type Environment, type SaveResult } from "../src/index.ts";

afterEach(cleanup);

let mock: LlmConfigMock;
beforeAll(async () => {
  mock = await startMock();
});
afterAll(async () => {
  await mock.close();
});

describe("createHttpClient against the mock", () => {
  it("reads info, service types and the environment with masked secrets and an etag", async () => {
    const client = createHttpClient({ baseUrl: mock.url });
    expect(await client.getInfo()).toEqual({ protocol: "llm-config-protocol/2", features: { templates: true } });
    expect((await client.getServiceTypes()).map((t) => t.name)).toEqual(["azure-openai", "claude-code", "ollama", "openai"]);
    const env = await client.getEnvironment();
    expect(env.etag).toMatch(/^"v\d+"$/);
    expect((env.environment.Providers.Main as { ApiKey: string }).ApiKey).toBe("********");
    expect(JSON.stringify(env.environment)).not.toContain("sk-demo-secret");
  });

  it("maps server errors: 400 with errors, 409 on a stale If-Match, and a code for models", async () => {
    const client = createHttpClient({ baseUrl: mock.url });
    const { environment, etag } = await client.getEnvironment();
    const bad = { ...environment, Profiles: { x: { Provider: "Nope", Model: "m" } } } as Environment;
    await expect(client.saveEnvironment(bad, etag)).rejects.toMatchObject({ status: 400, errors: expect.arrayContaining([expect.stringMatching(/not configured/)]) });
    await expect(client.saveEnvironment(environment, '"stale"')).rejects.toMatchObject({ status: 409 });
    await expect(client.listModels("Code", { ServiceType: "azure-openai" })).rejects.toMatchObject({ status: 400, code: "models_not_supported" });
    await expect(client.listModels("X", { ServiceType: "openai" })).rejects.toBeInstanceOf(LlmConfigError);
    expect((await client.listModels("Code", { ServiceType: "claude-code" })).source).toBe("builtin");
  });

  it("templates: create, read, list and delete", async () => {
    const t = createHttpClient({ baseUrl: mock.url }).templates!;
    await t.save("hello", "hi");
    expect(await t.get("hello")).toEqual({ name: "hello", text: "hi" });
    expect((await t.list()).some((x) => x.name === "hello")).toBe(true);
    await t.remove("hello");
    await expect(t.get("hello")).rejects.toMatchObject({ status: 404 });
  });
});

describe("LlmConfigEditor", () => {
  it("loads, edits, saves and keeps what it does not know; the server keeps the stored secret", async () => {
    const saved: unknown[] = [];
    const client = createHttpClient({ baseUrl: mock.url });
    render(<LlmConfigEditor labels={labelsEs} client={client} onSaved={(r) => saved.push(r)} />);
    await screen.findByRole("tablist");
    expect(screen.getByText("Guardado")).toBeTruthy();
    expect(screen.getByText(/Valor guardado/)).toBeTruthy();

    fireEvent.change(await screen.findByLabelText(/^MaxTokens/), { target: { value: "512" } });
    expect(screen.getByText("Cambios sin guardar")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Guardar" }));
    await waitFor(() => expect(saved).toHaveLength(1));
    await screen.findByText("Guardado");

    const sent = mock.handler.saved.at(-1) as unknown as { CustomSection: unknown; Providers: { Main: { ApiKey: string; CircuitBreaker: unknown; Inference: { MaxTokens: number; Temperature: number } } } };
    expect(sent.CustomSection).toEqual({ Note: "una clave que el kit no conoce y debe conservar" });
    expect(sent.Providers.Main.ApiKey).toBe("sk-demo-secret"); // la máscara se resolvió en el servidor
    expect(sent.Providers.Main.CircuitBreaker).toEqual({ FailureThreshold: 3 });
    expect(sent.Providers.Main.Inference).toEqual({ Temperature: 0.2, MaxTokens: 512 });
    expect(screen.queryByText(/sk-demo-secret/)).toBeNull();
  });

  it("does not send a configuration with local errors", async () => {
    const before = mock.handler.saved.length;
    render(<LlmConfigEditor labels={labelsEs} client={createHttpClient({ baseUrl: mock.url })} />);
    fireEvent.change(await screen.findByLabelText(/^BaseUrl/), { target: { value: "" } });
    fireEvent.click(screen.getByRole("button", { name: "Guardar" }));
    expect(await screen.findByText(/Corrige antes de guardar: Falta BaseUrl/)).toBeTruthy();
    expect(mock.handler.saved.length).toBe(before);
    fireEvent.click(screen.getByRole("button", { name: "Descartar cambios" }));
    expect((screen.getByLabelText(/^BaseUrl/) as HTMLInputElement).value).toBe("https://api.openai.com/v1");
  });

  it("queries the models of a provider with the form data and fills the list", async () => {
    render(<LlmConfigEditor labels={labelsEs} client={createHttpClient({ baseUrl: mock.url })} />);
    fireEvent.click(await screen.findByRole("button", { name: "Actualizar modelos" }));
    expect(await screen.findByText(/modelos en la lista/)).toBeTruthy();
    const list = screen.getByText("Modelos declarados").closest("fieldset")!;
    await waitFor(() => expect(within(list).getAllByRole("textbox").length).toBeGreaterThanOrEqual(3));
    expect(within(list).getByDisplayValue("gpt-4o-mini")).toBeTruthy();
  });

  it("shows the templates tab only when the server offers templates", async () => {
    render(<LlmConfigEditor labels={labelsEs} client={createHttpClient({ baseUrl: mock.url })} />);
    await screen.findByRole("tab", { name: "Plantillas" });
    cleanup();
    const noTemplates = await startMock({ templates: false });
    render(<LlmConfigEditor labels={labelsEs} client={createHttpClient({ baseUrl: noTemplates.url })} />);
    await screen.findByRole("tab", { name: "Perfiles" });
    expect(screen.queryByRole("tab", { name: "Plantillas" })).toBeNull();
    await noTemplates.close();
  });

  it("edits a template; a profile no longer offers templates as SystemPrompt", async () => {
    render(<LlmConfigEditor labels={labelsEs} client={createHttpClient({ baseUrl: mock.url })} />);
    fireEvent.click(await screen.findByRole("tab", { name: "Plantillas" }));
    fireEvent.click(await screen.findByRole("button", { name: "planner" }));
    const box = (await screen.findByLabelText(/^Texto de la plantilla planner/)) as HTMLTextAreaElement;
    await waitFor(() => expect(box.value).toContain("planificador"));
    fireEvent.change(box, { target: { value: "otro texto" } });
    fireEvent.click(screen.getByRole("button", { name: "Guardar plantilla" }));
    await screen.findByText("Plantilla guardada.");
    fireEvent.click(screen.getByRole("tab", { name: "Perfiles" }));
    await screen.findByRole("form", { name: "Perfil default" });
    expect(screen.queryByRole("option", { name: "planner" })).toBeNull();
  });

  it("replaces texts with the labels object", async () => {
    render(<LlmConfigEditor client={createHttpClient({ baseUrl: mock.url })} labels={{ tabProviders: "LLM providers", save: "Store" }} />);
    expect(await screen.findByRole("tab", { name: "LLM providers" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "Store" })).toBeTruthy();
  });

  it("is in English by default", async () => {
    render(<LlmConfigEditor client={createHttpClient({ baseUrl: mock.url })} />);
    expect(await screen.findByRole("tab", { name: "Providers" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "Save" })).toBeTruthy();
  });

  it("shows the load error with a retry", async () => {
    const client = createHttpClient({ baseUrl: mock.url, fetch: async () => new Response(JSON.stringify({ error: "boom" }), { status: 500 }) });
    render(<LlmConfigEditor labels={labelsEs} client={client} />);
    expect(await screen.findByText(/No se pudo cargar la configuración\. boom/)).toBeTruthy();
    expect(screen.getByRole("button", { name: "Reintentar" })).toBeTruthy();
  });
});

describe("profiles and llm-config-protocol/2", () => {
  it("a stored environment with Roles is shown as Profiles and saved with the new keys; SystemPrompt is kept but not edited", async () => {
    const fresh = await startMock();
    try {
      const client = createHttpClient({ baseUrl: fresh.url });
      const got = await client.getEnvironment();
      expect(Object.keys(got.environment)).toEqual(expect.arrayContaining(["Profiles", "DefaultProfile", "ProfileDefaults"]));
      expect(got.environment).not.toHaveProperty("Roles");

      const results: SaveResult[] = [];
      render(<LlmConfigEditor labels={labelsEs} client={client} sections={["roles", "providers"]} onSaved={(r) => results.push(r)} />);
      // "roles" en `sections` es el alias de "profiles": la pestaña existe y va primero.
      expect((await screen.findAllByRole("tab")).map((t) => t.textContent)).toEqual(["Perfiles", "Proveedores"]);
      const form = await screen.findByRole("form", { name: "Perfil default" });
      expect(within(form).queryByLabelText(/SystemPrompt/)).toBeNull();
      expect(within(form).getByText(/Se conserva SystemPrompt tal cual/)).toBeTruthy();

      fireEvent.change(within(form).getByLabelText(/^Nombre/), { target: { value: "main" } });
      fireEvent.click(screen.getByRole("button", { name: "Guardar" }));
      await waitFor(() => expect(results).toHaveLength(1));

      const sent = fresh.handler.received.at(-1) as unknown as Record<string, Record<string, Record<string, unknown>>>;
      expect(Object.keys(sent)).not.toEqual(expect.arrayContaining(["Roles"]));
      expect(sent).not.toHaveProperty("DefaultRole");
      expect(sent).not.toHaveProperty("RoleDefaults");
      expect(sent.Profiles!.main).toMatchObject({ Provider: "Main", Model: "gpt-4o", SystemPrompt: "planner" });
      expect(sent.DefaultProfile).toBe("main");
      expect(sent.ProfileDefaults).toEqual({ Inference: { Temperature: 0.3 } });
      // El servidor pone sus notas de migración al principio de los avisos.
      expect(results[0]!.warnings[0]).toMatch(/Profiles:main:SystemPrompt is kept but ignored/);
    } finally {
      await fresh.close();
    }
  });

  it("a server of llm-config-protocol/1 is refused: editing it would save keys it does not understand", async () => {
    const old = await startMock({ protocol: "llm-config-protocol/1" });
    try {
      render(<LlmConfigEditor labels={labelsEs} client={createHttpClient({ baseUrl: old.url })} />);
      expect(await screen.findByText(/El servidor habla llm-config-protocol\/1 y este editor necesita llm-config-protocol\/2/)).toBeTruthy();
      expect(screen.queryByRole("tablist")).toBeNull();
    } finally {
      await old.close();
    }
  });

  it("a newer or unknown protocol loads with a warning", async () => {
    const newer = await startMock({ protocol: "llm-config-protocol/3" });
    try {
      render(<LlmConfigEditor labels={labelsEs} client={createHttpClient({ baseUrl: newer.url })} />);
      await screen.findByRole("tablist");
      expect(screen.getByText(/anuncia el protocolo «llm-config-protocol\/3»/)).toBeTruthy();
    } finally {
      await newer.close();
    }
  });

  it("protocolCompatibility", () => {
    expect(protocolCompatibility(PROTOCOL)).toBe("same");
    expect(protocolCompatibility("llm-config-protocol/1")).toBe("older");
    expect(protocolCompatibility("llm-config-protocol/3")).toBe("newer");
    expect(protocolCompatibility("something-else")).toBe("unknown");
    expect(protocolCompatibility(undefined)).toBe("unknown");
  });
});
