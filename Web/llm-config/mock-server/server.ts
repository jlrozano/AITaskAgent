// Servidor HTTP del mock de llm-config-protocol/1 (node:http). `npm run mock` (puerto LLM_CONFIG_MOCK_PORT, 7183 por defecto).
import { createServer, type Server } from "node:http";
import type { AddressInfo } from "node:net";
import { createMockHandler, type MockHandler, type MockOptions } from "./mock.ts";

export interface LlmConfigMock {
  /** Base de las rutas, p. ej. `http://127.0.0.1:7183/api/llm-config`. */
  url: string;
  handler: MockHandler;
  close(): Promise<void>;
}

export async function startMock(options: MockOptions & { port?: number } = {}): Promise<LlmConfigMock> {
  const handler = createMockHandler(options);
  const server: Server = createServer((req, res) => handler(req, res));
  await new Promise<void>((resolve) => server.listen(options.port ?? 0, "127.0.0.1", resolve));
  const { port } = server.address() as AddressInfo;
  return {
    url: `http://127.0.0.1:${port}${options.prefix ?? "/api/llm-config"}`,
    handler,
    close: () => new Promise<void>((resolve) => server.close(() => resolve())),
  };
}

if (process.argv[1]?.endsWith("server.ts")) {
  const mock = await startMock({ port: Number(process.env.LLM_CONFIG_MOCK_PORT ?? 7183) });
  console.log(`llm-config mock en ${mock.url}`);
}
