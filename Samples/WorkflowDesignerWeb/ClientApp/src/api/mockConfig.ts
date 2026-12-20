// Reglas de la configuración (`config.json`) que el backend simulado comparte entre paquetes y biblioteca: validación al
// guardar, contrato de las claves (cifradas en disco, `********` al leer y «sin cambios» al escribir) y «quitar claves».
import { ApiError } from './client';
import { API_KEY_SENTINEL } from './mockData';
import type { EnvironmentDto } from './types';

const clone = <T>(value: T): T => structuredClone(value);

/** Almacenes y servidores MCP: lo que el servidor rechaza con 400 antes de escribir. */
function validateStorageAndTools(env: EnvironmentDto): void {
  for (const [label, entry] of [
    ['contexto', env.Storage?.Context],
    ['conversación', env.Storage?.Conversation],
  ] as const) {
    const type = entry?.Type ?? 'memory';
    if (type !== 'memory' && !(entry?.Directory ?? '').trim()) throw new ApiError(400, `El almacén de ${label} es de tipo «${type}» y necesita una carpeta.`);
  }
  const names = new Set<string>();
  for (const server of env.Mcp ?? []) {
    const name = (server.Name ?? '').trim();
    if (!name) throw new ApiError(400, 'Un servidor MCP no tiene nombre.');
    if (names.has(name.toLowerCase())) throw new ApiError(400, `El servidor MCP «${name}» está repetido.`);
    names.add(name.toLowerCase());
    const transport = server.TransportType ?? 'Stdio';
    if (!['Stdio', 'StreamableHttp', 'Sse'].includes(transport)) throw new ApiError(400, `El servidor MCP «${name}» usa un transporte desconocido «${transport}».`);
    if (transport === 'Stdio' && !(server.Command ?? '').trim()) throw new ApiError(400, `El servidor MCP «${name}» (Stdio) necesita un comando.`);
    if (transport !== 'Stdio' && !(server.Url ?? '').trim()) throw new ApiError(400, `El servidor MCP «${name}» (${transport}) necesita una URL.`);
  }
}

/** `Timeouts`: segundos enteros entre 1 y 86400, como `EnvironmentSections.ValidateTimeouts` del servidor. */
function validateTimeouts(env: EnvironmentDto): void {
  const timeouts = env.Timeouts;
  if (!timeouts) return;
  const check = (label: string, value: unknown) => {
    if (typeof value !== 'number' || !Number.isInteger(value) || value < 1 || value > 86400) {
      throw new ApiError(422, `${label} must be a whole number of seconds between 1 and 86400.`);
    }
  };
  if (timeouts.DefaultWorkflowTimeout !== undefined) check('Timeouts.DefaultWorkflowTimeout', timeouts.DefaultWorkflowTimeout);
  if (timeouts.DefaultStepTimeout !== undefined) check('Timeouts.DefaultStepTimeout', timeouts.DefaultStepTimeout);
  if (timeouts.DefaultToolTimeout !== undefined) check('Timeouts.DefaultToolTimeout', timeouts.DefaultToolTimeout);
  for (const [tag, seconds] of Object.entries(timeouts.Steps ?? {})) check(`Timeouts.Steps.${tag}`, seconds);
}

/**
 * Contrato del servidor para los secretos de Mcp: un valor que no es `${VAR}` se guarda cifrado y GET devuelve el
 * centinela; el centinela en un PUT es «sin cambios» (por servidor y clave); si no había valor, 422.
 */
function maskMcpSecrets(environment: EnvironmentDto, before: EnvironmentDto): void {
  for (const server of environment.Mcp ?? []) {
    const old = (before.Mcp ?? []).find((s) => s.Name === server.Name);
    for (const field of ['EnvironmentVariables', 'Headers'] as const) {
      const values = server[field];
      if (!values) continue;
      for (const [key, value] of Object.entries(values)) {
        if (value === '' || value.startsWith('${')) continue;
        if (value === API_KEY_SENTINEL && !old?.[field]?.[key]) {
          throw new ApiError(422, `El valor «${key}» del servidor MCP «${server.Name}» no tiene un secreto guardado: vuelve a introducirlo.`);
        }
        values[key] = API_KEY_SENTINEL;
      }
    }
  }
}

/**
 * Valida `next` como lo haría el servidor y devuelve lo que queda guardado: las claves nuevas pasan a ser el centinela y
 * el centinela conserva la que había en `before`. Lanza `ApiError` (400/422) sin tocar nada.
 */
export function storeConfig(next: EnvironmentDto, before: EnvironmentDto): EnvironmentDto {
  for (const [profile, config] of Object.entries(next.Profiles)) {
    if (!next.Providers[config.Provider]) throw new ApiError(400, `El perfil «${profile}» usa el proveedor «${config.Provider}», que no existe.`);
    if (!config.Model) throw new ApiError(400, `El perfil «${profile}» no tiene modelo.`);
  }
  validateStorageAndTools(next);
  validateTimeouts(next);
  const environment = clone(next);
  maskMcpSecrets(environment, before);
  for (const [name, provider] of Object.entries(environment.Providers)) {
    const key = provider.ApiKey ?? '';
    if (key === '' || key.startsWith('${')) continue;
    if (key === API_KEY_SENTINEL && !before.Providers[name]?.ApiKey) delete provider.ApiKey;
    else provider.ApiKey = API_KEY_SENTINEL;
  }
  return environment;
}

/** ¿Un valor guardado es un secreto (literal o cifrado) y no una referencia `${VAR}`? */
const isSecretValue = (value: string | undefined): value is string => value !== undefined && value !== '' && !value.startsWith('${');

/** ¿Trae la configuración alguna clave guardada (proveedores o servidores MCP)? */
export function configHasSecrets(config: EnvironmentDto): boolean {
  if (Object.values(config.Providers ?? {}).some((p) => isSecretValue(p.ApiKey))) return true;
  return (config.Mcp ?? []).some((s) => [...Object.values(s.Headers ?? {}), ...Object.values(s.EnvironmentVariables ?? {})].some(isSecretValue));
}

/** Etiquetas de lo cifrado («Proveedor 'X'», «Servidor MCP 'S'»), como las que lista el servidor en `reenter`. */
export function secretLabels(config: EnvironmentDto): string[] {
  const labels = Object.entries(config.Providers ?? {})
    .filter(([, p]) => isSecretValue(p.ApiKey))
    .map(([name]) => `Proveedor '${name}'`);
  for (const server of config.Mcp ?? []) {
    if ([...Object.values(server.Headers ?? {}), ...Object.values(server.EnvironmentVariables ?? {})].some(isSecretValue)) labels.push(`Servidor MCP '${server.Name}'`);
  }
  return labels;
}

const variableName = (...parts: string[]) => `WD_${parts.map((p) => p.toUpperCase().replace(/[^A-Z0-9]/g, '_')).join('_')}`;

/**
 * «Exportar sin claves» (§5.6): cada secreto pasa a `${WD_<SERVIDOR>_<CLAVE>}` (con sufijo `_2`, `_3` si dos darían el mismo
 * nombre). Devuelve la configuración nueva y las variables que habrá que definir, sin repetir y ordenadas.
 */
export function stripConfig(config: EnvironmentDto): { config: EnvironmentDto; variables: string[] } {
  const next = clone(config);
  const used = new Set<string>();
  const fresh = (base: string) => {
    let name = base;
    for (let n = 2; used.has(name); n++) name = `${base}_${n}`;
    used.add(name);
    return `\${${name}}`;
  };
  for (const [name, provider] of Object.entries(next.Providers ?? {})) {
    if (isSecretValue(provider.ApiKey)) provider.ApiKey = fresh(variableName(name, 'APIKEY'));
  }
  for (const server of next.Mcp ?? []) {
    for (const field of ['Headers', 'EnvironmentVariables'] as const) {
      const values = server[field];
      if (!values) continue;
      for (const [key, value] of Object.entries(values)) if (isSecretValue(value)) values[key] = fresh(variableName(server.Name ?? 'MCP', key));
    }
  }
  return { config: next, variables: [...used].sort() };
}
