import { describe, expect, it } from "vitest";
import { fingerprint, fromWire, isLegacyEnvironment, toWire } from "../src/model/environmentMapping.ts";
import type { Environment } from "../src/protocol.ts";

const server = (): Environment =>
  ({
    Providers: {
      Main: {
        ServiceType: "openai",
        BaseUrl: "https://api.example/v1",
        ApiKey: "********",
        Inference: { Temperature: 0.2, Stop: ["END"], Options: { reasoning_effort: "high", flag: true }, FutureKnob: { deep: [1, 2] } },
        Models: [{ Name: "gpt-4o", InputPricePerMillion: 2.5, Inference: { MaxTokens: 100 }, Notes: "x" }],
        CircuitBreaker: { FailureThreshold: 3 },
      },
      Key2: { ServiceType: "ollama", ApiKey: "${OLLAMA_KEY}" },
    },
    Profiles: {
      default: { Provider: "Main", Model: "gpt-4o", SystemPrompt: "planner", Inference: { MaxTokens: 50 }, Fallbacks: [{ Provider: "Key2", Model: "llama", Inference: { Temperature: 0 }, Weight: 2 }], Tags: ["a"] },
    },
    DefaultProfile: "default",
    FallbackProviders: [{ Provider: "Key2", Model: "llama", Extra: 1 }],
    ProfileDefaults: { Inference: { Temperature: 0.3 }, Other: "kept" },
    CustomSection: { Note: "unknown top-level key" },
  }) as unknown as Environment;

describe("environment mapping", () => {
  it("round-trips the server format without losing unknown keys at any level", () => {
    const original = server();
    expect(toWire(fromWire(original))).toEqual(original);
  });

  it("reads keys regardless of case and always writes PascalCase", () => {
    const model = fromWire({ providers: { P: { servicetype: "openai", BASEURL: "http://x", inference: { temperature: 1, options: { a: 1 } } } }, profiles: {}, defaultprofile: "r" } as unknown as Environment);
    expect(model.providers[0]).toMatchObject({ name: "P", serviceType: "openai", baseUrl: "http://x" });
    expect(model.providers[0]!.inference.temperature).toBe(1);
    expect(model.defaultProfile).toBe("r");
    const wire = toWire(model) as unknown as Record<string, Record<string, Record<string, unknown>>>;
    expect(Object.keys(wire.Providers!.P!)).toEqual(["ServiceType", "BaseUrl", "Inference"]);
    expect(wire.Providers!.P!.Inference).toEqual({ Temperature: 1, Options: { a: 1 } });
  });

  it("omits empty values: no empty strings, empty lists or empty objects", () => {
    const model = fromWire(server());
    model.providers[0]!.apiVersion = "";
    model.providers[0]!.inference.stop = [""];
    model.profiles[0]!.fallbacks = [];
    model.fallbackProviders = [];
    model.profileDefaults.inference = { stop: [], options: [], extra: {} };
    const wire = toWire(model) as unknown as Record<string, Record<string, Record<string, unknown>>>;
    expect(wire.Providers!.Main).not.toHaveProperty("ApiVersion");
    expect(wire.Providers!.Main!.Inference).not.toHaveProperty("Stop");
    expect(wire.Profiles!.default).not.toHaveProperty("Fallbacks");
    expect(wire).not.toHaveProperty("FallbackProviders");
    expect(wire.ProfileDefaults).toEqual({ Other: "kept" });
  });

  it("option rows keep a string that looks like a number as a string", () => {
    const model = fromWire({ Providers: { P: { Inference: { Options: { name: "123", n: 5 } } } }, Profiles: {} } as unknown as Environment);
    const options = (toWire(model) as unknown as { Providers: { P: { Inference: { Options: unknown } } } }).Providers.P.Inference.Options;
    expect(options).toEqual({ name: "123", n: 5 });
  });

  it("the fingerprint changes with content and ignores the generated uids", () => {
    const a = fromWire(server());
    const b = fromWire(server());
    expect(a.providers[0]!.uid).not.toBe(b.providers[0]!.uid);
    expect(fingerprint(a)).toBe(fingerprint(b));
    b.providers[0]!.baseUrl = "http://other";
    expect(fingerprint(a)).not.toBe(fingerprint(b));
  });

  it("tolerates a server with nothing configured", () => {
    const model = fromWire(undefined);
    expect(model).toMatchObject({ providers: [], profiles: [], defaultProfile: "", fallbackProviders: [] });
    expect(toWire(model)).toEqual({ Providers: {}, Profiles: {} });
  });
});

describe("profiles: SystemPrompt and Skills are not edited but never dropped", () => {
  it("a profile has no systemPrompt in the model; SystemPrompt and Skills stay in extra and go back as they came", () => {
    const model = fromWire(server());
    expect(model.profiles[0]).not.toHaveProperty("systemPrompt");
    expect(model.profiles[0]!.extra).toMatchObject({ SystemPrompt: "planner" });
    model.profiles[0]!.model = "gpt-4o-mini";
    const wire = toWire(model) as unknown as { Profiles: { default: Record<string, unknown> } };
    expect(wire.Profiles.default).toMatchObject({ Model: "gpt-4o-mini", SystemPrompt: "planner" });
  });
});

describe("keys of llm-config-protocol/1 (Roles, DefaultRole, RoleDefaults)", () => {
  const legacy = (): Environment =>
    ({
      Providers: { Main: { ServiceType: "openai" } },
      Roles: { writer: { Provider: "Main", Model: "gpt-4o", SystemPrompt: "planner", Skills: ["s"], Inference: { MaxTokens: 5 } } },
      DefaultRole: "writer",
      RoleDefaults: { Inference: { Temperature: 0.3 } },
      CustomSection: 1,
    }) as unknown as Environment;

  it("are read as aliases and written back with the keys of /2, in place of the former ones", () => {
    const env = legacy();
    expect(isLegacyEnvironment(env)).toBe(true);
    const model = fromWire(env);
    expect(model.profiles.map((p) => p.name)).toEqual(["writer"]);
    expect(model.profiles[0]).toMatchObject({ provider: "Main", model: "gpt-4o", inference: { maxTokens: 5 } });
    expect(model.defaultProfile).toBe("writer");
    expect(model.profileDefaults.inference.temperature).toBe(0.3);
    const wire = toWire(model);
    expect(isLegacyEnvironment(wire)).toBe(false);
    expect(wire).toEqual({
      CustomSection: 1,
      Providers: { Main: { ServiceType: "openai" } },
      Profiles: { writer: { Provider: "Main", Model: "gpt-4o", SystemPrompt: "planner", Skills: ["s"], Inference: { MaxTokens: 5 } } },
      DefaultProfile: "writer",
      ProfileDefaults: { Inference: { Temperature: 0.3 } },
    });
  });

  it("are read regardless of case", () => {
    const model = fromWire({ Providers: {}, roles: { a: { Provider: "P", Model: "m" } }, defaultrole: "a", roledefaults: { Inference: { TopP: 1 } } } as unknown as Environment);
    expect(model.profiles.map((p) => p.name)).toEqual(["a"]);
    expect(model.defaultProfile).toBe("a");
    expect(model.profileDefaults.inference.topP).toBe(1);
    expect(Object.keys(toWire(model))).toEqual(["Providers", "Profiles", "DefaultProfile", "ProfileDefaults"]);
  });

  it("when both keys are present the new one wins and the former one is dropped, as the server migrator does", () => {
    const model = fromWire({
      Providers: {},
      Profiles: { now: { Provider: "P", Model: "m" } },
      Roles: { before: { Provider: "P", Model: "m" } },
      DefaultProfile: "now",
      DefaultRole: "before",
    } as unknown as Environment);
    expect(model.profiles.map((p) => p.name)).toEqual(["now"]);
    expect(model.defaultProfile).toBe("now");
    expect(toWire(model)).toEqual({ Providers: {}, Profiles: { now: { Provider: "P", Model: "m" } }, DefaultProfile: "now" });
  });
});
