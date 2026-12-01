// Workspace simulado (architecture §13.5): el abierto, los recientes y las mismas validaciones y 409 que el backend. No toca disco:
// una carpeta «existe» si es un workspace conocido (`known`) o se ha creado con `create`.
import { ApiError } from './client';
import type { OpenWorkspaceRequest, RecentWorkspaceDto, WorkspaceInfoDto } from './types';

export const MOCK_DEFAULT_WORKSPACE = 'C:\\Users\\mock\\WorkflowDesigner\\workspaces\\default';

export interface MockWorkspaceOptions {
  /** Workspace abierto al arrancar. Por defecto, la ubicación por defecto. */
  workspace?: string;
  /** Otros workspaces que ya existen (se pueden abrir sin `create`) y salen en los recientes. */
  otherWorkspaces?: string[];
  /** Carpetas que son (o están dentro de) un repositorio git: un workspace dentro de ellas lo avisa. */
  gitRoots?: string[];
  /** El workspace de arranque no es el de ejemplo (tiene paquetes propios). */
  customContents?: boolean;
}

/** Lo que el workspace necesita saber del resto del mock para decidir si puede cambiar. */
export interface MockWorkspaceHooks {
  hasRunningRun(): boolean;
  unsavedPackages(): { id: string; name: string }[];
  /** Cierra las sesiones de edición y deja el mock con los datos del workspace nuevo. */
  switchedTo(path: string, created: boolean): void;
}

const MAX_RECENT = 10;

function fail(status: number, code: string, message: string, extra: object = {}): never {
  throw new ApiError(status, message, [], { error: message, code, ...extra });
}

const normalize = (path: string) => path.replace(/[\\/]+$/, '').replaceAll('/', '\\').toLowerCase();
const nameOf = (path: string) => path.replace(/[\\/]+$/, '').split(/[\\/]/).pop() || path;
const isAbsolute = (path: string) => /^[A-Za-z]:[\\/]/.test(path) || path.startsWith('\\\\') || path.startsWith('/');
const isRoot = (path: string) => /^[A-Za-z]:[\\/]*$/.test(path) || path === '/';
const isInside = (path: string, parent: string) => normalize(path).startsWith(`${normalize(parent)}\\`);

export function createMockWorkspace(options: MockWorkspaceOptions = {}) {
  let current = options.workspace ?? MOCK_DEFAULT_WORKSPACE;
  let source: WorkspaceInfoDto['source'] = options.workspace ? 'explicit' : 'default';
  let sample = !options.customContents;
  const known = new Set([current, ...(options.otherWorkspaces ?? [])].map(normalize));
  let recent = [...(options.workspace ? [] : [current]), ...(options.otherWorkspaces ?? [])];
  const gitRoots = options.gitRoots ?? [];

  const exists = (path: string) => known.has(normalize(path));
  const gitOf = (path: string) => gitRoots.find((root) => normalize(path) === normalize(root) || isInside(path, root));

  function info(): WorkspaceInfoDto {
    const git = gitOf(current);
    return {
      path: current,
      name: nameOf(current),
      isDefault: normalize(current) === normalize(MOCK_DEFAULT_WORKSPACE),
      isSample: sample,
      source,
      ...(git ? { gitRepository: git } : {}),
      dataDirectory: `${current}\\data`,
      defaultPath: MOCK_DEFAULT_WORKSPACE,
      recent: recent.map((path): RecentWorkspaceDto => ({ path, name: nameOf(path), exists: exists(path), current: normalize(path) === normalize(current) })),
    };
  }

  function validate(request: OpenWorkspaceRequest): string {
    const path = request.path?.trim() ?? '';
    if (path === '') fail(400, 'invalid_path', 'Hace falta la ruta de un workspace.');
    if (!isAbsolute(path)) fail(400, 'invalid_path', 'La ruta debe ser absoluta (por ejemplo C:\\Users\\yo\\WorkflowDesigner\\workspaces\\mio).');
    if (isRoot(path)) fail(400, 'invalid_path', 'La raíz de una unidad no puede ser un workspace.');
    if (normalize(path) !== normalize(current)) {
      if (isInside(path, current)) fail(400, 'nested_workspace', 'La ruta está dentro del workspace abierto: un workspace no puede vivir dentro de otro.');
      if (isInside(current, path)) fail(400, 'nested_workspace', 'La ruta contiene el workspace abierto: un workspace no puede contener a otro.');
    }
    if (request.create) {
      if (exists(path)) fail(400, 'not_empty', 'La carpeta no está vacía: elige una nueva o vacía para crear un workspace, o ábrela si ya es uno.');
      return path;
    }
    if (!exists(path)) fail(400, 'not_a_workspace', 'La carpeta no existe o no parece un workspace (sin workflows, library ni data): usa «Crear aquí» para hacer uno.');
    return path;
  }

  return {
    info,
    open(request: OpenWorkspaceRequest, hooks: MockWorkspaceHooks): WorkspaceInfoDto {
      const path = validate(request);
      const same = normalize(path) === normalize(current);
      if (!same) {
        if (hooks.hasRunningRun()) fail(409, 'runs_active', 'Hay una ejecución en curso: espera a que termine o cancélala antes de abrir otro workspace.');
        const unsaved = hooks.unsavedPackages();
        if (unsaved.length > 0 && !request.discard) {
          fail(409, 'unsaved_changes', 'Hay paquetes abiertos con cambios sin guardar: guárdalos o confirma descartarlos antes de abrir otro workspace.', { packages: unsaved });
        }
      }
      if (!same) {
        known.add(normalize(path));
        hooks.switchedTo(path, request.create === true);
        sample = request.create === true || normalize(path) === normalize(MOCK_DEFAULT_WORKSPACE);
      }
      current = path.replace(/[\\/]+$/, '');
      source = 'opened';
      recent = [current, ...recent.filter((p) => normalize(p) !== normalize(current))].slice(0, MAX_RECENT);
      return info();
    },
  };
}
