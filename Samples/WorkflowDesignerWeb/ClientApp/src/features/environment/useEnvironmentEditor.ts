// Estado del panel: borradores de configuración, schemas y prompts, validación y guardado único. Avisa al paquete de sus
// borradores sin enviar (para el `●` y para enviarlos antes de empaquetar con Ctrl+S).
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { EnvironmentDto } from '../../api/types';
import type { EnvModel } from './model/types';
import { useLeaveGuard } from '../../shared/hooks/useLeaveGuard';
import { useToast } from '../../shared/ui';
import { errorMessage, useCatalog, useEnvironment, usePackages } from '../../state';
import { maskTypedSecrets, normalizeApiKeys } from './model/apiKey';
import { providersNeedingModels } from './model/autoModels';
import { fromWire, toWire } from './model/environmentMapping';
import { mergeProviderModels } from './model/environmentOps';
import { hasErrors, validateEnvironment, type EnvIssue, type ValidationContext } from './model/environmentValidation';
import { parseSchemaText } from './model/resourceChecks';
import { useEnvironmentDraft, type EnvironmentDraft } from './useEnvironmentDraft';
import { useResourceDrafts, type ResourceDrafts } from './useResourceDrafts';

export type SaveStatus = 'saved' | 'dirty' | 'saving' | 'error';

export interface EnvironmentEditor {
  env: EnvironmentDraft;
  issues: EnvIssue[];
  schemas: ResourceDrafts;
  prompts: ResourceDrafts;
  status: SaveStatus;
  dirty: boolean;
  saveError: string | null;
  requestSave: () => void;
  /** Valida y envía los borradores; `false` si hay errores o falló algún envío. */
  flush: () => Promise<boolean>;
  discard: () => void;
}

const SCHEMA_TEMPLATE = '{\n  "type": "object",\n  "properties": {}\n}';

export interface EnvironmentEditorOptions {
  /** La configuración no es la del paquete abierto (es de la biblioteca): no marca «sin guardar» el paquete ni habla de él. */
  standalone?: boolean;
}

export function useEnvironmentEditor(environment: EnvironmentDto, { standalone = false }: EnvironmentEditorOptions = {}): EnvironmentEditor {
  const api = useEnvironment();
  const { show } = useToast();
  const { reportDrafts } = usePackages();
  const { steps, serviceTypes, timeoutDefaults } = useCatalog();
  const env = useEnvironmentDraft(environment);
  const schemas = useResourceDrafts({
    names: api.schemas,
    load: async (name) => JSON.stringify(await api.loadSchema(name), null, 2),
    save: async (name, text) => {
      const parsed = parseSchemaText(text);
      if (!parsed.ok) throw new Error(parsed.error);
      await api.saveSchema(name, parsed.value);
    },
    remove: api.deleteSchema,
    validate: (text) => {
      const parsed = parseSchemaText(text);
      return parsed.ok ? null : parsed.error;
    },
    initialText: SCHEMA_TEMPLATE,
  });
  const prompts = useResourceDrafts({ names: api.prompts, load: api.loadPrompt, save: api.savePrompt, remove: api.deletePrompt, initialText: '' });

  const [saving, setSaving] = useState(false);
  const [saveError, setSaveError] = useState<string | null>(null);

  // Lo que el catálogo del servidor aporta a la validación (servicios, tipos de step, tope de los límites); sin catálogo no se comprueba.
  const context = useMemo<ValidationContext>(
    () => ({
      serviceTypes: serviceTypes.map((t) => t.name),
      stepTags: steps.length > 0 ? steps.map((s) => s.tag) : undefined,
      maxSeconds: timeoutDefaults?.maxSeconds,
      serviceTypeDefs: serviceTypes,
    }),
    [serviceTypes, steps, timeoutDefaults],
  );
  const issues = useMemo(() => validateEnvironment(normalizeApiKeys(env.draft), context), [env.draft, context]);
  const dirty = env.dirty || schemas.dirty || prompts.dirty;
  useLeaveGuard(dirty ? 'Hay cambios sin guardar en la configuración. Si sales se perderán.' : null);

  const listing = useMemo(() => serviceTypes.filter((t) => t.listsModels).map((t) => t.name), [serviceTypes]);
  const fillModels = useCallback(
    async (before: EnvModel, saved: EnvModel) => {
      const list = api.listProviderModels;
      if (!list) return;
      let current = saved;
      const loaded: string[] = [];
      for (const provider of providersNeedingModels(before, saved, listing)) {
        try {
          const result = await list(provider.name);
          const merged = mergeProviderModels(current, provider.uid, result.models.map((m) => m.name), result.models);
          current = merged.model;
          loaded.push(`«${provider.name}» (${merged.total})`);
        } catch (e) {
          show(`No se pudieron cargar los modelos de «${provider.name}»: ${errorMessage(e)} Añádelos a mano o usa «Actualizar modelos».`, 'warning');
        }
      }
      if (loaded.length === 0) return;
      await api.saveEnvironment(toWire(current));
      env.commit(current);
      show(`Modelos cargados y guardados: ${loaded.join(', ')}.`, 'success');
    },
    [api, env, listing, show],
  );

  const perform = useCallback(async (): Promise<boolean> => {
    setSaving(true);
    setSaveError(null);
    const failures: string[] = [];
    if (env.dirty) {
      const normalized = normalizeApiKeys(env.draft);
      try {
        await api.saveEnvironment(toWire(normalized));
        const saved = maskTypedSecrets(normalized);
        env.commit(saved);
        // Un proveedor nuevo (o con otra clave o servicio) sin modelos declarados: se consultan y se guardan ya, para que los perfiles
        // puedan elegir. Un fallo aquí no es un fallo del guardado: se avisa y la lista se puede rellenar a mano.
        try {
          await fillModels(fromWire(environment), saved);
        } catch (e) {
          show(`La configuración se guardó, pero no se pudieron guardar los modelos consultados: ${errorMessage(e)}`, 'warning');
        }
      } catch (e) {
        failures.push(`Configuración: ${errorMessage(e)}`);
      }
    }
    failures.push(...(await schemas.save()).map((f) => `Schema ${f}`));
    failures.push(...(await prompts.save()).map((f) => `Prompt ${f}`));
    setSaving(false);
    if (failures.length > 0) {
      setSaveError(failures.join('\n'));
      show(`No se pudo guardar: ${failures[0]}`, 'error');
      return false;
    }
    // El servidor escribe configuración, schemas y prompts también en el zip, cada uno en el acto.
    show(standalone ? 'Configuración guardada en la biblioteca.' : 'Configuración guardada en el paquete.', 'success');
    return true;
  }, [api, environment, env, schemas, prompts, show, standalone, fillModels]);

  const flush = useCallback(async (): Promise<boolean> => {
    const resourceError = Object.entries({ ...schemas.errors }).map(([n, m]) => `Schema «${n}»: ${m}`)[0];
    if (hasErrors(issues) || resourceError) {
      const first = issues.find((i) => i.severity === 'error')?.message;
      show(resourceError ?? (first ? `Corrige antes de guardar: ${first}` : 'Corrige los errores marcados antes de guardar.'), 'error');
      return false;
    }
    return perform();
  }, [issues, schemas.errors, perform, show]);

  const requestSave = useCallback(() => {
    void flush();
  }, [flush]);

  // El paquete sabe de los borradores sin enviar y puede enviarlos (Ctrl+S) antes de empaquetar. `flush` cambia en cada
  // render: se registra una función estable que lee la última, para avisar solo cuando cambia `dirty`.
  const flushRef = useRef(flush);
  flushRef.current = flush;
  const flushLatest = useCallback(() => flushRef.current(), []);
  useEffect(() => {
    if (!standalone) reportDrafts(dirty, flushLatest);
  }, [dirty, flushLatest, reportDrafts, standalone]);
  useEffect(() => () => (standalone ? undefined : reportDrafts(false)), [reportDrafts, standalone]);

  const discard = useCallback(() => {
    env.discard();
    schemas.discard();
    prompts.discard();
    setSaveError(null);
  }, [env, schemas, prompts]);

  const status: SaveStatus = saving ? 'saving' : saveError ? 'error' : dirty ? 'dirty' : 'saved';
  return { env, issues, schemas, prompts, status, dirty, saveError, requestSave, flush, discard };
}
