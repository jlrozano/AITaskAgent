// Cabecera: marca, menú de paquetes, título con estado de guardado, vistas, candado de claves y tema.
import { useEffect } from 'react';
import { PackageMenu, SecretsLock } from '../features/packages';
import { AppSettingsControl } from '../features/settings';
import { WorkspaceControl } from '../features/workspace';
import { ValidationIndicator } from '../features/workflows';
import type { AppView, HashRoute, Navigate } from '../shared/hooks/useHashRoute';
import { useTheme, type ThemePreference } from '../shared/theme';
import { Button } from '../shared/ui';
import { packageTitle, useInstalledSummary, usePackages, useWorkflow } from '../state';

const NEXT_THEME: Record<ThemePreference, ThemePreference> = { auto: 'light', light: 'dark', dark: 'auto' };
const THEME_LABEL: Record<ThemePreference, string> = { auto: 'Tema: sistema', light: 'Tema: claro', dark: 'Tema: oscuro' };
const VIEWS: { id: AppView; label: string }[] = [
  { id: 'designer', label: 'Diseñador' },
  { id: 'config', label: 'Configuración' },
  { id: 'library', label: 'Biblioteca' },
  { id: 'installed', label: 'Plugins instalados' },
];
const APP_TITLE = 'Diseñador de workflows';

export interface AppHeaderProps {
  route: HashRoute;
  navigate: Navigate;
}

export function AppHeader({ route, navigate }: AppHeaderProps) {
  const { errors, fileName, canUndo, canRedo, actions } = useWorkflow();
  const { dirty } = usePackages();
  const installed = useInstalledSummary();
  const { preference, setPreference } = useTheme();
  const title = packageTitle(fileName, dirty);

  // El título de la pestaña lleva el mismo `●` que la cabecera.
  useEffect(() => {
    document.title = fileName === null ? APP_TITLE : `${title} · ${APP_TITLE}`;
  }, [fileName, title]);

  return (
    <header className="app-header">
      <span className="app-header__brand">{APP_TITLE}</span>
      <WorkspaceControl />
      <AppSettingsControl />
      <PackageMenu />
      {route.view === 'designer' && <ValidationIndicator />}
      <span className="app-header__title" aria-label="Paquete abierto">
        {title}
      </span>
      <span className={dirty ? 'app-header__status app-header__status--dirty' : 'app-header__status'} role="status">
        {fileName === null ? 'Sin abrir' : dirty ? 'Sin guardar' : 'Guardado'}
        {errors.length > 0 && ` · ${errors.length} error${errors.length === 1 ? '' : 'es'}`}
      </span>
      {route.view === 'designer' && (
        <div className="app-header__history">
          <Button size="sm" variant="ghost" onClick={actions.undo} disabled={!canUndo} title="Deshacer (Ctrl+Z)">
            Deshacer
          </Button>
          <Button size="sm" variant="ghost" onClick={actions.redo} disabled={!canRedo} title="Rehacer (Ctrl+Y)">
            Rehacer
          </Button>
        </div>
      )}
      <nav className="app-header__views" aria-label="Vistas">
        {VIEWS.map((view) => (
          <Button
            key={view.id}
            size="sm"
            variant={route.view === view.id ? 'primary' : 'ghost'}
            aria-current={route.view === view.id ? 'page' : undefined}
            onClick={() => navigate({ view: view.id, package: fileName })}
          >
            {view.label}
            {view.id === 'installed' && (
              <span className="app-header__count" title={`${installed.plugins} plugins${installed.attention > 0 ? `; ${installed.attention} con problemas, pendientes de confianza o a la espera de reinicio` : ''}`}>
                {' '}
                ({installed.plugins}
                {installed.attention > 0 ? ' ⚠' : ''})
              </span>
            )}
          </Button>
        ))}
      </nav>
      <SecretsLock />
      <Button size="sm" variant="ghost" onClick={() => setPreference(NEXT_THEME[preference])}>
        {THEME_LABEL[preference]}
      </Button>
    </header>
  );
}
