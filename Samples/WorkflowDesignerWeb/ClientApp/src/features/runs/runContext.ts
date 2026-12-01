// Contexto inicial de una ejecución (§10.3): metadatos JSON y conversationId opcionales.
import type { JsonObject, RunContextDto } from '../../api/types';

export type ParsedContext = { ok: true; value: RunContextDto | undefined } | { ok: false; message: string };

/** Metadatos y conversación vacíos = sin contexto (`undefined`, no se envía nada). */
export function parseRunContext(metadataText: string, conversationId: string): ParsedContext {
  const context: RunContextDto = {};
  if (metadataText.trim() !== '') {
    let parsed: unknown;
    try {
      parsed = JSON.parse(metadataText);
    } catch (error) {
      return { ok: false, message: `Los metadatos no son JSON válido: ${error instanceof Error ? error.message : String(error)}` };
    }
    if (parsed === null || typeof parsed !== 'object' || Array.isArray(parsed)) {
      return { ok: false, message: 'Los metadatos deben ser un objeto JSON, por ejemplo { "usuario": "ana" }.' };
    }
    context.metadata = parsed as JsonObject;
  }
  const id = conversationId.trim();
  if (id !== '') context.conversationId = id;
  return { ok: true, value: Object.keys(context).length > 0 ? context : undefined };
}
