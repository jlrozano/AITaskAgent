import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { createHttpApi, isMockRequested, type WorkflowApi } from './api/client';
import { App } from './app/App';
import { AppProviders } from './app/providers';
import './styles/tokens.css';

async function chooseApi(): Promise<WorkflowApi> {
  if (!isMockRequested(window.location.search, import.meta.env)) return createHttpApi();
  // Import dinámico: la API simulada no entra en el bundle principal.
  const { createMockApi } = await import('./api/mock');
  // Con plugins de demostración (los dos orígenes, en varios estados y con un repositorio local) para ver «Plugins instalados» con datos.
  return createMockApi({ plugins: { demo: true } });
}

const root = document.getElementById('root');
if (!root) throw new Error('Falta #root en index.html');

void chooseApi().then((api) => {
  createRoot(root).render(
    <StrictMode>
      <AppProviders api={api}>
        <App />
      </AppProviders>
    </StrictMode>,
  );
});
