// The messages of `validateEnvironment` come from `labels` (`issue*` keys): English by default, Spanish with `labelsEs`,
// and replaceable with `ValidationContext.labels`, like the rest of the editor's texts.
import { describe, expect, it } from "vitest";
import { mockServiceTypes } from "../mock-server/mock.ts";
import { defaultLabels, labelsEs, type Labels } from "../src/labels.ts";
import { fromWire } from "../src/model/environmentMapping.ts";
import { issueFor, validateEnvironment } from "../src/model/environmentValidation.ts";
import type { Environment, ServiceType } from "../src/protocol.ts";

const run = (env: unknown, labels?: Partial<Labels>, serviceTypes: readonly ServiceType[] = mockServiceTypes) => {
  const model = fromWire(env as Environment);
  return { model, issues: validateEnvironment(model, { serviceTypes, ...(labels ? { labels } : {}) }) };
};

/** Un entorno que dispara casi todas las incidencias. */
const messy = {
  Providers: {
    A: { ServiceType: "openai", Inference: { Temperature: 3, MaxTokens: 1.5, Options: { a: 1, A: 2, "": 3 } }, Models: [{ Name: "m", InputPricePerMillion: -1 }, { Name: "m" }, { Name: "" }] },
    Weird: { ServiceType: "made-up" },
    NoType: {},
  },
  Profiles: {
    r: { Provider: "A", Model: "m", Inference: { MaxTokens: 0 } },
    noProv: { Provider: "", Model: "m" },
    badProv: { Provider: "Z", Model: "m", Fallbacks: [{ Provider: "A", Model: "other" }] },
    noModel: { Provider: "A", Model: "" },
  },
  FallbackProviders: [{ Provider: "Z", Model: "x" }],
  DefaultProfile: "zzz",
};

describe("validateEnvironment: mensajes desde labels", () => {
  it("is in English by default", () => {
    const { issues, model } = run(messy);
    const a = model.providers.find((p) => p.name === "A")!.uid;
    const prof = (name: string) => model.profiles.find((p) => p.name === name)!.uid;
    expect(issueFor(issues, a, "prop.Temperature")).toBe("Temperature cannot be greater than 2.");
    expect(issueFor(issues, prof("noProv"), "provider")).toBe(defaultLabels.issueNoProvider.replace("{0}", defaultLabels.issueOwnerProfile.replace("{0}", "noProv")));
    for (const i of issues) expect(i.message, i.code).not.toMatch(/[«»]/);
  });

  it("con labelsEs, en español, con los mismos textos de siempre", () => {
    const { issues, model } = run(messy, labelsEs);
    const a = model.providers.find((p) => p.name === "A")!.uid;
    const prof = (name: string) => model.profiles.find((p) => p.name === name)!.uid;
    expect(issueFor(issues, a, "prop.Temperature")).toBe("Temperature no puede pasar de 2.");
    expect(issueFor(issues, a, "prop.MaxTokens")).toBe("MaxTokens debe ser un entero.");
    expect(issueFor(issues, a, "prop.BaseUrl")).toBe("Falta BaseUrl: el servicio «openai» lo exige.");
    expect(issueFor(issues, a, "models.0.inputPrice")).toBe("El precio debe ser un número no negativo.");
    expect(issueFor(issues, a, "models.1.name")).toBe("El modelo «m» está repetido.");
    expect(issueFor(issues, a, "models.2.name")).toBe("El modelo necesita un nombre.");
    expect(issues.filter((i) => i.uid === a && i.code === "option-key-invalid").map((i) => i.message)).toEqual(["La opción «A» está repetida.", "La opción necesita un nombre."]);
    expect(issueFor(issues, prof("r"), "prop.MaxTokens")).toBe("MaxTokens debe ser al menos 1.");
    expect(issueFor(issues, prof("noProv"), "provider")).toBe("El perfil «noProv» no tiene proveedor.");
    expect(issueFor(issues, prof("badProv"), "provider")).toBe("El perfil «badProv» usa el proveedor «Z», que no existe.");
    expect(issueFor(issues, prof("badProv"), "fallbacks.0.model")).toBe("El fallback 1 de «badProv» usa el modelo «other», que el proveedor «A» no declara en su lista.");
    expect(issueFor(issues, prof("noModel"), "model")).toBe("El perfil «noModel» no tiene modelo.");
    expect(issueFor(issues, null, "fallbackProviders.0.provider")).toBe("El fallback global 1 usa el proveedor «Z», que no existe.");
    expect(issueFor(issues, null, "defaultProfile")).toBe("El DefaultProfile «zzz» no es un perfil definido.");
    const unknown = issues.filter((i) => i.code === "service-type-unknown").map((i) => i.message);
    expect(unknown[0]).toMatch(/^El ServiceType «made-up» no es un servicio registrado \(.+\): el motor no podrá llamarlo\.$/);
    expect(unknown[1]).toMatch(/^Sin ServiceType se usa el nombre del proveedor \(«NoType»\) no es un servicio registrado/);
  });

  it("con `labels`, todos los mensajes salen de las claves issue*: ninguno queda en español", () => {
    const sentinel = Object.fromEntries(Object.keys(defaultLabels).filter((k) => k.startsWith("issue")).map((k) => [k, `[${k}] {0}|{1}|{2}|{3}`])) as Partial<Labels>;
    // Los «owner» se insertan dentro de otros mensajes: se reconocen por su marca dentro del texto.
    const { issues } = run(messy, sentinel);
    expect(issues.length).toBeGreaterThan(15);
    for (const i of issues) expect(i.message, i.code).toMatch(/^\[issue[A-Za-z]+\] /);
    expect(issues.some((i) => i.message.includes("[issueOwnerFallback] 1|badProv"))).toBe(true);
    expect(issues.some((i) => i.message.includes("[issueOwnerGlobalFallback] 1|"))).toBe(true);
  });

  it("un juego en inglés se lee bien y deja los códigos y campos como estaban", () => {
    const en: Partial<Labels> = { issueNoProvider: "{0} has no provider.", issueOwnerProfile: "Profile “{0}”", issueDefaultProfileUnset: "Without DefaultProfile the engine looks for a profile named “default”." };
    const { issues, model } = run({ Providers: {}, Profiles: { p: { Provider: "", Model: "m" } } }, en);
    expect(issues.map((i) => [i.code, i.field, i.message])).toEqual([
      ["provider-missing", "provider", "Profile “p” has no provider."],
      ["default-profile-unset", "defaultProfile", "Without DefaultProfile the engine looks for a profile named “default”."],
    ]);
    expect(issues[0]!.uid).toBe(model.profiles[0]!.uid);
  });

  it("lo que un perfil debe aportar (x-scope profile) usa issueRequiredForUser con el «owner» en mitad de la frase", () => {
    const types: ServiceType[] = [{ name: "svc", listsModels: false, allowsCustomModel: true, schema: { type: "object" as const, required: ["Deployment"], properties: { Deployment: { type: "string", "x-path": "Inference.Options.Deployment", "x-scope": ["profile"] } } } }];
    const env = { Providers: { P: { ServiceType: "svc" } }, Profiles: { r: { Provider: "P", Model: "m" } }, DefaultProfile: "r" };
    expect(run(env, labelsEs, types).issues.map((i) => i.message)).toEqual(["Falta Deployment: el servicio «svc» lo exige y el perfil «r» lo usa sin que el proveedor «P» lo tenga (ni «Por defecto»)."]);
    const en = { issueRequiredForUser: "{0} is missing: service “{1}” requires it and {2} uses it without provider “{3}” having it (nor Defaults).", issueOwnerProfileMid: "profile “{0}”" };
    expect(run(env, en, types).issues.map((i) => i.message)).toEqual(["Deployment is missing: service “svc” requires it and profile “r” uses it without provider “P” having it (nor Defaults)."]);
  });
});
