// Shell de la aplicación: solo compone. Cada feature entra por su src/features/<feature>/index.ts.
import { Suspense, lazy, useState } from 'react';
import { ParametersForm } from '../features/inspector';
import { ConfigLibraryActions, LibraryView } from '../features/library';
import { MigrationBanner, PackagePrompts, SecretsBanner } from '../features/packages';
import { TemplateDialogs } from '../features/templates';
import { ErrorBoundary } from '../shared/ui';
import { useHashRoute } from '../shared/hooks/useHashRoute';
import { AppHeader } from './AppHeader';
import { DesignerLayout } from './DesignerLayout';
import { useAppShortcuts } from './useAppShortcuts';
import { usePackageRoute } from './usePackageRoute';
import './app.css';
import './sideColumn.css';

// La vista de configuración (formularios y editores) solo se descarga al abrirla. Una carga fallida se recuerda en el `lazy`,
// así que «Reintentar» crea uno nuevo.
// La vista previa de las plantillas arrastra el lienzo (@xyflow/react): se descarga con la pestaña, no con la aplicación.
const TemplatePreview = lazy(() => import('../features/canvas').then((m) => ({ default: m.ReadOnlyWorkflowCanvas })));

const loadInstalledView = () => lazy(() => import('../features/plugins/PluginsView').then((m) => ({ default: m.PluginsView })));
const loadEnvironmentPanel = () => lazy(() => import('../features/environment').then((m) => ({ default: m.EnvironmentPanel })));

export function App() {
  const [route, navigate] = useHashRoute();
  const [EnvironmentPanel, setEnvironmentPanel] = useState(loadEnvironmentPanel);
  const [InstalledView, setInstalledView] = useState(loadInstalledView);
  usePackageRoute(route, navigate);
  useAppShortcuts();

  return (
    <div className="app">
      <AppHeader route={route} navigate={navigate} />
      <MigrationBanner />
      <SecretsBanner />
      <main className="app__main">
        {route.view === 'config' ? (
          <ErrorBoundary label="Configuración" onRetry={() => setEnvironmentPanel(loadEnvironmentPanel)}>
            <Suspense fallback={<p className="app__loading">Cargando…</p>}>
              <EnvironmentPanel extraActions={<ConfigLibraryActions />} />
            </Suspense>
          </ErrorBoundary>
        ) : route.view === 'installed' ? (
          <ErrorBoundary label="Plugins instalados" onRetry={() => setInstalledView(loadInstalledView)}>
            <Suspense fallback={<p className="app__loading">Cargando…</p>}>
              <InstalledView />
            </Suspense>
          </ErrorBoundary>
        ) : route.view === 'library' ? (
          <ErrorBoundary label="Biblioteca">
            <Suspense fallback={<p className="app__loading">Cargando…</p>}>
              <LibraryView route={route} navigate={navigate} ConfigPanel={EnvironmentPanel} TemplatePreview={TemplatePreview} />
            </Suspense>
          </ErrorBoundary>
        ) : (
          <ErrorBoundary label="Diseñador">
            <DesignerLayout />
          </ErrorBoundary>
        )}
      </main>
      <PackagePrompts />
      <TemplateDialogs ParametersForm={ParametersForm} />
    </div>
  );
}
