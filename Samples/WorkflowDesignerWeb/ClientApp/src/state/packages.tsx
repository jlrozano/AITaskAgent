// Paquetes de ejecución (especificación §4 y §10): la lista del workspace y el paquete abierto con su sesión de edición.
// Une la API con useWorkflow: abrir carga el documento, guardar lo envía a la copia de trabajo del servidor y empaqueta.
// Qué cuenta como «sin guardar»: el documento, la copia de trabajo (configuración, schemas, prompts) y los borradores
// del panel de configuración. Los diálogos que esperan una decisión (conflicto, recuperar, confiar) viven en `prompt`.
import { createContext, useCallback, useContext, useEffect, useMemo, useReducer, useRef, type ReactNode } from 'react';
import { ApiError, MAX_PACKAGE_BYTES } from '../api/client';
import type { PackageExportDto, RecoveryChoice, SecretsMode, TrustDto } from '../api/types';
import { useLeaveGuard } from '../shared/hooks/useLeaveGuard';
import { useToast } from '../shared/ui';
import { errorMessage, useApi } from './api';
import { useCatalog } from './catalog';
import { useSecrets } from './secrets';
import { initialPackagesState, isPackageDirty, isTrusted, packagesReducer, type OpenPackage, type PackagePrompt, type PackagesState } from './packagesReducer';
import type { PackageSummaryDto } from '../api/types';
import { useWorkflow } from './workflow';
import { emptyDocument } from './workflowReducer';

export type SaveOutcome = 'saved' | 'conflict';

export interface PackagesValue {
  list: PackageSummaryDto[];
  loading: boolean;
  /** Último error de la lista o de una operación. */
  error: string | null;
  saving: boolean;
  /** El paquete abierto (null = ninguno). */
  current: OpenPackage | null;
  /** Hay cambios sin guardar en documento, configuración, schemas o prompts. */
  dirty: boolean;
  /** Borradores del panel de configuración sin enviar a la copia de trabajo. */
  draftsDirty: boolean;
  /** La copia de trabajo difiere del zip por algo distinto del documento (véase `PackagesState`). */
  workingChanged: boolean;
  /** Decisión pendiente del usuario, si la hay. */
  prompt: PackagePrompt | null;
  refresh: () => Promise<void>;
  /**
   * Abre el paquete por su nombre. `false` si el usuario cancela la recuperación. Quien llame debe haber confirmado antes
   * descartar cambios. `fresh`: relee la lista antes (acaba de cambiar, p. ej. con un id nuevo).
   */
  open: (name: string, options?: { fresh?: boolean }) => Promise<boolean>;
  /** Paquete con ese nombre, abierto: vacío o, con `fromConfig`, con la configuración de la biblioteca. */
  create: (name: string, fromConfig?: string) => Promise<void>;
  /** Asigna un id nuevo a una copia con id duplicado (por nombre de fichero) y refresca la lista. */
  assignNewId: (name: string) => Promise<void>;
  /** Sube un zip y lo abre. */
  importZip: (file: Blob, name: string) => Promise<void>;
  /** Envía el documento a la copia de trabajo y empaqueta. `conflict`: el zip cambió por fuera (se abre el diálogo). */
  save: (options?: { force?: boolean }) => Promise<SaveOutcome>;
  saveAs: (name: string) => Promise<void>;
  rename: (name: string) => Promise<void>;
  /** Cierra el paquete descartando lo no guardado (quien llame ya ha confirmado). */
  close: () => Promise<void>;
  remove: () => Promise<void>;
  /** Descarta el diálogo en curso sin resolverlo (conflicto o confianza). */
  dismissPrompt: () => void;
  /** Cierra la copia, la vuelve a abrir desde el zip y descarta todo lo no guardado. */
  reload: () => Promise<void>;
  exportZip: (secrets: SecretsMode) => Promise<PackageExportDto>;
  /** `workflow.yaml` de la copia de trabajo (con el documento actual ya enviado). */
  exportYaml: () => Promise<{ fileName: string; yaml: string }>;
  /** Elige entre recuperar la copia huérfana y descartarla; `null` cancela la apertura. */
  resolveRecovery: (choice: RecoveryChoice | null) => void;
  /** Acepta (confía en lo mostrado, con su hash) o rechaza el diálogo de confianza. Con error, el diálogo sigue abierto. */
  resolveTrust: (accept: boolean) => Promise<void>;
  /**
   * `true` si se puede ejecutar: no hay nada que confirmar, ya se confió o el usuario acaba de confiar. `force`: el servidor
   * dijo que no (403) aunque la UI creyera que sí; `trust` es lo que trajo, para que el diálogo enseñe lo vigente.
   */
  ensureTrusted: (options?: { force?: boolean; trust?: TrustDto }) => Promise<boolean>;
  /** Anota que se escribió en la copia de trabajo (configuración, schema, prompt). */
  noteChange: () => void;
  /**
   * Ejecuta una escritura que el servidor aplica a la copia de trabajo y también al zip (workflow, configuración, schema o
   * prompt). Si el zip cambió por fuera (409) la escritura ya está en la copia de trabajo pero no en el zip: queda pendiente
   * y se abre el diálogo de conflicto, como al guardar el paquete. El error se relanza.
   */
  persisted: <T>(operation: () => Promise<T>) => Promise<T>;
  /** Vuelve a leer qué puede hacer la configuración y si se confía en ella (tras aplicar una configuración de la biblioteca). */
  refreshTrust: () => Promise<void>;
  /** Envía los borradores del panel de configuración a la copia de trabajo (`false` si no se pudo). Sin borradores, `true`. */
  flushDrafts: () => Promise<boolean>;
  /** El panel de configuración avisa de sus borradores sin enviar y de cómo enviarlos (`false` si no se pudo). */
  reportDrafts: (dirty: boolean, flush?: () => Promise<boolean>) => void;
}

const PackagesContext = createContext<PackagesValue | null>(null);
const noop = () => undefined;

function currentOf(state: PackagesState): OpenPackage {
  if (!state.current) throw new Error('Abre un paquete primero.');
  return state.current;
}
const UNSAVED_MESSAGE = 'Hay cambios sin guardar en el paquete. Si sales se perderán.';

export function PackagesProvider({ children }: { children: ReactNode }) {
  const api = useApi();
  const workflow = useWorkflow();
  const catalog = useCatalog();
  const { withUnlock, refresh: refreshSecrets } = useSecrets();
  const { show } = useToast();
  const [state, dispatch] = useReducer(packagesReducer, initialPackagesState);
  const stateRef = useRef(state);
  stateRef.current = state;
  // Lo último del editor: el guardado no debe enviar lo que había al pulsar el botón si hubo una edición después.
  const latest = useRef(workflow);
  latest.current = workflow;
  const flushDrafts = useRef<(() => Promise<boolean>) | null>(null);
  const recoveryResolver = useRef<((choice: RecoveryChoice | null) => void) | null>(null);
  const trustResolver = useRef<((trusted: boolean) => void) | null>(null);

  // Cargar un documento necesita el catálogo (posiciones de los contenedores): abrir espera a que esté.
  const catalogLoading = useRef(catalog.loading);
  catalogLoading.current = catalog.loading;
  const catalogWaiters = useRef<(() => void)[]>([]);
  useEffect(() => {
    if (catalog.loading) return;
    const waiting = catalogWaiters.current;
    catalogWaiters.current = [];
    waiting.forEach((resume) => resume());
  }, [catalog.loading]);
  const catalogReady = useCallback(() => (catalogLoading.current ? new Promise<void>((resume) => catalogWaiters.current.push(resume)) : Promise.resolve()), []);

  const dirty = isPackageDirty(state, workflow.dirty);
  useLeaveGuard(dirty ? UNSAVED_MESSAGE : null, { navigation: false });

  const refresh = useCallback(async () => {
    try {
      dispatch({ type: 'listLoaded', list: await api.listPackages() });
    } catch (e) {
      dispatch({ type: 'listFailed', error: errorMessage(e) });
    }
  }, [api]);

  useEffect(() => {
    void refresh();
  }, [refresh]);

  const askRecovery = useCallback(
    (id: string, name: string) =>
      new Promise<RecoveryChoice | null>((resolve) => {
        recoveryResolver.current = resolve;
        dispatch({ type: 'prompt', prompt: { kind: 'recovery', id, name } });
      }),
    [],
  );

  const resolveRecovery = useCallback((choice: RecoveryChoice | null) => {
    dispatch({ type: 'prompt', prompt: null });
    recoveryResolver.current?.(choice);
    recoveryResolver.current = null;
  }, []);

  const open = useCallback(
    async (name: string, options: { fresh?: boolean } = {}): Promise<boolean> => {
      let entry = options.fresh ? undefined : stateRef.current.list.find((p) => p.name === name);
      if (!entry) {
        const fresh = await api.listPackages();
        dispatch({ type: 'listLoaded', list: fresh });
        entry = fresh.find((p) => p.name === name);
      }
      if (!entry) throw new Error(`No existe el paquete «${name}».`);
      const id = entry.id;
      if (!id) throw new Error(`«${name}» no es un paquete válido${entry.problems?.length ? `: ${entry.problems.join('; ')}` : ''}.`);

      let result = await api.openPackage(id);
      if (result.recoverable) {
        const choice = await askRecovery(id, name);
        if (choice === null) return false;
        result = await api.openPackage(id, { recovery: choice });
      }
      if (!result.editId) throw new Error('El servidor no devolvió la sesión de edición del paquete.');
      const file = await api.getWorkflow(id);
      // Sin la confianza en la respuesta de abrir se pide aparte; si tampoco hay, no se pregunta (el servidor decidirá).
      const trust = result.trust ?? (await api.getTrust(id).catch(() => null));

      // El paquete anterior se cierra una vez abierto el nuevo: si abrir falla, no se pierde el que había.
      const previous = stateRef.current.current;
      if (previous && previous.id !== id) await api.closePackage(previous.id, true).catch(noop);

      await catalogReady();
      latest.current.actions.load(file.document, file.layout, { fileName: name });
      dispatch({
        type: 'opened',
        pkg: { id, name, editId: result.editId, readOnly: result.readOnly, ...(result.lockedBy ? { lockedBy: result.lockedBy } : {}), trust },
        changed: result.recovered === true || result.dirty === true,
      });
      void refresh();
      return true;
    },
    [api, askRecovery, catalogReady, refresh],
  );

  const persisted = useCallback(async <T,>(operation: () => Promise<T>): Promise<T> => {
    try {
      return await operation();
    } catch (e) {
      if (e instanceof ApiError && e.status === 409 && e.body.conflict) {
        dispatch({ type: 'touched' });
        dispatch({ type: 'prompt', prompt: { kind: 'conflict', reason: e.body.conflict, savedAt: e.body.savedAt } });
      }
      throw e;
    }
  }, []);

  /** Envía el documento a la copia de trabajo si tiene cambios (con lo último del editor). */
  const syncDocument = useCallback(
    async (id: string) => {
      const { document, layout, dirty: documentDirty, actions } = latest.current;
      if (!documentDirty) return;
      // El servidor escribe la copia de trabajo y el zip (solo workflow.yaml y layout.json). Con un 409 la copia ya lo tiene:
      // deja de ser un cambio del lienzo y pasa a pendiente de guardar (`persisted` lo anota y abre el conflicto).
      try {
        await persisted(() => api.saveWorkflow(id, { document, layout }));
      } catch (e) {
        if (e instanceof ApiError && e.status === 409 && e.body.conflict) actions.markSaved();
        throw e;
      }
      actions.markSaved();
    },
    [api, persisted],
  );

  /** Envía los borradores del panel de configuración. Lanza si no se pudo (no se empaqueta a medias). */
  const settleDrafts = useCallback(async () => {
    if (!stateRef.current.draftsDirty || !flushDrafts.current) return;
    if (!(await flushDrafts.current())) throw new Error('Corrige y guarda antes los cambios de la configuración.');
  }, []);

  const save = useCallback(
    async (options: { force?: boolean } = {}): Promise<SaveOutcome> => {
      const current = currentOf(stateRef.current);
      if (current.readOnly) throw new Error('El paquete está abierto en solo lectura: lo tiene abierto otro proceso.');
      await settleDrafts();
      dispatch({ type: 'saving', saving: true });
      try {
        try {
          await syncDocument(current.id);
        } catch (e) {
          if (e instanceof ApiError && e.status === 409 && e.body.conflict) return 'conflict';
          throw e;
        }
        try {
          const result = await withUnlock(() => api.savePackage(current.id, options.force ? { force: true } : {}));
          // Recifrado, «sin contraseña maestra»…: lo que el servidor avisa de lo que acaba de guardar.
          for (const warning of result.warnings) show(warning, 'warning');
        } catch (e) {
          if (e instanceof ApiError && e.status === 409 && e.body.conflict) {
            dispatch({ type: 'prompt', prompt: { kind: 'conflict', reason: e.body.conflict, savedAt: e.body.savedAt } });
            return 'conflict';
          }
          throw e;
        }
        dispatch({ type: 'saved' });
        await refresh();
        void refreshSecrets();
        return 'saved';
      } finally {
        dispatch({ type: 'saving', saving: false });
      }
    },
    [api, refresh, refreshSecrets, settleDrafts, show, syncDocument, withUnlock],
  );

  const saveAs = useCallback(
    async (name: string) => {
      const current = currentOf(stateRef.current);
      await settleDrafts();
      dispatch({ type: 'saving', saving: true });
      try {
        await syncDocument(current.id);
        const created = await withUnlock(() => api.saveAsPackage(current.id, name));
        latest.current.actions.markSaved(created.name);
        dispatch({ type: 'savedAs', id: created.id ?? current.id, name: created.name });
        await refresh();
      } finally {
        dispatch({ type: 'saving', saving: false });
      }
    },
    [api, refresh, settleDrafts, syncDocument, withUnlock],
  );

  const rename = useCallback(
    async (name: string) => {
      const current = currentOf(stateRef.current);
      await api.renamePackage(current.id, name);
      latest.current.actions.renameFile(name);
      dispatch({ type: 'renamed', name });
      await refresh();
    },
    [api, refresh],
  );

  /** Deja el editor sin paquete (tras cerrar o borrar). */
  const leave = useCallback(() => {
    latest.current.actions.load(emptyDocument(), null, { fileName: null });
    dispatch({ type: 'closed' });
  }, []);

  const close = useCallback(async () => {
    const current = currentOf(stateRef.current);
    await api.closePackage(current.id, true);
    leave();
    await refresh();
  }, [api, leave, refresh]);

  const remove = useCallback(async () => {
    const current = currentOf(stateRef.current);
    await api.deletePackage(current.id);
    leave();
    await refresh();
  }, [api, leave, refresh]);

  const reload = useCallback(async () => {
    const current = currentOf(stateRef.current);
    await api.closePackage(current.id, true);
    dispatch({ type: 'closed' });
    await refresh();
    await open(current.name);
  }, [api, open, refresh]);

  const create = useCallback(
    async (name: string, fromConfig?: string) => {
      await api.createPackage(fromConfig ? { name, fromConfig } : { name });
      await refresh();
      await open(name);
    },
    [api, open, refresh],
  );

  const assignNewId = useCallback(
    async (name: string) => {
      await api.assignNewPackageId(name);
      await refresh();
    },
    [api, refresh],
  );

  const importZip = useCallback(
    async (file: Blob, name: string) => {
      if (file.size > MAX_PACKAGE_BYTES) throw new Error('El zip supera el límite de 20 MiB.');
      const created = await api.importPackage(file, name);
      await refresh();
      await open(created.name);
    },
    [api, open, refresh],
  );

  const exportZip = useCallback((secrets: SecretsMode) => api.exportPackage(currentOf(stateRef.current).id, secrets), [api]);

  const exportYaml = useCallback(async () => {
    const current = currentOf(stateRef.current);
    await syncDocument(current.id);
    return { fileName: `${current.name}.yaml`, yaml: await api.getPackageYaml(current.id) };
  }, [api, syncDocument]);

  const ensureTrusted = useCallback(async (options: { force?: boolean; trust?: TrustDto } = {}): Promise<boolean> => {
    const current = stateRef.current.current;
    if (!current) return true;
    if (options.trust) dispatch({ type: 'trust', trust: options.trust });
    if (isTrusted(options.trust ? { trust: options.trust } : current) && !options.force) return true;
    trustResolver.current?.(false);
    return new Promise<boolean>((resolve) => {
      trustResolver.current = resolve;
      dispatch({ type: 'prompt', prompt: { kind: 'trust' } });
    });
  }, []);

  const resolveTrust = useCallback(
    async (accept: boolean) => {
      const current = stateRef.current.current;
      if (accept && current) {
        try {
          // Con el documento del editor: las órdenes que se confirman son las de lo que está en pantalla (guardado o no), no las de la copia de trabajo.
          dispatch({ type: 'trust', trust: await api.trustPackage(current.id, current.trust?.hash, latest.current.document) });
        } catch (e) {
          // 409: la configuración cambió desde que se mostró; el diálogo sigue abierto con lo vigente.
          if (e instanceof ApiError && e.code === 'trust_stale') {
            if (e.body.trust) dispatch({ type: 'trust', trust: e.body.trust });
            throw new Error('La configuración del paquete ha cambiado: revisa lo nuevo y confirma de nuevo.');
          }
          throw e;
        }
      } else {
        dispatch({ type: 'prompt', prompt: null });
      }
      trustResolver.current?.(accept);
      trustResolver.current = null;
    },
    [api],
  );

  const dismissPrompt = useCallback(() => {
    const prompt = stateRef.current.prompt;
    if (prompt?.kind === 'trust') {
      trustResolver.current?.(false);
      trustResolver.current = null;
    }
    if (prompt?.kind === 'recovery') {
      recoveryResolver.current?.(null);
      recoveryResolver.current = null;
    }
    dispatch({ type: 'prompt', prompt: null });
  }, []);

  const noteChange = useCallback(() => dispatch({ type: 'touched' }), []);
  const refreshTrust = useCallback(async () => {
    const current = stateRef.current.current;
    if (!current) return;
    // Sin respuesta, se deja lo que había: el servidor decidirá al ejecutar (403 `untrusted_package`).
    const trust = await api.getTrust(current.id).catch(() => null);
    if (trust) dispatch({ type: 'trust', trust });
  }, [api]);
  const sendDrafts = useCallback(async (): Promise<boolean> => {
    try {
      await settleDrafts();
      return true;
    } catch {
      return false;
    }
  }, [settleDrafts]);
  const reportDrafts = useCallback((draftsDirty: boolean, flush?: () => Promise<boolean>) => {
    flushDrafts.current = flush ?? null;
    dispatch({ type: 'draftsDirty', dirty: draftsDirty });
  }, []);

  const value = useMemo<PackagesValue>(
    () => ({
      list: state.list,
      loading: state.loading,
      error: state.error,
      saving: state.saving,
      current: state.current,
      dirty,
      draftsDirty: state.draftsDirty,
      workingChanged: state.workingChanged,
      prompt: state.prompt,
      refresh,
      open,
      create,
      assignNewId,
      importZip,
      save,
      saveAs,
      rename,
      close,
      remove,
      dismissPrompt,
      reload,
      exportZip,
      exportYaml,
      resolveRecovery,
      resolveTrust,
      ensureTrusted,
      noteChange,
      persisted,
      refreshTrust,
      flushDrafts: sendDrafts,
      reportDrafts,
    }),
    [state, dirty, refresh, open, create, assignNewId, importZip, save, saveAs, rename, close, remove, dismissPrompt, reload, exportZip, exportYaml, resolveRecovery, resolveTrust, ensureTrusted, noteChange, persisted, refreshTrust, sendDrafts, reportDrafts],
  );
  return <PackagesContext.Provider value={value}>{children}</PackagesContext.Provider>;
}

/** Como `usePackages`, pero null sin proveedor. */
export function usePackagesOptional(): PackagesValue | null {
  return useContext(PackagesContext);
}

export function usePackages(): PackagesValue {
  const value = useContext(PackagesContext);
  if (!value) throw new Error('usePackages() necesita un <PackagesProvider> por encima.');
  return value;
}
