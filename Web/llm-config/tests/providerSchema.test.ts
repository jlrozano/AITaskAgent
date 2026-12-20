import { describe, expect, it } from "vitest";
import { mockServiceTypes } from "../mock-server/mock.ts";
import { emptyInference } from "../src/model/environmentMapping.ts";
import {
  allowsFreeOptions,
  effectiveServiceType,
  findServiceType,
  hiddenPaths,
  inferencePaths,
  isEmptyValue,
  providerPaths,
  readInferencePath,
  readProviderPath,
  schemaProps,
  serviceTypeDescription,
  serviceTypeTitle,
  unionProps,
  writeInferencePath,
  writeProviderPath,
} from "../src/model/providerSchema.ts";
import type { InferenceModel } from "../src/model/types.ts";

const schemaOf = (name: string) => mockServiceTypes.find((t) => t.name === name)!.schema;

describe("schemaProps", () => {
  it("classifies each property by x-path into connection, inference and options", () => {
    const props = schemaProps(schemaOf("openai"), "provider");
    const bySection = (s: string) => props.filter((p) => p.section === s).map((p) => p.key);
    expect(bySection("connection")).toEqual(["BaseUrl", "ApiKey"]);
    expect(bySection("inference")).toEqual(["Temperature", "MaxTokens", "UseStreaming"]);
    expect(bySection("options")).toEqual(["reasoning_effort"]);
  });

  it("reads required, secret, min/max, kind and enum from the schema", () => {
    const props = schemaProps(schemaOf("openai"), "provider");
    const get = (k: string) => props.find((p) => p.key === k)!;
    expect(get("BaseUrl").required).toBe(true);
    expect(get("ApiKey")).toMatchObject({ required: true, secret: true, kind: "string" });
    expect(get("Temperature")).toMatchObject({ kind: "number", min: 0, max: 2, required: false });
    expect(get("MaxTokens").kind).toBe("integer");
    expect(get("UseStreaming")).toMatchObject({ kind: "boolean", defaultValue: true });
    expect(get("reasoning_effort").options).toEqual(["low", "medium", "high"]);
  });

  it("a property with a default value is never required, even if it is in required", () => {
    const base = schemaProps(schemaOf("ollama"), "provider").find((p) => p.key === "BaseUrl")!;
    expect(base.required).toBe(false);
    expect(base.defaultValue).toBe("http://localhost:11434");
  });

  it("filters by scope: connection data does not apply to a profile", () => {
    const profile = schemaProps(schemaOf("openai"), "profile").map((p) => p.key);
    expect(profile).toEqual(["Temperature", "MaxTokens", "UseStreaming", "reasoning_effort"]);
    expect(schemaProps(schemaOf("openai"), "step")).toEqual([]);
  });

  it("accepts x-scope as a plain string and ignores properties without a known x-path", () => {
    const props = schemaProps(
      { type: "object", properties: { A: { "x-path": "Inference.MaxTokens", "x-scope": "profile" }, B: { type: "string" }, C: { "x-path": "Whatever" } } },
      undefined,
    );
    expect(props.map((p) => p.key)).toEqual(["A"]);
    expect(props[0]!.scopes).toEqual(["profile"]);
  });

  it("x-scope 'role' (llm-config-protocol/1) counts as 'profile', alone or in a list", () => {
    const schema = {
      type: "object" as const,
      properties: {
        Both: { "x-path": "Inference.MaxTokens", "x-scope": ["provider", "role"] },
        Alone: { "x-path": "Inference.TopP", "x-scope": "role" },
        Twice: { "x-path": "Inference.Temperature", "x-scope": ["role", "profile"] },
        ProviderOnly: { "x-path": "BaseUrl", "x-scope": ["provider"] },
      },
    };
    const props = schemaProps(schema);
    expect(props.find((p) => p.key === "Both")!.scopes).toEqual(["provider", "profile"]);
    expect(props.find((p) => p.key === "Alone")!.scopes).toEqual(["profile"]);
    expect(props.find((p) => p.key === "Twice")!.scopes).toEqual(["profile"]);
    expect(schemaProps(schema, "profile").map((p) => p.key)).toEqual(["Both", "Alone", "Twice"]);
    expect(schemaProps(schema, "provider").map((p) => p.key)).toEqual(["Both", "ProviderOnly"]);
    // El mock publica ollama aún con "role": sus campos de inferencia salen en el perfil.
    expect(schemaProps(schemaOf("ollama"), "profile").map((p) => p.key)).toEqual(["Temperature", "num_ctx", "keep_alive"]);
  });

  it("claude-code publishes neither BaseUrl nor ApiKey, and closes the door to free options", () => {
    const schema = schemaOf("claude-code");
    expect(schemaProps(schema, "provider").some((p) => p.section === "connection")).toBe(false);
    expect(allowsFreeOptions(schema)).toBe(false);
    expect(allowsFreeOptions(schemaOf("openai"))).toBe(true);
    expect(allowsFreeOptions(undefined)).toBe(true);
  });

  it("unionProps merges by path (first wins) and never marks anything required", () => {
    const union = unionProps([schemaOf("openai"), schemaOf("claude-code"), schemaOf("ollama")], "profile");
    const keys = union.map((p) => p.key);
    expect(keys).toEqual(["Temperature", "MaxTokens", "UseStreaming", "reasoning_effort", "permission_mode", "max_turns", "num_ctx", "keep_alive"]);
    expect(union.every((p) => !p.required)).toBe(true);
  });
});

describe("findServiceType", () => {
  it("resolves by exact name, then by registered name that contains it, ignoring case", () => {
    expect(findServiceType(mockServiceTypes, "OpenAI")?.name).toBe("openai");
    expect(findServiceType(mockServiceTypes, "azure")?.name).toBe("azure-openai");
    expect(findServiceType(mockServiceTypes, "nope")).toBeUndefined();
    // «open» está contenido en dos servicios (openai y azure-openai): ambiguo, no se adivina
    expect(findServiceType(mockServiceTypes, "open")).toBeUndefined();
    expect(findServiceType(mockServiceTypes, "  ")).toBeUndefined();
  });

  it("uses the provider name when ServiceType is empty", () => {
    expect(effectiveServiceType({ serviceType: "", name: "ollama" })).toBe("ollama");
    expect(effectiveServiceType({ serviceType: "openai", name: "Main" })).toBe("openai");
  });
});

describe("reading and writing by x-path", () => {
  it("writes typed values, options and unknown keys without touching the rest", () => {
    let inf: InferenceModel = emptyInference();
    inf = writeInferencePath(inf, "Temperature", 0.4);
    inf = writeInferencePath(inf, "Options.reasoning_effort", "high");
    inf = writeInferencePath(inf, "Stop", ["END"]);
    inf = writeInferencePath(inf, "Custom", { a: 1 });
    expect(readInferencePath(inf, "Temperature")).toBe(0.4);
    expect(readInferencePath(inf, "Options.reasoning_effort")).toBe("high");
    expect(readInferencePath(inf, "Stop")).toEqual(["END"]);
    expect(readInferencePath(inf, "Custom")).toEqual({ a: 1 });
    expect(inferencePaths(inf).sort()).toEqual(["Inference.Custom", "Inference.Options.reasoning_effort", "Inference.Stop", "Inference.Temperature"]);
  });

  it("an empty value removes the entry; option keys match without case", () => {
    let inf = writeInferencePath(emptyInference(), "Options.Num_Ctx", 4096);
    expect(readInferencePath(inf, "Options.num_ctx")).toBe(4096);
    inf = writeInferencePath(inf, "Options.num_ctx", undefined);
    expect(inf.options).toEqual([]);
    inf = writeInferencePath(writeInferencePath(inf, "MaxTokens", 10), "maxtokens", "" as never);
    expect(inf.maxTokens).toBeUndefined();
  });

  it("option values keep their JSON type through the text rows", () => {
    const inf = writeInferencePath(emptyInference(), "Options.flag", true);
    expect(inf.options).toEqual([{ key: "flag", value: "true" }]);
    expect(readInferencePath(inf, "Options.flag")).toBe(true);
    const text = writeInferencePath(emptyInference(), "Options.name", "123");
    expect(readInferencePath(text, "Options.name")).toBe("123");
  });

  it("reads and writes provider connection paths", () => {
    const provider = { baseUrl: "", apiVersion: "", apiKey: "", inference: emptyInference() };
    expect(readProviderPath(provider, "BaseUrl")).toBeUndefined();
    const patch = writeProviderPath(provider, "BaseUrl", "http://x");
    expect(patch).toEqual({ baseUrl: "http://x" });
    expect(readProviderPath({ ...provider, ...patch }, "BaseUrl")).toBe("http://x");
    expect(writeProviderPath(provider, "ApiKey", "k")).toEqual({ apiKey: "k" });
    expect(providerPaths({ ...provider, apiVersion: "1", inference: writeInferencePath(emptyInference(), "Temperature", 1) })).toEqual(["ApiVersion", "Inference.Temperature"]);
  });

  it("hiddenPaths reports what is set but not shown for the service", () => {
    const shown = schemaProps(schemaOf("claude-code"), "provider");
    expect(hiddenPaths(["BaseUrl", "ApiKey", "Inference.MaxTokens"], shown, false)).toEqual(["BaseUrl", "ApiKey"]);
    expect(hiddenPaths(["Inference.Options.anything"], shown, true)).toEqual([]);
    expect(hiddenPaths(["Inference.Options.anything"], shown, false)).toEqual(["Inference.Options.anything"]);
  });

  it("isEmptyValue", () => {
    expect([undefined, null, "", [], Number.NaN].every((v) => isEmptyValue(v as never))).toBe(true);
    expect([0, false, "a", [1]].some((v) => isEmptyValue(v as never))).toBe(false);
  });
});

describe("serviceTypeTitle / serviceTypeDescription", () => {
  it("read the optional fields and, from a server that does not send them, the schema's title and description", () => {
    const openai = findServiceType(mockServiceTypes, "openai");
    expect(serviceTypeTitle(openai)).toBe("OpenAI Chat Completions");
    expect(serviceTypeDescription(openai)).toMatch(/compatible con OpenAI/);
    const old = { name: "x", listsModels: false, allowsCustomModel: true, schema: { type: "object" as const, title: " Old title ", description: "Old text." } };
    expect(serviceTypeTitle(old)).toBe("Old title");
    expect(serviceTypeDescription(old)).toBe("Old text.");
  });

  it("are undefined when nothing is declared (blank counts as nothing)", () => {
    expect(serviceTypeTitle(findServiceType(mockServiceTypes, "ollama"))).toBeUndefined();
    expect(serviceTypeTitle(undefined)).toBeUndefined();
    expect(serviceTypeDescription({ name: "y", title: "  ", description: " ", listsModels: false, allowsCustomModel: true, schema: {} })).toBeUndefined();
  });
});
