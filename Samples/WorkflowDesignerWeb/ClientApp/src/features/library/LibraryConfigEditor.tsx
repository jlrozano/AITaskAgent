// El editor de Configuración sobre una configuración de la biblioteca (RF-14): la misma vista, otra fuente. Aporta el
// `EnvironmentValue` desde `/library/configs/{n}` y deja que el panel de configuración (`ConfigPanel`, que pone la app: las
// features no se importan entre sí) pinte lo demás.
import { Suspense, useCallback, useEffect, useMemo, useState, type ComponentType } from 'react';
import type { EnvironmentDto } from '../../api/types';
import { useToast } from '../../shared/ui';
import { EnvironmentSourceProvider, errorMessage, useApi, useSecrets, type EnvironmentValue } from '../../state';

/** El editor de configuración de la app (`EnvironmentPanel`) en su modo de biblioteca. */
export type ConfigPanel = ComponentType<{ library: { name: string } }>;

const NOT_AVAILABLE = (what: string) => () => Promise.reject(new Error(`Los ${what} son del paquete, no de la configuración.`));

export function LibraryConfigEditor({ name, ConfigPanel, onSaved }: { name: string; ConfigPanel: ConfigPanel; onSaved?: () => void }) {
  const api = useApi();
  const { withUnlock, refresh } = useSecrets();
  const { show } = useToast();
  const [environment, setEnvironment] = useState<EnvironmentDto | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);

  const reload = useCallback(async () => {
    setLoading(true);
    try {
      setEnvironment(await api.getLibraryConfig(name));
      setError(null);
    } catch (e) {
      setError(errorMessage(e));
    } finally {
      setLoading(false);
    }
  }, [api, name]);

  useEffect(() => {
    setEnvironment(null);
    void reload();
  }, [reload]);

  const saveEnvironment = useCallback(
    async (next: EnvironmentDto) => {
      // 423 `secrets_locked`: cifrar una clave nueva sin contraseña maestra; se pide y se repite una vez.
      const warnings = await withUnlock(() => api.saveLibraryConfig(name, next));
      for (const warning of warnings) show(warning, 'warning');
      setEnvironment(await api.getLibraryConfig(name));
      void refresh();
      onSaved?.();
    },
    [api, name, onSaved, refresh, show, withUnlock],
  );

  const value = useMemo<EnvironmentValue>(
    () => ({
      hasPackage: true,
      environment,
      schemas: [],
      prompts: [],
      profiles: environment ? Object.keys(environment.Profiles ?? {}) : [],
      loading,
      error,
      reload,
      saveEnvironment,
      loadSchema: NOT_AVAILABLE('schemas'),
      saveSchema: NOT_AVAILABLE('schemas'),
      deleteSchema: NOT_AVAILABLE('schemas'),
      loadPrompt: NOT_AVAILABLE('prompts'),
      savePrompt: NOT_AVAILABLE('prompts'),
      deletePrompt: NOT_AVAILABLE('prompts'),
    }),
    [environment, loading, error, reload, saveEnvironment],
  );

  return (
    <EnvironmentSourceProvider value={value}>
      <Suspense fallback={<p className="muted">Cargando…</p>}>
        <ConfigPanel library={{ name }} />
      </Suspense>
    </EnvironmentSourceProvider>
  );
}
