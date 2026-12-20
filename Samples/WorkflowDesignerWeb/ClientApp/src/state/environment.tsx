// Configuración del paquete abierto: config.json (proveedores, perfiles, almacenes, tools) y las listas de schemas y prompts
// del paquete. Sin paquete abierto, `environment` es null y `hasPackage` false (la vista dice «Abre un paquete»).
// Las operaciones de guardado devuelven promesas que rechazan con ApiError: la feature decide cómo avisar. Cada escritura
// se aplica en el acto a la copia de trabajo del servidor, que la escribe también en el zip (solo esa entrada). Nada queda
// «sin guardar» salvo un 409 (el zip cambió por fuera), que `usePackages().persisted()` anota y convierte en el diálogo de conflicto.
import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import type { EnvironmentDto, JsonValue, ProviderModelsDto } from '../api/types';
import { useToast } from '../shared/ui';
import { errorMessage, useApi } from './api';
import { usePackages } from './packages';
import { useSecrets } from './secrets';

export interface EnvironmentValue {
  /** Hay un paquete abierto del que leer la configuración. */
  hasPackage: boolean;
  environment: EnvironmentDto | null;
  /** Nombres de schema (sin `.json`). */
  schemas: string[];
  /** Nombres de prompt (sin `.md`). */
  prompts: string[];
  /** Perfiles definidos, para los desplegables de `profileName`. */
  profiles: string[];
  loading: boolean;
  error: string | null;
  reload: () => Promise<void>;
  saveEnvironment: (environment: EnvironmentDto) => Promise<void>;
  loadSchema: (name: string) => Promise<JsonValue>;
  saveSchema: (name: string, content: JsonValue) => Promise<void>;
  deleteSchema: (name: string) => Promise<void>;
  loadPrompt: (name: string) => Promise<string>;
  savePrompt: (name: string, text: string) => Promise<void>;
  deletePrompt: (name: string) => Promise<void>;
  /**
   * Modelos que el proveedor `name` (de la configuración GUARDADA) dice tener. El servidor usa la clave guardada y no la devuelve;
   * con las claves bloqueadas pide la contraseña maestra y repite una vez. Ausente si la fuente no es un paquete (biblioteca).
   */
  listProviderModels?: (name: string) => Promise<ProviderModelsDto>;
}

const EnvironmentContext = createContext<EnvironmentValue | null>(null);

export function EnvironmentProvider({ children }: { children: ReactNode }) {
  const api = useApi();
  const { current, persisted } = usePackages();
  const { withUnlock, refresh: refreshSecrets } = useSecrets();
  const { show } = useToast();
  const packageId = current?.id ?? null;
  const editId = current?.editId ?? null;
  const [environment, setEnvironment] = useState<EnvironmentDto | null>(null);
  const [schemas, setSchemas] = useState<string[]>([]);
  const [prompts, setPrompts] = useState<string[]>([]);
  const [loading, setLoading] = useState(packageId !== null);
  const [error, setError] = useState<string | null>(null);
  const idRef = useRef(packageId);
  idRef.current = packageId;

  /** Id del paquete abierto o error: las escrituras sin paquete no tienen adónde ir. */
  const requireId = useCallback((): string => {
    if (!idRef.current) throw new Error('Abre un paquete para editar su configuración.');
    return idRef.current;
  }, []);

  const reload = useCallback(async () => {
    if (!packageId) {
      setEnvironment(null);
      setSchemas([]);
      setPrompts([]);
      setError(null);
      setLoading(false);
      return;
    }
    setLoading(true);
    try {
      const [env, schemaNames, promptNames] = await Promise.all([api.getConfig(packageId), api.listSchemas(packageId), api.listPrompts(packageId)]);
      if (idRef.current !== packageId) return;
      setEnvironment(env);
      setSchemas(schemaNames);
      setPrompts(promptNames);
      setError(null);
    } catch (e) {
      if (idRef.current === packageId) setError(errorMessage(e));
    } finally {
      if (idRef.current === packageId) setLoading(false);
    }
  }, [api, packageId]);

  // Otro paquete (o el mismo reabierto): lo del anterior se olvida antes de leer lo nuevo.
  useEffect(() => {
    setEnvironment(null);
    setSchemas([]);
    setPrompts([]);
    void reload();
  }, [reload, editId]);

  const saveEnvironment = useCallback(
    async (next: EnvironmentDto) => {
      const id = requireId();
      // 423 `secrets_locked`: cifrar una clave nueva sin contraseña maestra; se pide y se repite una vez.
      // 409: el servidor escribió la copia de trabajo pero no pudo actualizar el zip (cambió por fuera): `persisted` la deja
      // pendiente y abre el diálogo de conflicto.
      const warnings = await persisted(() => withUnlock(() => api.saveConfig(id, next)));
      // La configuración guardada ya está también en el zip (solo ella): no deja el paquete «sin guardar».
      for (const warning of warnings) show(warning, 'warning');
      setEnvironment(await api.getConfig(id));
      void refreshSecrets();
    },
    [api, refreshSecrets, persisted, requireId, show, withUnlock],
  );
  const saveSchema = useCallback(
    async (name: string, content: JsonValue) => {
      const id = requireId();
      await persisted(() => api.saveSchema(id, name, content));
      setSchemas(await api.listSchemas(id));
    },
    [api, persisted, requireId],
  );
  const deleteSchema = useCallback(
    async (name: string) => {
      const id = requireId();
      await persisted(() => api.deleteSchema(id, name));
      setSchemas(await api.listSchemas(id));
    },
    [api, persisted, requireId],
  );
  const savePrompt = useCallback(
    async (name: string, text: string) => {
      const id = requireId();
      await persisted(() => api.savePrompt(id, name, text));
      setPrompts(await api.listPrompts(id));
    },
    [api, persisted, requireId],
  );
  const deletePrompt = useCallback(
    async (name: string) => {
      const id = requireId();
      await persisted(() => api.deletePrompt(id, name));
      setPrompts(await api.listPrompts(id));
    },
    [api, persisted, requireId],
  );
  const listProviderModels = useCallback((name: string) => withUnlock(() => api.listProviderModels(requireId(), name)), [api, requireId, withUnlock]);
  const loadSchema = useCallback(async (name: string) => api.getSchema(requireId(), name), [api, requireId]);
  const loadPrompt = useCallback(async (name: string) => (await api.getPrompt(requireId(), name)).text, [api, requireId]);

  const value = useMemo<EnvironmentValue>(
    () => ({
      hasPackage: packageId !== null,
      environment,
      schemas,
      prompts,
      profiles: environment ? Object.keys(environment.Profiles ?? {}) : [],
      loading,
      error,
      reload,
      saveEnvironment,
      loadSchema,
      saveSchema,
      deleteSchema,
      loadPrompt,
      savePrompt,
      deletePrompt,
      listProviderModels,
    }),
    [packageId, environment, schemas, prompts, loading, error, reload, saveEnvironment, loadSchema, saveSchema, deleteSchema, loadPrompt, savePrompt, deletePrompt, listProviderModels],
  );
  return <EnvironmentContext.Provider value={value}>{children}</EnvironmentContext.Provider>;
}

/**
 * Sustituye de qué paquete sale la configuración editable: el mismo editor sirve para otra fuente (una configuración de la
 * biblioteca). Quien lo use aporta el valor completo; lo que no aplica (schemas, prompts) va vacío y rechaza al escribir.
 */
export function EnvironmentSourceProvider({ value, children }: { value: EnvironmentValue; children: ReactNode }) {
  return <EnvironmentContext.Provider value={value}>{children}</EnvironmentContext.Provider>;
}

export function useEnvironment(): EnvironmentValue {
  const value = useContext(EnvironmentContext);
  if (!value) throw new Error('useEnvironment() necesita un <EnvironmentProvider> por encima.');
  return value;
}
