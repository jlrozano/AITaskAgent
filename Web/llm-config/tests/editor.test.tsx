// @vitest-environment jsdom
// El editor completo contra el mock de llm-config-protocol/1 por HTTP real (node:http en un puerto libre).
import { afterAll, afterEach, beforeAll, describe, expect, it } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { startMock, type LlmConfigMock } from "../mock-server/server.ts";
import { createHttpClient, LlmConfigEditor, LlmConfigError, type Environment } from "../src/index.ts";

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
    expect(await client.getInfo()).toEqual({ protocol: "llm-config-protocol/1", features: { templates: true } });
    expect((await client.getServiceTypes()).map((t) => t.name)).toEqual(["azure-openai", "claude-code", "ollama", "openai"]);
    const env = await client.getEnvironment();
    expect(env.etag).toMatch(/^"v\d+"$/);
    expect((env.environment.Providers.Main as { ApiKey: string }).ApiKey).toBe("********");
    expect(JSON.stringify(env.environment)).not.toContain("sk-demo-secret");
  });

  it("maps server errors: 400 with errors, 409 on a stale If-Match, and a code for models", async () => {
    const client = createHttpClient({ baseUrl: mock.url });
    const { environment, etag } = await client.getEnvironment();
    const bad = { ...environment, Roles: { x: { Provider: "Nope", Model: "m" } } } as Environment;
    await expect(client.saveEnvironment(bad, etag)).rejects.toMatchObject({ status: 400, errors: expect.arrayContaining([expect.stringMatching(/no existe/)]) });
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
    render(<LlmConfigEditor client={client} onSaved={(r) => saved.push(r)} />);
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
    render(<LlmConfigEditor client={createHttpClient({ baseUrl: mock.url })} />);
    fireEvent.change(await screen.findByLabelText(/^BaseUrl/), { target: { value: "" } });
    fireEvent.click(screen.getByRole("button", { name: "Guardar" }));
    expect(await screen.findByText(/Corrige antes de guardar: Falta BaseUrl/)).toBeTruthy();
    expect(mock.handler.saved.length).toBe(before);
    fireEvent.click(screen.getByRole("button", { name: "Descartar cambios" }));
    expect((screen.getByLabelText(/^BaseUrl/) as HTMLInputElement).value).toBe("https://api.openai.com/v1");
  });

  it("queries the models of a provider with the form data and fills the list", async () => {
    render(<LlmConfigEditor client={createHttpClient({ baseUrl: mock.url })} />);
    fireEvent.click(await screen.findByRole("button", { name: "Actualizar modelos" }));
    expect(await screen.findByText(/modelos en la lista/)).toBeTruthy();
    const list = screen.getByText("Modelos declarados").closest("fieldset")!;
    await waitFor(() => expect(within(list).getAllByRole("textbox").length).toBeGreaterThanOrEqual(3));
    expect(within(list).getByDisplayValue("gpt-4o-mini")).toBeTruthy();
  });

  it("shows the templates tab only when the server offers templates", async () => {
    render(<LlmConfigEditor client={createHttpClient({ baseUrl: mock.url })} />);
    await screen.findByRole("tab", { name: "Plantillas" });
    cleanup();
    const noTemplates = await startMock({ templates: false });
    render(<LlmConfigEditor client={createHttpClient({ baseUrl: noTemplates.url })} />);
    await screen.findByRole("tab", { name: "Roles" });
    expect(screen.queryByRole("tab", { name: "Plantillas" })).toBeNull();
    await noTemplates.close();
  });

  it("edits a template and offers it as SystemPrompt of a role", async () => {
    render(<LlmConfigEditor client={createHttpClient({ baseUrl: mock.url })} />);
    fireEvent.click(await screen.findByRole("tab", { name: "Plantillas" }));
    fireEvent.click(await screen.findByRole("button", { name: "planner" }));
    const box = (await screen.findByLabelText(/^Texto de la plantilla planner/)) as HTMLTextAreaElement;
    await waitFor(() => expect(box.value).toContain("planificador"));
    fireEvent.change(box, { target: { value: "otro texto" } });
    fireEvent.click(screen.getByRole("button", { name: "Guardar plantilla" }));
    await screen.findByText("Plantilla guardada.");
    fireEvent.click(screen.getByRole("tab", { name: "Roles" }));
    expect(await screen.findByRole("option", { name: "planner" })).toBeTruthy();
  });

  it("replaces texts with the labels object", async () => {
    render(<LlmConfigEditor client={createHttpClient({ baseUrl: mock.url })} labels={{ tabProviders: "Providers", save: "Save" }} />);
    expect(await screen.findByRole("tab", { name: "Providers" })).toBeTruthy();
    expect(screen.getByRole("button", { name: "Save" })).toBeTruthy();
  });

  it("shows the load error with a retry", async () => {
    const client = createHttpClient({ baseUrl: mock.url, fetch: async () => new Response(JSON.stringify({ error: "boom" }), { status: 500 }) });
    render(<LlmConfigEditor client={client} />);
    expect(await screen.findByText(/No se pudo cargar la configuración\. boom/)).toBeTruthy();
    expect(screen.getByRole("button", { name: "Reintentar" })).toBeTruthy();
  });
});
