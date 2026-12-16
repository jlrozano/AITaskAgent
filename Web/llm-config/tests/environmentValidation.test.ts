import { describe, expect, it } from "vitest";
import { mockServiceTypes } from "../mock-server/mock.ts";
import { fromWire } from "../src/model/environmentMapping.ts";
import { hasErrors, issueFor, validateEnvironment } from "../src/model/environmentValidation.ts";
import type { Environment, ServiceType } from "../src/protocol.ts";

const check = (env: unknown) => {
  const model = fromWire(env as Environment);
  return { model, issues: validateEnvironment(model, { serviceTypes: mockServiceTypes }) };
};
const codes = (issues: { code: string }[]) => issues.map((i) => i.code);

describe("validateEnvironment", () => {
  it("what is required comes from each provider's own schema", () => {
    const { issues, model } = check({
      Providers: { A: { ServiceType: "openai" }, B: { ServiceType: "claude-code" }, C: { ServiceType: "azure-openai", BaseUrl: "http://x", ApiKey: "k" }, D: { ServiceType: "ollama" } },
      Roles: {},
    });
    const of = (name: string) => issues.filter((i) => i.uid === model.providers.find((p) => p.name === name)!.uid && i.code === "required-missing").map((i) => i.field);
    expect(of("A")).toEqual(["prop.BaseUrl", "prop.ApiKey"]);
    expect(of("B")).toEqual([]); // claude-code needs neither BaseUrl nor ApiKey
    expect(of("C")).toEqual(["prop.ApiVersion"]);
    expect(of("D")).toEqual([]); // BaseUrl has a default value
  });

  it("a secret already saved (mask) or a ${VAR} reference satisfies required", () => {
    const { issues } = check({ Providers: { A: { ServiceType: "openai", BaseUrl: "http://x", ApiKey: "********" }, B: { ServiceType: "openai", BaseUrl: "http://x", ApiKey: "${KEY}" } }, Roles: {} });
    expect(codes(issues)).not.toContain("required-missing");
  });

  it("checks numbers against the schema: integer, minimum and maximum", () => {
    const { issues, model } = check({
      Providers: { A: { ServiceType: "openai", BaseUrl: "u", ApiKey: "k", Inference: { Temperature: 3, MaxTokens: 1.5 } } },
      Roles: { r: { Provider: "A", Model: "m", Inference: { MaxTokens: 0 } } },
    });
    const p = model.providers[0]!;
    expect(issueFor(issues, p.uid, "prop.Temperature")).toMatch(/no puede pasar de 2/);
    expect(issueFor(issues, p.uid, "prop.MaxTokens")).toMatch(/entero/);
    expect(issueFor(issues, model.roles[0]!.uid, "prop.MaxTokens")).toMatch(/al menos 1/);
    expect(hasErrors(issues)).toBe(true);
  });

  it("an unknown service type is only a warning and nothing is required for it", () => {
    const { issues } = check({ Providers: { Weird: { ServiceType: "made-up" } }, Roles: {} });
    expect(issues.map((i) => [i.code, i.severity])).toEqual([["service-type-unknown", "warning"]]);
  });

  it("names: empty and duplicate (without case), for providers and roles", () => {
    const model = fromWire({ Providers: { a: { ServiceType: "ollama" }, A: { ServiceType: "ollama" } }, Roles: { r: { Provider: "a", Model: "m" }, R: { Provider: "a", Model: "m" } } } as unknown as Environment);
    model.providers.push({ ...model.providers[0]!, uid: "x", name: " " });
    const issues = validateEnvironment(model, { serviceTypes: mockServiceTypes });
    expect(codes(issues).filter((c) => c === "name-duplicate")).toHaveLength(2);
    expect(codes(issues)).toContain("name-empty");
  });

  it("cross checks role -> provider -> model; a model outside the declared list is only a warning", () => {
    const { issues } = check({
      Providers: { P: { ServiceType: "ollama", Models: [{ Name: "known" }] } },
      Roles: { noProv: { Provider: "", Model: "m" }, badProv: { Provider: "Z", Model: "m" }, noModel: { Provider: "P", Model: "" }, outside: { Provider: "P", Model: "other" }, ok: { Provider: "P", Model: "known", Fallbacks: [{ Provider: "Z", Model: "x" }] } },
    });
    expect(issues.map((i) => `${i.code}:${i.severity}`)).toEqual(["provider-missing:error", "provider-unknown:error", "model-missing:error", "model-unknown:warning", "provider-unknown:error", "default-role-unset:warning"]);
  });

  it("a model outside the declared list is an error when the service does not allow custom models", () => {
    const { issues } = check({ Providers: { Code: { ServiceType: "claude-code", Models: [{ Name: "sonnet" }] } }, Roles: { r: { Provider: "Code", Model: "gpt-4" } }, DefaultRole: "r" });
    expect(issues.map((i) => `${i.code}:${i.severity}`)).toEqual(["model-unknown:error"]);
  });

  it("a required property that the provider leaves to the roles must come from the role or from RoleDefaults", () => {
    const types: ServiceType[] = [
      {
        name: "svc",
        listsModels: false,
        allowsCustomModel: true,
        schema: { type: "object" as const, required: ["Deployment"], properties: { Deployment: { type: "string", "x-path": "Inference.Options.Deployment", "x-scope": ["role"] } } },
      },
    ];
    const run = (env: unknown) => validateEnvironment(fromWire(env as Environment), { serviceTypes: types }).filter((i) => i.code === "required-missing");
    const roles = { r: { Provider: "P", Model: "m" } };
    expect(run({ Providers: { P: { ServiceType: "svc" } }, Roles: roles })).toHaveLength(1);
    expect(run({ Providers: { P: { ServiceType: "svc" } }, Roles: { r: { ...roles.r, Inference: { Options: { Deployment: "d1" } } } } })).toHaveLength(0);
    expect(run({ Providers: { P: { ServiceType: "svc" } }, Roles: roles, RoleDefaults: { Inference: { Options: { Deployment: "d0" } } } })).toHaveLength(0);
  });

  it("DefaultRole: error if it points nowhere, warning if there are no roles or it is unset", () => {
    expect(check({ Providers: {}, Roles: { a: { Provider: "", Model: "" } }, DefaultRole: "zzz" }).issues.find((i) => i.code === "default-role-unknown")?.severity).toBe("error");
    expect(check({ Providers: {}, Roles: {}, DefaultRole: "default" }).issues.find((i) => i.code === "default-role-unknown")?.severity).toBe("warning");
    expect(check({ Providers: {}, Roles: { a: { Provider: "", Model: "" } } }).issues.find((i) => i.code === "default-role-unset")?.severity).toBe("warning");
  });

  it("duplicated or unnamed options and invalid prices", () => {
    const { issues } = check({ Providers: { P: { ServiceType: "ollama", Inference: { Options: { a: 1, A: 2, "": 3 } }, Models: [{ Name: "m", InputPricePerMillion: -1 }, { Name: "m" }, { Name: "" }] } }, Roles: {} });
    expect(codes(issues)).toEqual(expect.arrayContaining(["option-key-invalid", "number-invalid", "model-name-duplicate", "model-name-empty"]));
  });

  it("RoleDefaults are checked against the union of the roles' schemas", () => {
    const { issues } = check({ Providers: { A: { ServiceType: "openai", BaseUrl: "u", ApiKey: "k" } }, Roles: {}, RoleDefaults: { Inference: { Temperature: 9 } } });
    expect(issueFor(issues, null, "roleDefaults.prop.Temperature")).toMatch(/2/);
  });

  it("a valid configuration has no issues", () => {
    const { issues } = check({
      Providers: { P: { ServiceType: "openai", BaseUrl: "u", ApiKey: "********", Models: [{ Name: "m" }] } },
      Roles: { default: { Provider: "P", Model: "m" } },
      DefaultRole: "default",
    });
    expect(issues).toEqual([]);
  });
});
