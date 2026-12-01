// Insertar una plantilla en el documento (RF-21): `instantiate` en el servidor (valida, sustituye, remapea ids y copia
// schemas y prompts a la copia de trabajo) y, con lo devuelto, UN solo paso de deshacer en el documento.
import { useCallback } from 'react';
import type { InstantiateTemplateResult, JsonValue } from '../api/types';
import { collectIds } from '../domain';
import { useApi } from './api';
import { useEnvironment } from './environment';
import { usePackages } from './packages';
import { useTemplateUi, type InsertTarget } from './templateUi';
import { useWorkflow } from './workflow';

export interface InsertTemplateOptions {
  params: Record<string, JsonValue>;
  prefix?: string;
  destination: InsertTarget;
}

export type InsertTemplate = (template: string, options: InsertTemplateOptions) => Promise<InstantiateTemplateResult>;

export function useTemplateInsert(): InsertTemplate {
  const api = useApi();
  const { current, noteChange } = usePackages();
  const { document, actions } = useWorkflow();
  const { reload } = useEnvironment();
  const { notifyTemplatesChanged } = useTemplateUi();

  return useCallback(
    async (template, { params, prefix, destination }) => {
      if (!current) throw new Error('Abre un paquete para insertar una plantilla.');
      const result = await api.instantiateTemplate(template, {
        package: current.id,
        params,
        ...(prefix ? { prefix } : {}),
        existingIds: collectIds(document),
      });
      // Las posiciones que traiga la plantilla no se usan: las cajas se colocan donde se soltó (`at`) o, sin él, con la automática.
      actions.insertSteps(result.steps, destination.slot, destination.index, destination.at);
      // Lo copiado (schemas, prompts, origen) ya está en la copia de trabajo: el paquete queda con cambios y se relee lo que lista.
      noteChange();
      notifyTemplatesChanged();
      await reload();
      return result;
    },
    [api, current, document, actions, noteChange, notifyTemplatesChanged, reload],
  );
}
