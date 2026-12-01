// Los prompts que traen los plugins cargados (GET /api/plugins/{id}/prompts, architecture.md §25.10): solo se leen. Se piden por cada plugin
// cargado con plantillas y se vuelven a pedir cuando cambia el conjunto de plugins cargados; uno que falla no estropea a los demás.
import { useCallback, useEffect, useMemo, useState } from 'react';
import { useApi, usePluginsOptional } from '../../state';

export interface PluginPromptGroup {
  /** Id del plugin. */
  id: string;
  /** Nombres de sus prompts, ordenados por el servidor; nunca vacío. */
  names: string[];
}

export interface PluginPrompts {
  groups: PluginPromptGroup[];
  /** El texto de un prompt de un plugin. */
  load: (id: string, name: string) => Promise<string>;
}

export function usePluginPrompts(): PluginPrompts {
  const api = useApi();
  const plugins = usePluginsOptional();
  const key = useMemo(
    () =>
      (plugins?.list?.plugins ?? [])
        .filter((p) => p.state === 'loaded' && p.hasTemplates)
        .map((p) => p.id)
        .join('\n'),
    [plugins?.list],
  );
  const [groups, setGroups] = useState<PluginPromptGroup[]>([]);

  useEffect(() => {
    const ids = key === '' ? [] : key.split('\n');
    if (ids.length === 0) {
      setGroups([]);
      return;
    }
    let alive = true;
    void Promise.all(ids.map((id) => api.listPluginPrompts(id).then((names) => ({ id, names }), () => ({ id, names: [] as string[] })))).then((all) => {
      if (alive) setGroups(all.filter((g) => g.names.length > 0));
    });
    return () => {
      alive = false;
    };
  }, [api, key]);

  const load = useCallback(async (id: string, name: string) => (await api.getPluginPrompt(id, name)).text, [api]);
  return { groups, load };
}
