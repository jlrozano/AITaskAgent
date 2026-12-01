// Reglas y textos de los plugins (architecture.md §25): validación de id y versión como la del servidor (`NugetRequirement.Problem`), los
// códigos del cargador en español y la selección de `.nupkg` para subir. El servidor sigue siendo la autoridad: esto solo evita viajes con
// peticiones que ya se sabe que fallan.
import { ApiError } from '../../api/client';
import type { PluginDto, PluginHookDto, PluginMessageDto, PluginOrigin, PluginProblemDto, PluginScope, PluginState, TrustRequestDto, InstallPluginRequest } from '../../api/types';

const ID_PATTERN = /^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$/;

/** Motivo por el que el id no vale, o null. Vacío no es un error mientras se escribe (`allowEmpty`). */
export function validatePluginId(id: string, allowEmpty = false): string | null {
  const value = id.trim();
  if (value === '') return allowEmpty ? null : 'Escribe el id del paquete NuGet.';
  if (!ID_PATTERN.test(value)) return `«${value}» no es un id de NuGet válido: letras, números, «.», «_» y «-», empezando por letra o número (máx. 128).`;
  return null;
}

/** Motivo por el que la versión no vale (exacta o rango, nunca flotante), o null. */
export function validatePluginVersion(version: string, allowEmpty = false): string | null {
  const value = version.trim();
  if (value === '') return allowEmpty ? null : 'Hace falta una versión: exacta (1.2.0) o un rango ([1.0,2.0)); nunca flotante.';
  if (value.includes('*')) return `La versión «${value}» es flotante: escribe una versión exacta o un rango, sin comodines.`;
  return null;
}

export const ORIGIN_TEXT: Record<PluginOrigin, string> = { nuget: 'NuGet', folder: 'Carpeta' };

export const STATE_TEXT: Record<PluginState, string> = {
  loaded: 'Cargado',
  'pending-trust': 'Pendiente de confianza',
  error: 'Error',
  'restart-required': 'Reinicio necesario',
};

export const SCOPE_TEXT: Record<PluginScope, string> = {
  explicit: 'indicada en la configuración (WorkflowDesigner:PluginDirectories, --plugins)',
  workspace: 'carpeta «plugins» del workspace',
  install: 'carpeta «plugins» junto al ejecutable del backend',
};

/** La clase de insignia de cada estado: ok, aviso o error. */
export const STATE_TONE: Record<PluginState, 'ok' | 'warn' | 'error'> = { loaded: 'ok', 'pending-trust': 'warn', error: 'error', 'restart-required': 'warn' };

const PROBLEM_TEXT: Record<string, string> = {
  'invalid-package': 'El id o la versión no son válidos',
  'invalid-plugin': 'La carpeta o el manifiesto del plugin no valen',
  'nuget-not-found': 'Un paquete (el plugin o una de sus dependencias, nombrado abajo) no está en ningún origen: configura un origen NuGet que lo tenga o sube también ese .nupkg',
  'nuget-offline': 'Sin orígenes configurados: solo se instala lo que ya esté en el repositorio local o en la caché',
  'nuget-conflict': 'Las dependencias piden versiones incompatibles entre sí',
  'nuget-not-restored': 'El paquete no está restaurado en la caché',
  'nuget-hash-mismatch': 'El hash del paquete descargado no es el del bloqueo: no se instala',
  'nuget-failed': 'Falló la restauración del paquete',
  'nuget-too-large': 'El paquete supera el tope de tamaño al extraerse: no se instala',
  'hash-mismatch': 'El .nupkg de la caché no coincide con el hash del bloqueo',
  'content-mismatch': 'Un fichero extraído no es idéntico al de su .nupkg',
  'lock-missing': 'Falta el bloqueo (nuget.lock.json) del paquete',
  'no-assemblies': 'El plugin no trae ensamblados que cargar',
  'load-failed': 'No se pudo cargar un ensamblado',
  'type-load-failed': 'Algunos tipos del plugin no se pudieron cargar',
  'restart-required': 'Hace falta reiniciar el backend para que surta efecto',
  removed: 'Quitado',
  'not-approved': 'No se aprobó la instalación',
  'not-loaded': 'Está registrado, pero este proceso no lo cargó',
  'store-corrupt': 'El registro de plugins estaba dañado (se guardó una copia al lado)',
  collision: 'Choca con otro dueño de un paso, hook o tipo de respuesta: no se carga entero',
  'duplicate-id': 'Ya hay un plugin con ese id (de otro origen)',
  'id-mismatch': 'El id del manifiesto no es el esperado',
  'contract-too-new': 'El plugin pide un contrato más nuevo que el que entiende este backend',
  'multiple-configurations': 'Declara más de una clase de configuración',
  'multiple-extensions': 'Trae varias IExtension y plugin.json no dice cuál es el punto de entrada',
  'extension-not-found': 'plugin.json nombra una IExtension que no existe',
  'invalid-extension': 'Su IExtension no se puede crear (no es pública o le falta el constructor sin parámetros)',
  'extension-failed': 'Su IExtension falló al crearse o al registrar: no se carga nada',
  'info-mismatch': 'Info() no coincide con lo que registró Register (se usa el registro real)',
  'info-failed': 'Info() falló: se toma como vacía',
  'ignored-extension': 'Otra IExtension que no se puede crear se ignora',
  'legacy-manifest': 'Usa extension.json: renómbralo a plugin.json',
  'invalid-hook': 'Un hook o validador no válido se ignoró',
  'invalid-response-type': 'Un tipo de respuesta no válido se ignoró',
  'invalid-contribution': 'Una aportación no válida se ignoró',
  'step-describe-failed': 'No se pudo describir un paso del catálogo',
  'script-object': 'Problema con un objeto de script',
  'script-library': 'Problema con una librería JS',
  tool_ambiguous: 'Una tool del plugin tiene el nombre de una de FileTools o MCP',
};

/** El código del cargador en español; un `nuget-*` desconocido o un código nuevo se muestran tal cual. */
export function describeProblemCode(code: string): string {
  return PROBLEM_TEXT[code] ?? (code.startsWith('nuget-') ? `Error de NuGet (${code})` : code);
}

const SKIP_TEXT: Record<string, string> = {
  'not-concrete': 'no es una clase concreta (es abstracta o una interfaz)',
  generic: 'es una clase genérica',
  'not-public': 'no es público',
  'type-load-failed': 'no se pudo cargar',
  rejected: 'el cargador lo rechazó',
};

export function describeSkipReason(reason: string): string {
  return SKIP_TEXT[reason] ?? reason;
}

const KIND_TEXT: Record<string, string> = {
  install: 'Instalación nueva.',
  update: 'Actualización de un plugin ya instalado: la versión nueva se carga al reiniciar el backend.',
  changed: 'El contenido cambió desde que se aprobó: hay que volver a confiar en él.',
};

export const describeTrustKind = (kind: string): string => KIND_TEXT[kind] ?? kind;

const HOOK_TEXT: Record<PluginHookDto['kind'], string> = { hook: 'Hook', validator: 'Validador de paso', resultValidator: 'Validador de resultado' };

/** El tipo de hook en español; acepta el de `PluginDto.hooks` y el de `contributions.hooks` (`Hook`, `StepValidator`, `ResultValidator`). */
export function describeHookKind(kind: string): string {
  const normal = kind.toLowerCase();
  if (normal === 'hook') return HOOK_TEXT.hook;
  if (normal === 'validator' || normal === 'stepvalidator') return HOOK_TEXT.validator;
  if (normal === 'resultvalidator') return HOOK_TEXT.resultValidator;
  return kind;
}

/** Un hash `sha512-…` recortado para las listas (el diálogo de confianza lo muestra entero). */
export function shortHash(hash: string): string {
  const [algorithm, value] = hash.includes('-') ? [hash.slice(0, hash.indexOf('-')), hash.slice(hash.indexOf('-') + 1)] : ['', hash];
  return `${algorithm ? `${algorithm}-` : ''}${value.slice(0, 12)}…`;
}

/** Un problema de la lista del servidor como línea de aviso. */
export function problemLine(problem: PluginProblemDto | PluginMessageDto): string {
  const owner = 'id' in problem && problem.id ? `${problem.id}${problem.version ? ` ${problem.version}` : ''}: ` : '';
  return `${owner}${describeProblemCode(problem.code)}${problem.message ? ` — ${problem.message}` : ''}`;
}

/** Los pendientes y los que fallan primero (piden algo al usuario), luego el resto; dentro de cada grupo, por id. */
export function sortPlugins(plugins: PluginDto[]): PluginDto[] {
  const rank = (p: PluginDto) => (p.state === 'loaded' ? 2 : p.state === 'restart-required' ? 1 : 0);
  return [...plugins].sort((a, b) => rank(a) - rank(b) || a.id.localeCompare(b.id));
}

/** La petición pendiente que corresponde a un plugin de la lista (mismo origen y mismo id/versión, o la misma carpeta). */
export function pendingFor(plugin: PluginDto, pending: TrustRequestDto[]): TrustRequestDto | undefined {
  return pending.find((p) =>
    plugin.origin === 'folder' ? p.origin === 'folder' && p.folder === plugin.folder : p.origin === 'nuget' && p.id.toLowerCase() === plugin.id.toLowerCase() && p.version === plugin.version,
  );
}

/** El segundo paso de la instalación: se aprueba exactamente lo que se enseñó (hash y, en NuGet, el de toda su cadena). */
export function approvalRequest(pending: TrustRequestDto): InstallPluginRequest {
  return pending.origin === 'folder'
    ? { origin: 'folder', folder: pending.folder ?? undefined, id: pending.id, approvedSha512: pending.sha512 }
    : { origin: 'nuget', id: pending.id, version: pending.version, approvedSha512: pending.sha512, approvedClosure: pending.closure };
}

/** Si el plugin está cargado ahora en el proceso (para saber si sus pasos y tools existen). */
export const isLive = (plugin: PluginDto): boolean => plugin.state === 'loaded' || plugin.state === 'restart-required';

// --- Subir `.nupkg` (spec §5) ---------------------------------------------------------------------------------------

/** Tope de ficheros de una importación de carpeta (el mismo que el del servidor). */
export const MAX_NUPKG_FILES = 200;

export const isNupkg = (file: { name: string }): boolean => /\.nupkg$/i.test(file.name);

export interface NupkgSelection {
  files: File[];
  /** Ficheros de la carpeta que no son `.nupkg` (se ignoran). */
  ignored: number;
  /** Más de `MAX_NUPKG_FILES`: no se sube ninguno (subir la mitad dejaría dependencias sueltas). */
  tooMany: boolean;
}

/** Los `.nupkg` de una selección (de archivos o de una carpeta), por nombre; con tope. */
export function pickNupkgs(files: File[]): NupkgSelection {
  const picked = files.filter(isNupkg).sort((a, b) => a.name.localeCompare(b.name));
  return { files: picked, ignored: files.length - picked.length, tooMany: picked.length > MAX_NUPKG_FILES };
}

/** El motivo de un fallo de subida, en español (el servidor responde 400 `invalid_nupkg`, 409 `package_conflict`, 413 o 415). */
export function uploadErrorText(error: unknown): string {
  if (error instanceof ApiError) {
    if (error.code === 'invalid_nupkg') return `No es un .nupkg válido: ${error.message}`;
    if (error.code === 'package_conflict') return 'El repositorio ya tiene ese id y versión con otro contenido; reemplazar una versión no se soporta (quítala del repositorio primero).';
    if (error.status === 413 || error.code === 'too_large') return 'El archivo supera el tope de tamaño (100 MiB).';
    if (error.status === 415) return 'El servidor no aceptó el tipo del cuerpo de la petición.';
    return error.message;
  }
  return error instanceof Error ? error.message : String(error);
}
