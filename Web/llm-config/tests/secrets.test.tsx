// @vitest-environment jsdom
import { useState } from "react";
import { afterEach, describe, expect, it } from "vitest";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { labelsEs, SecretField, LlmConfigProvider } from "../src/index.ts";
import { classifySecret, normalizeApiKeys, variableNameOf } from "../src/model/apiKey.ts";
import { fromWire, toWire } from "../src/model/environmentMapping.ts";
import { SECRET_MASK, type Environment } from "../src/protocol.ts";

afterEach(cleanup);

describe("secret classification", () => {
  it("tells saved, reference, typed and empty apart", () => {
    expect(classifySecret(SECRET_MASK)).toBe("saved");
    expect(classifySecret("${OPENAI_KEY}")).toBe("reference");
    expect(classifySecret("  ${OPENAI_KEY} ")).toBe("reference");
    expect(classifySecret("sk-123")).toBe("secret");
    expect(classifySecret("  ")).toBe("empty");
    expect(variableNameOf("${OPENAI_KEY}")).toBe("OPENAI_KEY");
  });

  it("trims a typed key but never touches the mask or the saved key", () => {
    const model = fromWire({ Providers: { A: { ApiKey: "  sk-1  " }, B: { ApiKey: SECRET_MASK } }, Profiles: {} } as unknown as Environment);
    const normalized = normalizeApiKeys(model);
    expect(normalized.providers.map((p) => p.apiKey)).toEqual(["sk-1", SECRET_MASK]);
  });

  it("an untouched saved secret goes back to the server as the mask, never as a value", () => {
    const wire = toWire(fromWire({ Providers: { A: { ServiceType: "openai", ApiKey: SECRET_MASK } }, Profiles: {} } as unknown as Environment)) as unknown as { Providers: { A: { ApiKey: string } } };
    expect(wire.Providers.A.ApiKey).toBe(SECRET_MASK);
  });
});

function Harness({ initial, onValue }: { initial: string; onValue?: (v: string) => void }) {
  const [value, setValue] = useState(initial);
  return (
    <LlmConfigProvider labels={labelsEs}>
      <SecretField
        label="ApiKey"
        name="ApiKey"
        value={value}
        onChange={(v) => {
          setValue(v);
          onValue?.(v);
        }}
      />
    </LlmConfigProvider>
  );
}

describe("SecretField", () => {
  it("shows a saved key as masked text: no input, no value", () => {
    const { container } = render(<Harness initial={SECRET_MASK} />);
    expect(screen.getByText(/Valor guardado/)).toBeTruthy();
    expect(container.querySelector("input")).toBeNull();
    expect(container.textContent).not.toContain(SECRET_MASK);
  });

  it("Cambiar opens an empty password field; Cancelar restores the mask", () => {
    const seen: string[] = [];
    const { container } = render(<Harness initial={SECRET_MASK} onValue={(v) => seen.push(v)} />);
    fireEvent.click(screen.getByRole("button", { name: "Cambiar ApiKey" }));
    const input = container.querySelector("input")!;
    expect(input.type).toBe("password");
    expect(input.value).toBe("");
    fireEvent.change(input, { target: { value: "sk-new" } });
    expect(container.querySelector("input")!.value).toBe("sk-new");
    fireEvent.change(container.querySelector("input")!, { target: { value: "" } });
    fireEvent.click(screen.getByRole("button", { name: "Cancelar el cambio de ApiKey" }));
    expect(seen.at(-1)).toBe(SECRET_MASK);
    expect(screen.getByText(/Valor guardado/)).toBeTruthy();
  });

  it("a ${VARIABLE} reference is shown in clear text; anything else is a password field", () => {
    const { container } = render(<Harness initial="${MY_KEY}" />);
    const input = container.querySelector("input")!;
    expect(input.type).toBe("text");
    expect(input.value).toBe("${MY_KEY}");
    fireEvent.change(input, { target: { value: "sk-secret" } });
    expect(container.querySelector("input")!.type).toBe("password");
  });
});
