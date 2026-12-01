// Estado de los paquetes: la lista del workspace, el paquete abierto (sesión de edición en el servidor) y qué diálogo
// espera una decisión. Puro: las llamadas a la API las hace `packages.tsx` y aquí solo llegan sus resultados.
import type { PackageSummaryDto, TrustDto } from '../api/types';

/** El paquete que se está editando. `id` es el de `manifest.id`; `editId`, el de la copia de trabajo del servidor. */
export interface OpenPackage {
  id: string;
  name: string;
  editId: string;
  /** Otro proceso lo tiene abierto: las escrituras darían 423. */
  readOnly: boolean;
  /** Quién lo tiene abierto, si es de solo lectura. */
  lockedBy?: string;
  /** Qué puede hacer su configuración y si se confía en ella (§8). null = el servidor no lo dijo. */
  trust: TrustDto | null;
}

/** Se puede ejecutar sin preguntar: no hay nada que confirmar o ya se confirmó. Sin información de confianza, sí. */
export function isTrusted(pkg: Pick<OpenPackage, 'trust'>): boolean {
  return pkg.trust === null || pkg.trust.trusted || !pkg.trust.required;
}

/** Decisión pendiente del usuario. */
export type PackagePrompt =
  /** Guardar dio 409: el zip cambió por fuera. */
  | { kind: 'conflict'; reason: 'modified' | 'deleted'; savedAt?: string }
  /** Hay una copia de trabajo huérfana con cambios sin guardar. */
  | { kind: 'recovery'; id: string; name: string }
  /** Primera ejecución de un paquete ajeno. */
  | { kind: 'trust' };

export interface PackagesState {
  list: PackageSummaryDto[];
  loading: boolean;
  error: string | null;
  saving: boolean;
  current: OpenPackage | null;
  /**
   * La copia de trabajo del servidor ya difiere del zip por algo que no es el documento en edición: el documento
   * enviado al guardarlo, la configuración, un schema o un prompt (cada escritura se aplica en el acto a la copia).
   */
  workingChanged: boolean;
  /** Borradores sin enviar del panel de configuración (schemas, prompts, proveedores…). */
  draftsDirty: boolean;
  prompt: PackagePrompt | null;
}

export type PackagesAction =
  | { type: 'listLoading' }
  | { type: 'listLoaded'; list: PackageSummaryDto[] }
  | { type: 'listFailed'; error: string }
  | { type: 'setError'; error: string | null }
  | { type: 'saving'; saving: boolean }
  /** `changed`: la copia abierta ya traía cambios sin guardar (recuperada, o sesión viva tras recargar). */
  | { type: 'opened'; pkg: OpenPackage; changed: boolean }
  | { type: 'closed' }
  | { type: 'saved' }
  | { type: 'savedAs'; id: string; name: string }
  | { type: 'renamed'; name: string }
  /** La confianza cambió (el usuario confió, o el servidor trajo una configuración nueva). */
  | { type: 'trust'; trust: TrustDto }
  /** Alguien escribió en la copia de trabajo (configuración, schema, prompt, documento). */
  | { type: 'touched' }
  | { type: 'draftsDirty'; dirty: boolean }
  | { type: 'prompt'; prompt: PackagePrompt | null };

export const initialPackagesState: PackagesState = {
  list: [],
  loading: true,
  error: null,
  saving: false,
  current: null,
  workingChanged: false,
  draftsDirty: false,
  prompt: null,
};

export function packagesReducer(state: PackagesState, action: PackagesAction): PackagesState {
  switch (action.type) {
    case 'listLoading':
      return { ...state, loading: true };
    case 'listLoaded':
      return { ...state, list: action.list, loading: false, error: null };
    case 'listFailed':
      return { ...state, loading: false, error: action.error };
    case 'setError':
      return { ...state, error: action.error };
    case 'saving':
      return state.saving === action.saving ? state : { ...state, saving: action.saving };
    case 'opened':
      return { ...state, current: action.pkg, workingChanged: action.changed, draftsDirty: false, prompt: null, error: null };
    case 'closed':
      return { ...state, current: null, workingChanged: false, draftsDirty: false, prompt: null };
    case 'saved':
      return { ...state, workingChanged: false, prompt: null };
    case 'savedAs':
      return state.current ? { ...state, current: { ...state.current, id: action.id, name: action.name }, workingChanged: false, prompt: null } : state;
    case 'renamed':
      return state.current ? { ...state, current: { ...state.current, name: action.name } } : state;
    case 'trust': {
      if (!state.current) return state;
      const current = { ...state.current, trust: action.trust };
      return { ...state, current, prompt: state.prompt?.kind === 'trust' && isTrusted(current) ? null : state.prompt };
    }
    case 'touched':
      return state.workingChanged ? state : { ...state, workingChanged: true };
    case 'draftsDirty':
      return state.draftsDirty === action.dirty ? state : { ...state, draftsDirty: action.dirty };
    case 'prompt':
      return { ...state, prompt: action.prompt };
  }
}

/**
 * ¿Hay cambios sin guardar en el zip? Cuenta el documento (que solo llega a la copia de trabajo al guardar), la copia
 * de trabajo y los borradores del panel de configuración. Sin paquete abierto, solo el documento: no hay dónde guardar,
 * pero tampoco debe perderse en silencio.
 */
export function isPackageDirty(state: Pick<PackagesState, 'current' | 'workingChanged' | 'draftsDirty'>, documentDirty: boolean): boolean {
  if (!state.current) return documentDirty;
  return documentDirty || state.workingChanged || state.draftsDirty;
}

/** Nombre del paquete con el marcador `●` de «sin guardar» (título de la cabecera). */
export function packageTitle(name: string | null, dirty: boolean): string {
  if (name === null) return 'Sin abrir';
  return dirty ? `${name} ●` : name;
}
