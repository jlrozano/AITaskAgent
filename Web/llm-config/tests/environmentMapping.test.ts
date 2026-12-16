import { describe, expect, it } from "vitest";
import { fingerprint, fromWire, toWire } from "../src/model/environmentMapping.ts";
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
    Roles: {
      default: { Provider: "Main", Model: "gpt-4o", SystemPrompt: "planner", Inference: { MaxTokens: 50 }, Fallbacks: [{ Provider: "Key2", Model: "llama", Inference: { Temperature: 0 }, Weight: 2 }], Tags: ["a"] },
    },
    DefaultRole: "default",
    FallbackProviders: [{ Provider: "Key2", Model: "llama", Extra: 1 }],
    RoleDefaults: { Inference: { Temperature: 0.3 }, Other: "kept" },
    CustomSection: { Note: "unknown top-level key" },
  }) as unknown as Environment;

describe("environment mapping", () => {
  it("round-trips the server format without losing unknown keys at any level", () => {
    const original = server();
    expect(toWire(fromWire(original))).toEqual(original);
  });

  it("reads keys regardless of case and always writes PascalCase", () => {
    const model = fromWire({ providers: { P: { servicetype: "openai", BASEURL: "http://x", inference: { temperature: 1, options: { a: 1 } } } }, roles: {}, defaultrole: "r" } as unknown as Environment);
    expect(model.providers[0]).toMatchObject({ name: "P", serviceType: "openai", baseUrl: "http://x" });
    expect(model.providers[0]!.inference.temperature).toBe(1);
    expect(model.defaultRole).toBe("r");
    const wire = toWire(model) as unknown as Record<string, Record<string, Record<string, unknown>>>;
    expect(Object.keys(wire.Providers!.P!)).toEqual(["ServiceType", "BaseUrl", "Inference"]);
    expect(wire.Providers!.P!.Inference).toEqual({ Temperature: 1, Options: { a: 1 } });
  });

  it("omits empty values: no empty strings, empty lists or empty objects", () => {
    const model = fromWire(server());
    model.providers[0]!.apiVersion = "";
    model.providers[0]!.inference.stop = [""];
    model.roles[0]!.systemPrompt = "";
    model.roles[0]!.fallbacks = [];
    model.fallbackProviders = [];
    model.roleDefaults.inference = { stop: [], options: [], extra: {} };
    const wire = toWire(model) as unknown as Record<string, Record<string, Record<string, unknown>>>;
    expect(wire.Providers!.Main).not.toHaveProperty("ApiVersion");
    expect(wire.Providers!.Main!.Inference).not.toHaveProperty("Stop");
    expect(wire.Roles!.default).not.toHaveProperty("SystemPrompt");
    expect(wire.Roles!.default).not.toHaveProperty("Fallbacks");
    expect(wire).not.toHaveProperty("FallbackProviders");
    expect(wire.RoleDefaults).toEqual({ Other: "kept" });
  });

  it("option rows keep a string that looks like a number as a string", () => {
    const model = fromWire({ Providers: { P: { Inference: { Options: { name: "123", n: 5 } } } }, Roles: {} } as unknown as Environment);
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
    expect(model).toMatchObject({ providers: [], roles: [], defaultRole: "", fallbackProviders: [] });
    expect(toWire(model)).toEqual({ Providers: {}, Roles: {} });
  });
});
