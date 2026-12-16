// Demo en desarrollo: `npm run demo` monta el editor contra el mock de llm-config-protocol/1, servido por el propio Vite.
import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import { createMockHandler } from "./mock-server/mock.ts";

export default defineConfig({
  plugins: [
    react(),
    {
      name: "llm-config-mock",
      configureServer(server) {
        const handler = createMockHandler();
        server.middlewares.use((req, res, next) => handler(req, res, next));
      },
    },
  ],
});
