// Listas de la biblioteca (`GET /library/configs` y `/library/templates`) para quien las necesite: la vista Biblioteca, «Aplicar
// configuración», «Guardar como configuración», «Nuevo desde configuración» y la sección «Plantillas» de la paleta. Se leen al
// montarse; `revision` fuerza una relectura (una plantilla guardada, renombrada o borrada).
import { useCallback, useEffect, useRef, useState } from 'react';
import type { LibraryItemDto } from '../api/types';
import { errorMessage, useApi } from './api';
import { useTemplateUi } from './templateUi';

export interface LibraryConfigsValue {
  items: LibraryItemDto[];
  loading: boolean;
  error: string | null;
  reload: () => Promise<void>;
}

function useLibraryList(load: () => Promise<LibraryItemDto[]>, revision = 0): LibraryConfigsValue {
  const [items, setItems] = useState<LibraryItemDto[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const alive = useRef(true);

  useEffect(() => {
    alive.current = true;
    return () => {
      alive.current = false;
    };
  }, []);

  const reload = useCallback(async () => {
    setLoading(true);
    try {
      const list = await load();
      if (!alive.current) return;
      setItems(list);
      setError(null);
    } catch (e) {
      if (alive.current) setError(errorMessage(e));
    } finally {
      if (alive.current) setLoading(false);
    }
  }, [load]);

  useEffect(() => {
    void reload();
  }, [reload, revision]);

  return { items, loading, error, reload };
}

export function useLibraryConfigs(): LibraryConfigsValue {
  const api = useApi();
  return useLibraryList(useCallback(() => api.listLibraryConfigs(), [api]));
}

/** Plantillas de la biblioteca; se relee cuando alguien avisa con `notifyTemplatesChanged()`. */
export function useLibraryTemplates(): LibraryConfigsValue {
  const api = useApi();
  const { templatesRevision } = useTemplateUi();
  return useLibraryList(useCallback(() => api.listLibraryTemplates(), [api]), templatesRevision);
}
