// De qué plantillas vienen los steps del paquete abierto (§7.7, caso 29): `GET /packages/{id}/template-origins`. Informativo: sirve
// para decir «insertada desde X (la plantilla ha cambiado desde entonces)» en el inspector; nada de esto afecta a la ejecución.
import { createContext, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import type { TemplateOriginDto } from '../api/types';
import { useApi } from './api';
import { usePackages } from './packages';
import { useTemplateUi } from './templateUi';

export interface TemplateOriginsValue {
  origins: TemplateOriginDto[];
  /** La inserción que incluye ese step (la última si lo incluyen varias), o undefined. */
  originOf: (stepId: string) => TemplateOriginDto | undefined;
}

const TemplateOriginsContext = createContext<TemplateOriginsValue | null>(null);

export function TemplateOriginsProvider({ children }: { children: ReactNode }) {
  const api = useApi();
  const { current } = usePackages();
  const { templatesRevision } = useTemplateUi();
  const [origins, setOrigins] = useState<TemplateOriginDto[]>([]);
  const packageId = current?.id ?? null;
  const editId = current?.editId ?? null;

  useEffect(() => {
    let alive = true;
    setOrigins([]);
    if (!packageId) return undefined;
    // Un servidor sin la ruta (o un fallo) no estorba: el indicador es informativo.
    api.getTemplateOrigins(packageId).then(
      (list) => alive && setOrigins(list),
      () => undefined,
    );
    return () => {
      alive = false;
    };
  }, [api, packageId, editId, templatesRevision]);

  const value = useMemo<TemplateOriginsValue>(
    () => ({ origins, originOf: (stepId) => [...origins].reverse().find((o) => o.stepIds.includes(stepId)) }),
    [origins],
  );
  return <TemplateOriginsContext.Provider value={value}>{children}</TemplateOriginsContext.Provider>;
}

export function useTemplateOrigins(): TemplateOriginsValue {
  const value = useContext(TemplateOriginsContext);
  if (!value) throw new Error('useTemplateOrigins() necesita un <TemplateOriginsProvider> por encima.');
  return value;
}
