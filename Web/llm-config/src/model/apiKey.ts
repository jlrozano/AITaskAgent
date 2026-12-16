// Secretos: una referencia `${VARIABLE}` se muestra en claro (no es secreto); la máscara `********` es una clave guardada que la
// interfaz nunca vuelve a ver; cualquier otro valor es un secreto recién tecleado. Lógica pura de clasificación.
import { SECRET_MASK } from "../protocol.ts";
import type { EnvModel } from "./types.ts";

export type SecretKind = "empty" | "reference" | "saved" | "secret";
/** Nombre histórico: la clave API es el secreto más común. */
export type ApiKeyKind = SecretKind;

/** Lo tecleado empieza por `${`: es una referencia a variable de entorno, no un secreto. */
export const isReferenceText = (value: string): boolean => value.trim().startsWith("${");

/** Sin espacios en los extremos. */
export const normalizeSecret = (value: string): string => value.trim();
export const normalizeApiKey = normalizeSecret;

/** `saved` = hay un valor guardado en el servidor que no se ha tocado; `secret` = valor nuevo tecleado. */
export function classifySecret(value: string): SecretKind {
  if (value === SECRET_MASK) return "saved";
  const text = value.trim();
  if (text === "") return "empty";
  return isReferenceText(text) ? "reference" : "secret";
}
export const classifyApiKey = (provider: { apiKey: string }): SecretKind => classifySecret(provider.apiKey);

/** Nombre dentro de `${...}` (o el texto tal cual si no es una referencia). */
export function variableNameOf(value: string): string {
  const match = /^\$\{([^}]*)\}$/.exec(value.trim());
  return match ? (match[1] ?? "") : value;
}

/** Recorta los espacios de las claves nuevas; la máscara no se toca. */
export function normalizeApiKeys(model: EnvModel): EnvModel {
  return { ...model, providers: model.providers.map((p) => (p.apiKey === SECRET_MASK ? p : { ...p, apiKey: normalizeSecret(p.apiKey) })) };
}
