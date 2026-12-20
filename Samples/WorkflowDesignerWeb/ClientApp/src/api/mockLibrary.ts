// Biblioteca simulada (especificación §6): configuraciones del workspace con sus operaciones (guardar desde un paquete con o
// sin claves, editar, aplicar reemplazando o combinando, renombrar, importar y exportar). Sin vínculo con los paquetes: todo
// es por copia. Las plantillas (P3b) no existen aquí todavía.
import { isValidResourceName } from '../domain/ids';
import { ApiError } from './client';
import { API_KEY_SENTINEL, mockEnvironment } from './mockData';
import { configHasSecrets, stripConfig, storeConfig } from './mockConfig';
import type { PackageContent } from './mockPackages';
import type { ApplyConfigResultDto, ApplyMode, ConfigSectionDto, CreateLibraryConfigRequest, EnvironmentDto, LibraryItemDto, LibraryKind, PackageExportDto, SecretsMode } from './types';

const clone = <T>(value: T): T => structuredClone(value);

/** Un error con el `code` que el servidor pondría. */
function failure(status: number, code: string, message: string): ApiError {
  return new ApiError(status, message, [], { error: message, code });
}

interface ConfigRecord {
  id: string;
  description?: string;
  updatedAt: string;
  config: EnvironmentDto;
  /** Proveedores cuya clave no descifra con la contraseña actual (de otro equipo): al aplicar hay que reintroducirla. */
  undecryptable: string[];
}

function seeds(): Map<string, ConfigRecord> {
  // `default` no guarda claves; el servidor MCP de ejemplo trae un token, así que se le quita.
  const plain = clone(mockEnvironment);
  for (const server of plain.Mcp ?? []) delete server.EnvironmentVariables?.DOCS_TOKEN;
  const withKey = clone(mockEnvironment);
  withKey.Providers.OpenRouterBase!.ApiKey = API_KEY_SENTINEL;
  const foreign = clone(withKey);
  const at = new Date(2026, 9, 2).toISOString();
  return new Map<string, ConfigRecord>([
    ['default', { id: 'c0000000000000000000000000000001', description: 'Configuración por defecto del workspace', updatedAt: at, config: plain, undecryptable: [] }],
    ['con-claves', { id: 'c0000000000000000000000000000002', description: 'Con claves cifradas (proveedor y servidor MCP)', updatedAt: at, config: withKey, undecryptable: [] }],
    ['otro-equipo', { id: 'c0000000000000000000000000000003', description: 'Importada: la clave se cifró en otro equipo', updatedAt: at, config: foreign, undecryptable: ['OpenRouterBase'] }],
  ]);
}

const keyOf = (name: string) => name.toLowerCase();
const same = (a: unknown, b: unknown) => JSON.stringify(a) === JSON.stringify(b);

/** Las secciones que tiene una configuración (§20.1), en el orden del formulario; solo las que tiene. */
export function describeSections(config: EnvironmentDto): ConfigSectionDto[] {
  const result: ConfigSectionDto[] = [];
  const providers = Object.keys(config.Providers ?? {});
  if (providers.length > 0) result.push({ id: 'providers', label: 'Proveedores', count: providers.length, names: providers });
  const profiles = Object.keys(config.Profiles ?? {});
  if (profiles.length > 0) result.push({ id: 'profiles', label: 'Perfiles', count: profiles.length, names: profiles });
  if (config.Mcp && config.Mcp.length > 0) result.push({ id: 'mcp', label: 'Servidores MCP', count: config.Mcp.length, names: config.Mcp.map((m) => m.Name ?? '?') });
  if (config.Timeouts) result.push({ id: 'timeouts', label: 'Límites de tiempo', count: 1, names: [] });
  if (config.Storage) result.push({ id: 'storage', label: 'Almacenamiento', count: 1, names: [] });
  if (config.FileTools) result.push({ id: 'filetools', label: 'Herramientas de ficheros', count: 1, names: [] });
  for (const name of Object.keys(config.Plugins ?? {}).sort()) result.push({ id: 'plugins:' + name, label: 'Plugin ' + name, count: 1, names: [name] });
  return result;
}

/** Solo las secciones elegidas de `source` (proveedores con sus fallbacks, perfiles con el perfil por defecto…). */
function onlySections(source: EnvironmentDto, sections: string[]): EnvironmentDto {
  const out: EnvironmentDto = { Providers: {}, Profiles: {} };
  if (sections.includes('providers')) {
    out.Providers = source.Providers;
    if (source.FallbackProviders) out.FallbackProviders = source.FallbackProviders;
  }
  if (sections.includes('profiles')) {
    out.Profiles = source.Profiles;
    if (source.DefaultProfile) out.DefaultProfile = source.DefaultProfile;
  }
  if (sections.includes('mcp') && source.Mcp) out.Mcp = source.Mcp;
  if (sections.includes('timeouts') && source.Timeouts) out.Timeouts = source.Timeouts;
  if (sections.includes('storage') && source.Storage) out.Storage = source.Storage;
  if (sections.includes('filetools') && source.FileTools) out.FileTools = source.FileTools;
  for (const id of sections.filter((x) => x.startsWith('plugins:'))) {
    const name = id.slice('plugins:'.length);
    if (source.Plugins && name in source.Plugins) (out.Plugins ??= {})[name] = source.Plugins[name];
  }
  return out;
}

export function createMockLibrary() {
  const configs = seeds();
  let created = 0;

  const find = (name: string): ConfigRecord => {
    const record = [...configs.entries()].find(([n]) => keyOf(n) === keyOf(name))?.[1];
    if (!record) throw failure(404, 'library_item_not_found', `No existe la configuración «${name}» en la biblioteca.`);
    return record;
  };
  const nameOf = (name: string): string => [...configs.keys()].find((n) => keyOf(n) === keyOf(name)) ?? name;

  function checkNew(name: string): void {
    if (!isValidResourceName(name)) throw new ApiError(400, `El nombre «${name}» no es válido: usa letras, números, «.», «_» o «-».`);
    if ([...configs.keys()].some((n) => keyOf(n) === keyOf(name))) throw failure(409, 'library_name_conflict', `Ya existe una configuración «${name}» en la biblioteca.`);
  }

  const summary = (name: string, record: ConfigRecord): LibraryItemDto => ({
    kind: 'config',
    name,
    file: `${name}.zip`,
    id: record.id,
    ...(record.description ? { description: record.description } : {}),
    updatedAt: record.updatedAt,
    hasSecrets: configHasSecrets(record.config),
    problems: [],
  });
  const nextId = () => `c${String(++created).padStart(31, '1')}`;

  return {
    listConfigs: (): LibraryItemDto[] => [...configs.entries()].sort(([a], [b]) => a.localeCompare(b)).map(([name, record]) => summary(name, record)),

    getConfig: (name: string): EnvironmentDto => find(name).config,

    saveConfig(name: string, next: EnvironmentDto): void {
      const record = find(name);
      record.config = storeConfig(next, record.config);
      record.updatedAt = new Date().toISOString();
    },

    removeConfig(name: string): void {
      find(name);
      configs.delete(nameOf(name));
    },

    /** «Guardar como configuración»: la de la copia de trabajo, con sus claves o con variables en su lugar. */
    createConfig(request: CreateLibraryConfigRequest, working: PackageContent): LibraryItemDto {
      checkNew(request.name);
      const source = request.secrets === 'strip' ? stripConfig(working.config) : { config: clone(working.config), variables: [] as string[] };
      const record: ConfigRecord = {
        id: nextId(),
        ...(request.description ? { description: request.description } : {}),
        updatedAt: new Date().toISOString(),
        config: source.config,
        undecryptable: [],
      };
      configs.set(request.name, record);
      // Como el servidor real, la respuesta no lista las variables: se obtienen exportando con `strip` o leyendo la configuración.
      return summary(request.name, record);
    },

    /**
     * Escribe en `working` (la copia de trabajo del paquete) y devuelve lo que el usuario debe revisar. `unlocked`: si no hay
     * contraseña maestra no se puede comprobar si las claves cifradas descifran.
     */
    applyConfig(name: string, mode: ApplyMode, working: PackageContent, unlocked: boolean, from?: PackageContent, sections?: string[]): ApplyConfigResultDto {
      if (sections && sections.length === 0) throw failure(400, 'bad_request', 'Select at least one section.');
      // `from`: «importar de otro paquete», el origen es la configuración de otro paquete en vez de una de la biblioteca.
      const full = clone(from ? from.config : find(name).config);
      const source = sections ? onlySections(full, sections) : full;
      const record = from ? { undecryptable: [] as string[] } : find(name);
      const conflicts: { kind: string; name: string }[] = [];
      let copiedProviders = Object.keys(source.Providers);
      if (mode === 'replace' && sections) {
        const target = working.config;
        if (sections.includes('providers')) {
          target.Providers = source.Providers;
          if (source.FallbackProviders) target.FallbackProviders = source.FallbackProviders;
          else delete target.FallbackProviders;
        }
        if (sections.includes('profiles')) {
          target.Profiles = source.Profiles;
          if (source.DefaultProfile) target.DefaultProfile = source.DefaultProfile;
        }
        if (source.Mcp) target.Mcp = source.Mcp;
        if (source.Timeouts) target.Timeouts = source.Timeouts;
        if (source.Storage) target.Storage = source.Storage;
        if (source.FileTools) target.FileTools = source.FileTools;
        if (source.Plugins) target.Plugins = { ...target.Plugins, ...source.Plugins };
      } else if (mode === 'replace') {
        working.config = source;
      } else {
        const target = working.config;
        copiedProviders = [];
        for (const [provider, value] of Object.entries(source.Providers)) {
          const existing = Object.keys(target.Providers).find((n) => keyOf(n) === keyOf(provider));
          if (!existing) {
            target.Providers[provider] = value;
            copiedProviders.push(provider);
          } else if (!same(target.Providers[existing], value)) conflicts.push({ kind: 'provider', name: provider });
        }
        for (const [profile, value] of Object.entries(source.Profiles)) {
          const existing = Object.keys(target.Profiles).find((n) => keyOf(n) === keyOf(profile));
          if (!existing) target.Profiles[profile] = value;
          else if (!same(target.Profiles[existing], value)) conflicts.push({ kind: 'profile', name: profile });
        }
        for (const fallback of source.FallbackProviders ?? []) {
          const list = (target.FallbackProviders ??= []);
          if (!list.some((f) => same(f, fallback))) list.push(fallback);
        }
        for (const server of source.Mcp ?? []) {
          const list = (target.Mcp ??= []);
          const existing = list.find((s) => keyOf(s.Name ?? '') === keyOf(server.Name ?? ''));
          if (!existing) list.push(server);
          else if (!same(existing, server)) conflicts.push({ kind: 'mcp', name: server.Name ?? '' });
        }
        if (source.Timeouts && !target.Timeouts) target.Timeouts = source.Timeouts;
        for (const [plugin, value] of Object.entries(source.Plugins ?? {})) {
          const own = (target.Plugins ??= {});
          if (!(plugin in own)) own[plugin] = value;
          else if (!same(own[plugin], value)) conflicts.push({ kind: 'plugin', name: plugin });
        }
        if (source.Storage && !target.Storage) target.Storage = source.Storage;
        if (source.FileTools && !target.FileTools) target.FileTools = source.FileTools;
        if (source.DefaultProfile && !target.DefaultProfile) target.DefaultProfile = source.DefaultProfile;
      }
      const warnings: string[] = [];
      if (sections?.includes('profiles')) {
        const known = new Set(Object.keys(working.config.Providers).map(keyOf));
        const missing = [...new Set(Object.values(source.Profiles).map((r) => r.Provider).filter((p): p is string => !!p && !known.has(keyOf(p))))];
        if (missing.length > 0) warnings.push(`Los perfiles importados apuntan a proveedores que el paquete no tiene: ${missing.map((m) => `'${m}'`).join(', ')}. Importa también los proveedores o cambia el proveedor de esos perfiles.`);
      }
      if (!unlocked && configHasSecrets(source)) warnings.push('La contraseña maestra está bloqueada: no se puede comprobar si las claves cifradas copiadas descifran.');
      return {
        mode,
        conflicts,
        reenter: record.undecryptable.filter((p) => copiedProviders.includes(p)).map((p) => `Proveedor '${p}'`),
        warnings,
        ...(sections ? { sections } : {}),
      };
    },

    renameItem(kind: LibraryKind, name: string, newName: string): void {
      if (kind !== 'configs') throw failure(501, 'not_implemented', 'Las plantillas llegarán con P3b.');
      const record = find(name);
      if (keyOf(name) !== keyOf(newName)) checkNew(newName);
      configs.delete(nameOf(name));
      configs.set(newName, record);
    },

    /** El mock no lee zips: uno no vacío da una configuración vacía. Vacío = 422, como un zip ilegible. */
    importItem(kind: LibraryKind, size: number, name: string | undefined): LibraryItemDto {
      if (kind !== 'configs') throw failure(501, 'not_implemented', 'Las plantillas llegarán con P3b.');
      if (size === 0) throw failure(422, 'missing-manifest', 'El fichero no es un zip válido (RN-05): falta manifest.json.');
      const finalName = name ?? 'importada';
      checkNew(finalName);
      const record: ConfigRecord = { id: nextId(), description: 'Importada', updatedAt: new Date().toISOString(), config: { Providers: {}, Profiles: {} }, undecryptable: [] };
      configs.set(finalName, record);
      return summary(finalName, record);
    },

    exportItem(kind: LibraryKind, name: string, secrets: SecretsMode = 'keep'): PackageExportDto {
      if (kind !== 'configs') throw failure(501, 'not_implemented', 'Las plantillas llegarán con P3b.');
      const record = find(name);
      const { config, variables } = secrets === 'strip' ? stripConfig(record.config) : { config: record.config, variables: [] as string[] };
      return { blob: new Blob([JSON.stringify(config)], { type: 'application/zip' }), fileName: `${nameOf(name)}.zip`, requiredVariables: variables };
    },

    /** Las secciones de una configuración de la biblioteca (404 si no existe). */
    sectionsOf: (name: string): ConfigSectionDto[] => describeSections(find(name).config),

    /** La configuración con la que arranca «Nuevo desde configuración» (404 si no existe). */
    configCopy: (name: string): EnvironmentDto => clone(find(name).config),
  };
}

export type MockLibrary = ReturnType<typeof createMockLibrary>;
