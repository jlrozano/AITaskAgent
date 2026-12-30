import { describe, expect, it } from "vitest";
import { loadRichMarkdown } from "../src/rich.ts";

describe("@jlrozano/aitaskagent-chat/rich", () => {
  it("returns the Markdown options with Mermaid and code highlighting for the common languages", async () => {
    const md = await loadRichMarkdown();
    expect(md.plugins?.mermaid).toBeTruthy();
    // El visor del kit (react-super-mermaid + mermaid + svg-pan-zoom, instalados como dev) va como renderer de «mermaid».
    expect(md.plugins?.renderers?.map((r) => r.language)).toEqual(["mermaid"]);
    const code = md.plugins?.code;
    expect(code).toBeTruthy();
    for (const lang of ["json", "yaml", "sql", "csharp", "typescript", "javascript", "python", "bash", "powershell", "xml", "html", "css", "diff"]) {
      expect(code!.supportsLanguage(lang as never), lang).toBe(true);
    }
    // Primer test que importa Mermaid y Shiki en frío: en un disco lento o una caché fría (CI, NAS) pasa de los 15 s globales (medido: 57 s).
  }, 60_000);

  it("viewer: false keeps Streamdown's Mermaid block; a host renderer for mermaid comes first and wins", async () => {
    expect((await loadRichMarkdown({ viewer: false })).plugins?.renderers).toBeUndefined();
    const own = { language: "mermaid", component: () => null };
    const md = await loadRichMarkdown({ markdown: { plugins: { renderers: [own] } } });
    expect(md.plugins?.renderers?.[0]).toBe(own);
    expect(md.plugins?.renderers).toHaveLength(2);
  });

  it("keeps what the host passes and lets its plugins win", async () => {
    const mermaidTheme = "dark" as const;
    const md = await loadRichMarkdown({ markdown: { mermaidTheme, imagePrefixes: ["/img/"] } });
    expect(md.mermaidTheme).toBe("dark");
    expect(md.imagePrefixes).toEqual(["/img/"]);
    expect(md.plugins?.code).toBeTruthy();
  });
});
