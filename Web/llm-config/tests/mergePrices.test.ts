import { describe, expect, it } from "vitest";
import { addProvider, mergeProviderModels, updateProvider } from "../src/model/environmentOps.ts";
import type { EnvModel } from "../src/model/types.ts";

const base = { providers: [], profiles: [], defaultProfile: "default", fallbackProviders: [], profileDefaults: {}, extra: {} } as unknown as EnvModel;

describe("mergeProviderModels with prices", () => {
  it("fills the prices a declared model lacks and keeps the ones the user wrote", () => {
    const { model, uid } = addProvider(base, "azure-openai");
    const withRows = updateProvider(model, uid, { models: [
      { name: "gpt-5-mini", extra: {} },
      { name: "gpt-5.1", inputPrice: 9, extra: {} },
    ] });
    const r = mergeProviderModels(withRows, uid, ["gpt-5-mini", "gpt-5.1"], [
      { name: "gpt-5-mini", inputPricePerMillion: 0.25, outputPricePerMillion: 2, cachedInputPricePerMillion: 0.025 },
      { name: "gpt-5.1", inputPricePerMillion: 1.25, outputPricePerMillion: 10 },
    ]);
    const rows = r.model.providers[0].models;
    expect(rows[0]).toMatchObject({ name: "gpt-5-mini", inputPrice: 0.25, outputPrice: 2, cachedInputPrice: 0.025 });
    expect(rows[1]).toMatchObject({ name: "gpt-5.1", inputPrice: 9, outputPrice: 10 });
    expect(r.added).toBe(0);
  });
});
