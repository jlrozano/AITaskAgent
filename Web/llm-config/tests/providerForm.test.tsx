// @vitest-environment jsdom
import { useState } from "react";
import { afterEach, describe, expect, it } from "vitest";
import { cleanup, fireEvent, render, screen, within } from "@testing-library/react";
import { mockServiceTypes } from "../mock-server/mock.ts";
import { labelsEs, LlmConfigProvider, ProvidersEditor, ProfilesEditor, validateEnvironment } from "../src/index.ts";
import { fromWire } from "../src/model/environmentMapping.ts";
import type { EnvModel } from "../src/model/types.ts";
import type { Environment } from "../src/protocol.ts";

afterEach(cleanup);

function Harness({ env, tab = "providers" }: { env: unknown; tab?: "providers" | "profiles" }) {
  const [model, setModel] = useState<EnvModel>(() => fromWire(env as Environment));
  const issues = validateEnvironment(model, { serviceTypes: mockServiceTypes, labels: labelsEs });
  const props = { model, update: (change: (m: EnvModel) => EnvModel) => setModel(change), issues };
  return <LlmConfigProvider labels={labelsEs} serviceTypes={mockServiceTypes}>{tab === "providers" ? <ProvidersEditor {...props} /> : <ProfilesEditor {...props} />}</LlmConfigProvider>;
}

const labelled = (text: RegExp) => screen.queryByLabelText(text);
const serviceType = () => screen.getByLabelText("ServiceType") as HTMLSelectElement;
const choose = (value: string) => fireEvent.change(serviceType(), { target: { value } });

const ENV = {
  Providers: { Main: { ServiceType: "openai", BaseUrl: "https://api.example/v1", ApiKey: "********", Inference: { Temperature: 0.2 } } },
  Profiles: { default: { Provider: "Main", Model: "gpt-4o" } },
  DefaultProfile: "default",
};

describe("service type select names each service", () => {
  it("shows the technical name with the title, or the name alone when the service declares no title", () => {
    render(<Harness env={ENV} />);
    const options = Array.from(serviceType().options).map((o) => [o.value, o.textContent]);
    expect(options).toContainEqual(["openai", "openai — OpenAI Chat Completions"]);
    expect(options).toContainEqual(["claude-code", "claude-code — Claude Code (CLI)"]);
    expect(options).toContainEqual(["ollama", "ollama"]);
    // El valor guardado sigue siendo el nombre técnico.
    expect(serviceType().value).toBe("openai");
  });

  it("puts the full description of the chosen service under the select and in its title", () => {
    render(<Harness env={ENV} />);
    expect(screen.getByText(/API de chat completions compatible con OpenAI/)).toBeTruthy();
    expect(serviceType().getAttribute("title")).toMatch(/compatible con OpenAI/);
    expect(serviceType().getAttribute("aria-describedby")).toBeTruthy();
    choose("ollama");
    expect(screen.getByText("API nativa de Ollama (/api/chat).")).toBeTruthy();
    expect(screen.queryByText(/compatible con OpenAI/)).toBeNull();
  });

  it("keeps the generic hint when the chosen service has no description", () => {
    const bare = mockServiceTypes.map((t) => ({ ...t, title: undefined, description: undefined }));
    const model = fromWire(ENV as unknown as Environment);
    render(
      <LlmConfigProvider labels={labelsEs} serviceTypes={bare}>
        <ProvidersEditor model={model} update={() => undefined} issues={[]} />
      </LlmConfigProvider>,
    );
    expect(screen.getByText(/Servicio registrado en el servidor/)).toBeTruthy();
    expect(Array.from(serviceType().options).map((o) => o.textContent)).toContain("openai");
  });
});

describe("provider form follows the schema of the service type", () => {
  it("openai: BaseUrl, saved ApiKey, typed inference and options; nothing from other services", () => {
    render(<Harness env={ENV} />);
    expect(labelled(/^BaseUrl/)).toBeTruthy();
    expect(screen.getByText(/Valor guardado/)).toBeTruthy();
    expect(labelled(/^Temperature/)).toBeTruthy();
    expect(labelled(/^MaxTokens/)).toBeTruthy();
    expect(labelled(/^reasoning_effort/)).toBeTruthy();
    expect(labelled(/^ApiVersion/)).toBeNull();
    expect(labelled(/^permission_mode/)).toBeNull();
    expect(labelled(/^num_ctx/)).toBeNull();
  });

  it("changing the service type changes the fields, and what no longer applies is kept, not shown", () => {
    render(<Harness env={ENV} />);
    choose("azure-openai");
    expect(labelled(/^ApiVersion/)).toBeTruthy();
    expect(labelled(/^BaseUrl/)).toBeTruthy();
    expect(labelled(/^Stop/) ?? screen.queryByText("Stop")).toBeTruthy();
    expect(labelled(/^reasoning_effort/)).toBeNull();

    choose("claude-code");
    expect(labelled(/^BaseUrl/)).toBeNull();
    expect(screen.queryByText(/Valor guardado/)).toBeNull();
    expect(labelled(/^ApiVersion/)).toBeNull();
    expect(labelled(/^permission_mode/)).toBeTruthy();
    expect(labelled(/^max_turns/)).toBeTruthy();
    // lo que ya estaba escrito sigue ahí, avisado
    expect(screen.getByText(/Se conservan sin mostrar.*BaseUrl, ApiKey/)).toBeTruthy();
    // claude-code cierra la puerta a opciones libres
    expect(screen.queryByText("Otras opciones")).toBeNull();
    expect(screen.queryByText("Opciones")).toBeNull();

    choose("ollama");
    expect(labelled(/^num_ctx/)).toBeTruthy();
    expect(labelled(/^keep_alive/)).toBeTruthy();
    expect(labelled(/^permission_mode/)).toBeNull();
    // BaseUrl de ollama tiene valor por defecto: no es obligatoria
    expect(screen.getByLabelText(/^BaseUrl/).getAttribute("aria-required")).toBeNull();
  });

  it("required fields come from the schema: switching to azure demands ApiVersion", () => {
    render(<Harness env={ENV} />);
    choose("azure-openai");
    expect(screen.getByLabelText(/^ApiVersion/).getAttribute("aria-required")).toBe("true");
    expect(screen.getByText("Falta ApiVersion: el servicio «azure-openai» lo exige.")).toBeTruthy();
    fireEvent.change(screen.getByLabelText(/^ApiVersion/), { target: { value: "2024-10-21" } });
    expect(screen.queryByText(/Falta ApiVersion/)).toBeNull();
  });

  it("editing a typed value writes it in the model (number input, enum select)", () => {
    render(<Harness env={ENV} />);
    fireEvent.change(screen.getByLabelText(/^MaxTokens/), { target: { value: "256" } });
    expect((screen.getByLabelText(/^MaxTokens/) as HTMLInputElement).value).toBe("256");
    fireEvent.change(screen.getByLabelText(/^reasoning_effort/), { target: { value: "high" } });
    expect((screen.getByLabelText(/^reasoning_effort/) as HTMLSelectElement).value).toBe("high");
    fireEvent.change(screen.getByLabelText(/^Temperature/), { target: { value: "5" } });
    expect(screen.getByText(/Temperature no puede pasar de 2/)).toBeTruthy();
  });

  it("an unknown service type keeps working with the usual connection fields and warns", () => {
    render(<Harness env={{ Providers: { X: { ServiceType: "made-up", BaseUrl: "http://x" } }, Profiles: {} }} />);
    expect(labelled(/^BaseUrl/)).toBeTruthy();
    expect(labelled(/^ApiKey/) ?? screen.queryByText("ApiKey")).toBeTruthy();
    expect(screen.getByText(/no es un servicio registrado/)).toBeTruthy();
  });

  it("add and rename a provider; a provider used by a profile cannot be deleted", () => {
    render(<Harness env={ENV} />);
    fireEvent.click(screen.getByRole("button", { name: "Borrar proveedor" }));
    expect(screen.getByRole("alertdialog")).toBeTruthy();
    expect(screen.getByText("Perfil default")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Entendido" }));
    fireEvent.click(screen.getByRole("button", { name: "Añadir proveedor" }));
    const list = screen.getByRole("list", { name: "Proveedores" });
    expect(within(list).getAllByRole("button")).toHaveLength(2);
  });
});

describe("profile form", () => {
  it("the profile's inference fields come from the schema of its provider's service", () => {
    render(<Harness tab="profiles" env={{ ...ENV, Providers: { ...ENV.Providers, Code: { ServiceType: "claude-code" } }, Profiles: { default: { Provider: "Main", Model: "gpt-4o" }, coder: { Provider: "Code", Model: "sonnet" } } }} />);
    expect(labelled(/^reasoning_effort/)).toBeTruthy();
    expect(labelled(/^permission_mode/)).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "coder" }));
    expect(labelled(/^permission_mode/)).toBeTruthy();
    expect(labelled(/^reasoning_effort/)).toBeNull();
    // el perfil no muestra datos de conexión
    expect(labelled(/^BaseUrl/)).toBeNull();
  });

  it("the model is a select with free text only if the service allows a custom model", () => {
    const env = { Providers: { Main: { ServiceType: "openai", BaseUrl: "u", ApiKey: "k", Models: [{ Name: "gpt-4o" }] }, Code: { ServiceType: "claude-code", Models: [{ Name: "sonnet" }] } }, Profiles: { a: { Provider: "Main", Model: "gpt-4o" }, b: { Provider: "Code", Model: "sonnet" } } };
    render(<Harness tab="profiles" env={env} />);
    const model = () => screen.getByLabelText(/^Modelo/) as HTMLSelectElement;
    expect(model().tagName).toBe("SELECT");
    expect(within(model()).getByRole("option", { name: "Otro…" })).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "b" }));
    expect(model().tagName).toBe("SELECT");
    expect(within(model()).queryByRole("option", { name: "Otro…" })).toBeNull();
    expect(Array.from(model().options).map((o) => o.value)).toEqual(["", "sonnet"]);
  });

  it("choosing 'Otro…' switches to free text when allowed", () => {
    const env = { Providers: { Main: { ServiceType: "openai", BaseUrl: "u", ApiKey: "k", Models: [{ Name: "gpt-4o" }] } }, Profiles: { a: { Provider: "Main", Model: "gpt-4o" } } };
    render(<Harness tab="profiles" env={env} />);
    fireEvent.change(screen.getByLabelText(/^Modelo/), { target: { value: "__alc_custom__" } });
    const input = screen.getByLabelText(/^Modelo/) as HTMLInputElement;
    expect(input.tagName).toBe("INPUT");
    fireEvent.change(input, { target: { value: "my-finetune" } });
    expect((screen.getByLabelText(/^Modelo/) as HTMLInputElement).value).toBe("my-finetune");
  });

  it("'Por defecto (todos los perfiles)' offers the union of the profile-scoped fields of the configured services", () => {
    render(<Harness tab="profiles" env={{ ...ENV, Providers: { ...ENV.Providers, Code: { ServiceType: "claude-code" } } }} />);
    fireEvent.click(screen.getByRole("button", { name: /Por defecto \(todos los perfiles\)/ }));
    expect(screen.getByRole("form", { name: "Valores por defecto de los perfiles" })).toBeTruthy();
    expect(labelled(/^reasoning_effort/)).toBeTruthy();
    expect(labelled(/^permission_mode/)).toBeTruthy();
    expect(labelled(/^num_ctx/)).toBeNull();
  });
});
