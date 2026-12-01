import { defineConfig } from 'vitest/config';
import react from '@vitejs/plugin-react';

// Backend de desarrollo: WorkflowDesignerWeb escucha solo en 127.0.0.1:5190 (docs/designer/architecture.md §1).
const backend = 'http://127.0.0.1:5190';

export default defineConfig({
  plugins: [react()],
  server: {
    port: 5174,
    strictPort: true,
    proxy: {
      '/api': {
        target: backend,
        // Host se reenvía tal cual (localhost:5174): el backend solo admite hosts de loopback.
        changeOrigin: false,
        configure: (proxy) => {
          // Si el navegador corta la petición (pestaña cerrada, cancelación), se corta también la del backend.
          proxy.on('proxyReq', (proxyReq, _req, res) => {
            res.on('close', () => {
              if (!res.writableEnded) proxyReq.destroy();
            });
          });
          // SSE: cabeceras en cuanto llegan, sin comprimir ni agrupar la respuesta.
          proxy.on('proxyRes', (proxyRes, _req, res) => {
            const type = String(proxyRes.headers['content-type'] ?? '');
            if (type.startsWith('text/event-stream')) {
              proxyRes.headers['cache-control'] = 'no-cache';
              proxyRes.headers['x-accel-buffering'] = 'no';
              res.once('pipe', () => res.flushHeaders());
            }
          });
        },
      },
    },
  },
  build: {
    // La SPA se sirve desde el wwwroot del backend (UseStaticFiles + MapFallbackToFile).
    outDir: '../wwwroot',
    emptyOutDir: true,
    chunkSizeWarningLimit: 1500,
  },
  test: {
    environment: 'jsdom',
    setupFiles: './src/test/setup.ts',
    css: false,
    restoreMocks: true,
    // Los tests de App cargan el lienzo (import dinámico) y con la máquina cargada superan los 5 s por defecto.
    testTimeout: 15000,
  },
});
