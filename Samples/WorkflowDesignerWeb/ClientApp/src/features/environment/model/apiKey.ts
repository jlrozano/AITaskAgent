// Claves API: una referencia `${VARIABLE}` se muestra en claro (no es secreto); cualquier otro valor es un secreto
// que el servidor cifra y que la interfaz nunca vuelve a mostrar. Lógica pura de clasificación.
import { API_KEY_SENTINEL } from './environmentMapping';
import type { EnvModel, McpServerModel, ProviderModel, SecretRow } from './types';

export type ApiKeyKind = 'empty' | 'reference' | 'saved' | 'secret';

/** Lo tecleado empieza por `${`: es una referencia a variable de entorno, no un secreto. */
export const isReferenceText = (value: string): boolean => value.trim().startsWith('${');

/** Sin espacios en los extremos. */
export const normalizeApiKey = (value: string): string => value.trim();

/** `saved` = hay una clave guardada en el servidor que no se ha tocado; `secret` = clave nueva tecleada. */
export function classifyApiKey(provider: Pick<ProviderModel, 'apiKey' | 'apiKeyMasked'>): ApiKeyKind {
  if (provider.apiKeyMasked) return 'saved';
  const value = provider.apiKey.trim();
  if (value === '') return 'empty';
  return isReferenceText(value) ? 'reference' : 'secret';
}

/** Igual que `classifyApiKey`, para el valor de una variable de entorno o cabecera de un servidor MCP. */
export const classifySecret = (row: Pick<SecretRow, 'value' | 'masked'>): ApiKeyKind => classifyApiKey({ apiKey: row.value, apiKeyMasked: row.masked });

/** Nombre dentro de `${...}` (o el texto tal cual si no es una referencia). */
export function variableNameOf(value: string): string {
  const match = /^\$\{([^}]*)\}$/.exec(value.trim());
  return match ? (match[1] ?? '') : value;
}

const mapSecrets = (server: McpServerModel, change: (row: SecretRow) => SecretRow): McpServerModel => ({
  ...server,
  environment: server.environment.map(change),
  headers: server.headers.map(change),
});

/** Recorta los espacios de las claves nuevas; la clave guardada (centinela) no se toca. Vale también para los secretos MCP. */
export function normalizeApiKeys(model: EnvModel): EnvModel {
  return {
    ...model,
    providers: model.providers.map((p) => (p.apiKeyMasked ? p : { ...p, apiKey: normalizeApiKey(p.apiKey) })),
    mcp: model.mcp.map((s) => mapSecrets(s, (row) => (row.masked ? row : { ...row, value: normalizeApiKey(row.value) }))),
  };
}

/** Tras guardar, los secretos tecleados salen del estado: pasan a ser «clave guardada» (centinela). */
export function maskTypedSecrets(model: EnvModel): EnvModel {
  return {
    ...model,
    providers: model.providers.map((p) =>
      classifyApiKey(p) === 'secret' ? { ...p, apiKey: API_KEY_SENTINEL, apiKeyMasked: true } : p,
    ),
    mcp: model.mcp.map((s) => mapSecrets(s, (row) => (classifySecret(row) === 'secret' ? { ...row, value: API_KEY_SENTINEL, masked: true } : row))),
  };
}
