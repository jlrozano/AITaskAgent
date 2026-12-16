/// <reference types="vitest/config" />
import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import { resolve } from "node:path";

// Build de biblioteca: dist/index.js, dist/mermaid.js y dist/rich.js (ES) + dist/chat.css; React queda fuera (peer). El anfitrión puede consumir
// también el código fuente (main = src/index.ts), como hace el cliente web de ejemplo.
export default defineConfig({
  plugins: [react()],
  build: {
    lib: {
      entry: { index: resolve(import.meta.dirname, "src/index.ts"), mermaid: resolve(import.meta.dirname, "src/mermaid.ts"), rich: resolve(import.meta.dirname, "src/rich.ts") },
      formats: ["es"],
      fileName: (_format, name) => `${name}.js`,
      cssFileName: "chat",
    },
    rollupOptions: { external: ["react", "react-dom", "react-dom/server", "react/jsx-runtime", "streamdown", "@streamdown/mermaid", "@streamdown/code", "mermaid", "react-super-mermaid", "svg-pan-zoom"] },
  },
  test: { environment: "node", testTimeout: 15000, include: ["tests/**/*.test.{ts,tsx}"] },
});
