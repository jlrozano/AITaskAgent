// @vitest-environment jsdom
import { useState } from "react";
import { afterEach, describe, expect, it } from "vitest";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { labelsEs, LlmConfigProvider, ProvidersEditor, ProfilesEditor, validateEnvironment } from "../src/index.ts";
import { fromWire } from "../src/model/environmentMapping.ts";
import { reasoningProps, schemaProps } from "../src/model/providerSchema.ts";
import type { EnvModel } from "../src/model/types.ts";
import type { Environment, JsonSchema, ServiceType } from "../src/protocol.ts";

afterEach(cleanup);

const scope = { "x-scope": ["provider", "profile", "step"] };
const types: ServiceType[] = [
  {
    name: "svc",
    listsModels: false,
    allowsCustomModel: true,
    schema: {
      type: "object",
      properties: {
        BaseUrl: { type: "string", "x-path": "BaseUrl", "x-scope": ["provider"] },
        Temperature: { type: "number", "x-path": "Inference.Temperature", ...scope },
        effort: { type: "string", enum: ["low", "medium", "high"], "x-reasoning": ["low", "medium", "high"], description: "Effort.", "x-path": "Inference.Options.effort", ...scope },
        other: { type: "string", "x-path": "Inference.Options.other", ...scope },
      },
    },
  },
];

const ENV = {
  Providers: { P: { ServiceType: "svc", BaseUrl: "http://p", Inference: { Options: { effort: "medium" } } } },
  Profiles: { r: { Provider: "P", Model: "m" } },
  DefaultProfile: "r",
};

let last: EnvModel | null = null;
function Harness({ env, tab }: { env: unknown; tab: "providers" | "profiles" }) {
  const [model, setModel] = useState<EnvModel>(() => fromWire(env as Environment));
  last = model;
  const issues = validateEnvironment(model, { serviceTypes: types, labels: labelsEs });
  const props = { model, update: (change: (m: EnvModel) => EnvModel) => setModel(change), issues };
  return <LlmConfigProvider labels={labelsEs} serviceTypes={types}>{tab === "providers" ? <ProvidersEditor {...props} /> : <ProfilesEditor {...props} />}</LlmConfigProvider>;
}

const reasoningSelect = () => screen.getByLabelText(/^Razonamiento/) as HTMLSelectElement;

describe("reasoning option in the forms", () => {
  it("profile: shown first as Razonamiento with what it inherits from the provider, and not repeated among the options", () => {
    render(<Harness env={ENV} tab="profiles" />);
    expect(reasoningSelect().options[0]!.textContent).toBe("(heredado: medium)");
    expect(Array.from(reasoningSelect().options).map((o) => o.value)).toEqual(["", "low", "medium", "high"]);
    expect(screen.queryByLabelText(/^effort/)).toBeNull();
    expect(screen.getByLabelText(/^other/)).toBeTruthy();
  });

  it("profile: ProfileDefaults wins over the provider in what is inherited", () => {
    render(<Harness env={{ ...ENV, ProfileDefaults: { Inference: { Options: { effort: "high" } } } }} tab="profiles" />);
    expect(reasoningSelect().options[0]!.textContent).toBe("(heredado: high)");
  });

  it("profile: choosing a level writes the profile's option, and the empty choice removes it", () => {
    render(<Harness env={ENV} tab="profiles" />);
    fireEvent.change(reasoningSelect(), { target: { value: "low" } });
    expect(reasoningSelect().value).toBe("low");
    expect(last!.profiles[0]!.inference.options).toContainEqual({ key: "effort", value: "low" });
    fireEvent.change(reasoningSelect(), { target: { value: "" } });
    expect(last!.profiles[0]!.inference.options.some((o) => o.key === "effort")).toBe(false);
  });

  it("defaults of every profile: the option is offered there too", () => {
    render(<Harness env={ENV} tab="profiles" />);
    fireEvent.click(screen.getByText("Por defecto (todos los perfiles)"));
    expect(reasoningSelect().options[0]!.textContent).toBe("(sin valor)");
    fireEvent.change(reasoningSelect(), { target: { value: "high" } });
    expect(last!.profileDefaults.inference.options).toContainEqual({ key: "effort", value: "high" });
  });

  it("provider: shown first with its own value", () => {
    render(<Harness env={ENV} tab="providers" />);
    expect(reasoningSelect().value).toBe("medium");
    expect(screen.queryByLabelText(/^effort/)).toBeNull();
  });
});

describe("reasoning info from the schema", () => {
  const props = (p: JsonSchema) => schemaProps({ properties: { k: { "x-path": "Inference.Options.k", ...p } } });

  it("levels of x-reasoning, typed as the property; enum makes them closed", () => {
    expect(props({ "x-reasoning": ["low", "high"], type: "string" })[0]!.reasoning).toEqual({ levels: ["low", "high"], closed: false });
    expect(props({ "x-reasoning": ["low"], enum: ["low"], type: "string" })[0]!.reasoning).toEqual({ levels: ["low"], closed: true });
    expect(props({ "x-reasoning": ["false", "true", "low"] })[0]!.reasoning).toEqual({ levels: [false, true, "low"], closed: false });
  });

  it("a marked boolean offers false and true; an unmarked property is not reasoning", () => {
    expect(props({ "x-reasoning": true, type: "boolean" })[0]!.reasoning).toEqual({ levels: [false, true], closed: true });
    expect(reasoningProps(props({ type: "string" }))).toEqual([]);
  });
});
