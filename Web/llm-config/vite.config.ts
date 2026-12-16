/// <reference types="vitest/config" />
import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import { resolve } from "node:path";

// Build de biblioteca: dist/index.js (ES) + dist/llm-config.css; React queda fuera (peer).
export default defineConfig({
  plugins: [react()],
  build: {
    lib: {
      entry: { index: resolve(import.meta.dirname, "src/index.ts") },
      formats: ["es"],
      fileName: (_format, name) => `${name}.js`,
      cssFileName: "llm-config",
    },
    rollupOptions: { external: ["react", "react-dom", "react-dom/server", "react/jsx-runtime"] },
  },
  test: { environment: "node", testTimeout: 15000, include: ["tests/**/*.test.{ts,tsx}"] },
});
