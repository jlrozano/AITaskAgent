import { useCallback, useEffect, useRef, useState } from 'react';
import { confirmLeave } from './useLeaveGuard';

export type AppView = 'designer' | 'config' | 'library' | 'installed';

/** Pestañas de la biblioteca: `#/library/configs|templates[/<nombre>]`. */
export type LibraryTab = 'configs' | 'templates';

/** `#/designer/<paquete>`, `#/config/<paquete>`, `#/library/configs|templates/<nombre>` o `#/installed` (plugins del workspace; no lleva paquete). Sin router: el hash basta y sobrevive a recargar. */
export interface HashRoute {
  view: AppView;
  /** Nombre del paquete abierto (null = ninguno en la URL; la biblioteca nunca lo lleva). */
  package: string | null;
  /** Solo en la vista Biblioteca: la pestaña y el elemento elegido (null = ninguno). */
  library?: { kind: LibraryTab; name: string | null };
}

function decode(value: string): string {
  try {
    return decodeURIComponent(value);
  } catch {
    return value;
  }
}

export function parseHash(hash: string): HashRoute {
  const [head = '', ...rest] = hash.replace(/^#\/?/, '').split('/');
  const name = rest.join('/');
  const view = head.toLowerCase();
  // `#/environment` es el nombre antiguo de la vista de configuración.
  if (view === 'config' || view === 'environment') return { view: 'config', package: name ? decode(name) : null };
  if (view === 'installed') return { view: 'installed', package: null };
  if (view === 'library') {
    const [kind = '', ...item] = rest;
    const itemName = item.join('/');
    return { view: 'library', package: null, library: { kind: kind.toLowerCase() === 'templates' ? 'templates' : 'configs', name: itemName ? decode(itemName) : null } };
  }
  return { view: 'designer', package: view === 'designer' && name ? decode(name) : null };
}

export function formatHash(route: HashRoute): string {
  if (route.view === 'library') {
    const { kind = 'configs', name = null } = route.library ?? {};
    return `#/library/${kind}${name ? `/${encodeURIComponent(name)}` : ''}`;
  }
  if (route.view === 'installed') return '#/installed';
  const base = route.view === 'config' ? '#/config' : '#/designer';
  return route.package ? `${base}/${encodeURIComponent(route.package)}` : base;
}

export interface NavigateOptions {
  /** Navega sin consultar los avisos de cambios pendientes (sincronizaciones automáticas, no acciones del usuario). */
  force?: boolean;
}

export type Navigate = (route: HashRoute, options?: NavigateOptions) => boolean;

/**
 * Ruta actual y `navigate`. Toda navegación iniciada por el usuario pasa por `confirmLeave()`: si algún aviso
 * (p. ej. el borrador del entorno) sigue pendiente y el usuario decide quedarse, no se navega y devuelve `false`.
 * Los cambios de hash externos (atrás/adelante, editar la URL) ya han cambiado la URL: si el usuario se queda,
 * se restaura el hash anterior.
 */
export function useHashRoute(): [HashRoute, Navigate] {
  const [route, setRoute] = useState<HashRoute>(() => parseHash(window.location.hash));
  const current = useRef(route);
  current.current = route;

  useEffect(() => {
    const onChange = () => {
      const next = parseHash(window.location.hash);
      if (formatHash(next) === formatHash(current.current)) return;
      if (!confirmLeave()) {
        window.history.replaceState(null, '', formatHash(current.current));
        return;
      }
      setRoute(next);
    };
    window.addEventListener('hashchange', onChange);
    return () => window.removeEventListener('hashchange', onChange);
  }, []);

  const navigate = useCallback<Navigate>((next, options) => {
    const hash = formatHash(next);
    if (!options?.force && hash !== formatHash(current.current) && !confirmLeave()) return false;
    if (window.location.hash !== hash) window.history.pushState(null, '', hash);
    setRoute(next);
    return true;
  }, []);

  return [route, navigate];
}
