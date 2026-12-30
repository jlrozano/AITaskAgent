import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import { resolve } from "node:path";

// The two kits are consumed from their source (no package is published): aliases to Web/chat/src and Web/llm-config/src.
const repo = resolve(import.meta.dirname, "../../..");
const chat = resolve(repo, "Web/chat/src");
const llmConfig = resolve(repo, "Web/llm-config/src");

export default defineConfig({
  plugins: [react()],
  resolve: {
    alias: [
      { find: /^@jlrozano\/aitaskagent-chat\/chat\.css$/, replacement: resolve(chat, "chat.css") },
      { find: /^@jlrozano\/aitaskagent-chat\/rich$/, replacement: resolve(chat, "rich.ts") },
      { find: /^@jlrozano\/aitaskagent-chat$/, replacement: resolve(chat, "index.ts") },
      { find: /^@jlrozano\/aitaskagent-llm-config\/llm-config\.css$/, replacement: resolve(llmConfig, "llm-config.css") },
      { find: /^@jlrozano\/aitaskagent-llm-config$/, replacement: resolve(llmConfig, "index.ts") },
    ],
    // The kit sources live outside this folder: they must use this app's React, not the one in their own node_modules.
    dedupe: ["react", "react-dom"],
  },
  server: {
    port: 5173,
    fs: { allow: [repo] },
    proxy: { "/api": "http://127.0.0.1:5197" },
  },
  // The .NET server serves this output as wwwroot.
  build: { outDir: "../wwwroot", emptyOutDir: true },
});
